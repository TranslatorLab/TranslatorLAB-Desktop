"""Device planning and concurrent dispatch without a GPU or model files."""
import importlib.util
import io
import json
from pathlib import Path
import queue
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock,patch

spec = importlib.util.spec_from_file_location('pool_worker',
    Path(__file__).resolve().parents[2]/'tools'/'offline'/'worker.py')
w = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


def args(device='auto'):
    return SimpleNamespace(device=device,usage='game',weights=None,root=Path('.'))


def model(number,free=46080):
    window,slots,limit=w.card_plan(free,free)
    return SimpleNamespace(usage='game',device='cuda',card=number,slots=slots,chapter_window=window,
        window_limit=limit,compute='test',fallback='',_http=Mock(return_value={'tokens':range(200)}))


def rolling(models,count,activity=False):
    models[0].peers=tuple(models)
    req=dict(id='g',prompt_profile='game-rolling-v1',source_language='en',target_language='zh-CN',
             report_activity=activity,chapters=[dict(texts=['One','Two']) for _ in range(min(32,count))])
    run=w.GameGroup(models[0],'hy-mt3',req,threading.Event())
    for index in range(32,count):
        run.feed.control(dict(type='refill',index=index,chapter=dict(texts=['One','Two'])))
    run.feed.control(dict(type='finish'))
    return run


class GpuPoolTests(unittest.TestCase):
    def test_card_masks_and_available_memory_tiers(self):
        data='0, GPU-aaa, 8192, 6048\n1, GPU-bbb, 49152, 45056\n2, GPU-ccc, 98304, 3000'
        self.assertEqual([('GPU-aaa',8192,6048),('GPU-bbb',49152,45056),('GPU-ccc',98304,3000)],
                         w.visible_cards(data,None))
        self.assertEqual([('1',49152,45056),('GPU-aa',8192,6048)],w.visible_cards(data,'1,GPU-aa,1'))
        self.assertEqual([],w.visible_cards(data,'-1'))
        self.assertEqual([],w.visible_cards(data,''))
        self.assertEqual([('MIG-abc',0,0)],w.visible_cards(data,'MIG-abc'))
        tiers = [w.card_plan(n*1024,(n-1)*1024) for n in [4,6,8,12,16,24,32,48,96]]
        self.assertEqual([8,16,32,56,64,80,96,112,128],[p[1] for p in tiers])
        self.assertEqual(49152,tiers[2][0])
        # A display-heavy desktop still falls back on the same 8 GiB card.
        self.assertEqual(32768,w.card_plan(8192,5759)[0])
        self.assertEqual(49152,w.card_plan(8192,5760)[0])
        self.assertEqual(16384,w.card_plan(8192,4096)[0])
        self.assertEqual(8,w.card_plan(98304,3000)[1])
        self.assertLessEqual(tiers[-1][0],163840)

    def test_explicit_card_binding_separate_process_each_and_slot_limit(self):
        cards=[('GPU-'+str(i),49152,46080) for i in range(8)]
        children,launches=[],[]
        def spawn(cmd,**kw):
            child=Mock(stdout=io.BytesIO(b'offloaded 33/33 layers to GPU\n'))
            child.poll.return_value=None
            launches.append((cmd,kw['env']['CUDA_VISIBLE_DEVICES']))
            return child
        with patch.object(w,'discover_cards',return_value=cards),patch.object(w,'host_slots',return_value=4096), \
                patch.object(w,'CHILDREN',children),patch.object(w.subprocess,'Popen',side_effect=spawn), \
                patch.object(w.HyMt,'_http',return_value={'status':'ok','default_generation_settings':{'n_ctx':147456}}),patch.object(w.sys,'stderr',io.StringIO()):
            main=w.start_backend(args())
            self.assertEqual(896,w.chapter_slots(main))
            self.assertCountEqual([c[0] for c in cards],[c for _,c in launches])
            self.assertEqual(8,len({b.key for b in main.peers}))
            for cmd,_ in launches:
                for flag,value in [('--device','CUDA0'),('--split-mode','none'),('-np','112'),
                        ('-c','147456'),('--kv-unified-per-slot','65536')]:
                    self.assertEqual(value,cmd[cmd.index(flag)+1])
            owned=list(children)
            w.close_children()
            self.assertEqual([],children)
            for c in owned:c.terminate.assert_called_once()

    def test_downgrade_one_device_only_then_fallback_if_none_available(self):
        calls=[]
        def start(server):
            calls.append((server.card[0] if server.card else 'cpu',getattr(server,'chapter_window',0)))
            if server.card and (server.card[0]=='bad' or server.chapter_window>16384):
                raise RuntimeError('not enough VRAM')
        cards=[('bad',8192,6500),('ok',8192,6500)]
        with patch.object(w.HyMt,'_start',start),patch.object(w,'discover_cards',return_value=cards):
            main=w.start_backend(args())
            self.assertEqual(('ok',16384,16),(main.card[0],main.chapter_window,w.chapter_slots(main)))
            self.assertNotIn(('cpu',16384),calls)
            cards.pop()
            self.assertEqual('cpu',w.start_backend(args()).device)
            with self.assertRaises(RuntimeError):w.start_backend(args('cuda'))
        with patch.object(w.HyMt,'_start',lambda _:None),patch.object(w,'discover_cards',return_value=[('0',98304,90000)]), \
                patch.object(w,'host_slots',return_value=40):
            self.assertEqual(40,w.chapter_slots(w.start_backend(args())))

    def test_eight_devices_64_simultaneous_jobs_and_rolling_activity(self):
        models=[model(n) for n in range(8)]
        run=rolling(models,64,True)
        barrier=threading.Barrier(64,timeout=5)
        calls,records=[],[]
        def stream(server,prompt,count,event,report,available,sent,scope,penalty):
            calls.append(server.card)
            report(0);report(1);report(1);report(2)
            barrier.wait()
            return '001|当前\n002|后续'
        with patch.object(w,'emit',records.append),patch.object(w,'chapter_http',side_effect=stream):
            run.run()
        self.assertEqual([8]*8,[calls.count(n) for n in range(8)])
        self.assertEqual(dict(type='complete',id='g',cancelled=False),records[-1])
        self.assertCountEqual(range(64),[m['index'] for m in records if 'texts' in m])
        self.assertCountEqual(range(64),[m['index'] for m in records if m.get('done')==1])
        self.assertEqual(129,len(records))
        self.assertTrue(all(not l.active and not l.reserved and not l.tokenizers for l in run.lanes))

    def test_full_8_by_112_wire_session_with_bounded_mock_threads(self):
        devices=tuple(model(i) for i in range(8))
        devices[0].peers=devices
        incoming,outgoing=queue.Queue(),queue.Queue()
        def send(**frame):incoming.put(json.dumps(dict(id='batch',**frame))+'\n')
        pipe=Mock()
        pipe.readline.side_effect=lambda limit:incoming.get()
        pool=w.concurrent.futures.ThreadPoolExecutor
        released=threading.Event()
        seen=[]
        def stream(server,prompt,count,event,report,available,sent,scope,penalty):
            seen.append(server.card)
            released.wait(3)
            report(1)
            return '001|第一行\n002|第二行'
        with patch.object(w.sys,'argv',['worker.py','--root','.','--model','hy-mt3']), \
                patch.object(w.sys,'stdin',pipe),patch.object(w.sys,'stdout',Mock()), \
                patch.object(w,'start_backend',return_value=devices[0]),patch.object(w,'emit',outgoing.put), \
                patch.object(w,'chapter_http',side_effect=stream), \
                patch.object(w.concurrent.futures,'ThreadPoolExecutor',lambda max_workers:pool(min(16,max_workers))):
            reader=threading.Thread(target=w.main,daemon=True)
            reader.start()
            try:
                ready=outgoing.get(timeout=3)
                self.assertEqual((8,896),(ready['gpu_count'],ready['chapter_slots']))
                task=dict(texts=['One','Two'])
                send(type='translate',prompt_profile='game-rolling-v1',chapters=[task]*32,report_activity=True)
                for i in range(32,896):send(type='refill',index=i,chapter=task)
                send(type='finish')
                until=time.monotonic()+3
                while (not incoming.empty() or len(seen)<16) and time.monotonic()<until:time.sleep(.005)
                self.assertTrue(incoming.empty())
                released.set()
                messages=[outgoing.get(timeout=4) for _ in range(896*2+1)]
                self.assertEqual(dict(type='complete',id='batch',cancelled=False),messages[-1])
                self.assertCountEqual(range(896),[m['index'] for m in messages if m.get('done')==1])
                self.assertCountEqual(range(896),[m['index'] for m in messages if m.get('texts')==['第一行','第二行']])
                self.assertEqual(set(range(8)),set(seen))
            finally:
                released.set()
                incoming.put('')
                reader.join(timeout=3)
                self.assertFalse(reader.is_alive())

    def test_bad_device_only_fails_over_its_own_job_without_duplicate_progress(self):
        a,b=model('a'),model('b')
        a.child=Mock()
        a.child.poll.return_value=1
        records,calls=[],[]
        def stream(server,prompt,count,event,report,available,sent,scope,penalty):
            calls.append(server.card)
            report(1)
            if server is a:raise ConnectionResetError()
            return '001|当前\n002|后续'
        with patch.object(w,'emit',records.append),patch.object(w,'chapter_http',side_effect=stream):
            rolling([a,b],1,True).run()
        self.assertTrue(a.unavailable)
        self.assertEqual(['a','b'],calls)
        self.assertEqual(['progress','chapter','complete'],[r['type'] for r in records])
        self.assertEqual(['当前','后续'],records[1]['texts'])

    def test_low_memory_card_defers_oversize_job_to_larger_sibling(self):
        a,b=model('small',3000),model('large',45056)
        for item in [a,b]:item._http.return_value={'tokens':range(6000)}
        run=rolling([a,b],1)
        run.lanes[1].assigned=1
        records=[]
        with patch.object(w,'emit',records.append),patch.object(w,'chapter_http',return_value='001|当前\n002|后续') as call:
            run.run()
        self.assertIs(b,call.call_args.args[0])
        self.assertEqual(1,a._http.call_count)
        self.assertEqual(['chapter','complete'],[r['type'] for r in records])

    def test_faster_device_receives_more_work(self):
        a,b=model('fast'),model('slow')
        a.slots=b.slots=4
        calls=[]
        def stream(server,*_):
            calls.append(server.card)
            time.sleep(.002 if server is a else .04)
            return '001|当前\n002|后续'
        run=rolling([a,b],32)
        with patch.object(w,'emit'),patch.object(w,'chapter_http',side_effect=stream):
            run.run()
        self.assertEqual(32,len(calls))
        self.assertGreater(calls.count('fast'),calls.count('slow'))
        self.assertGreater(calls.count('slow'),0)

    def test_cpu_accepts_initial_32_then_shrinks_and_protocol_limit_is_bounded(self):
        event=threading.Event()
        feed=w.RollingFeed(32,event,4)
        for _ in range(29):feed.delivered()
        feed.control(dict(type='refill',index=32,chapter={}))
        self.assertEqual(4,feed.outstanding)
        self.assertFalse(event.is_set())
        self.assertEqual(4096,w.RollingFeed(32,event,10000).limit)
