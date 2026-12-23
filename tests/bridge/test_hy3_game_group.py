"""Grouped game jobs against an isolated mock server, no GPU or game required."""
from contextlib import contextmanager
import concurrent.futures
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import io
import json
from pathlib import Path
import select
import threading
import time
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location('group_worker',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


def group(backend, jobs, event=None, **kwargs):
    return worker.GameGroup(backend, 'hy-mt3', dict(type='translate', prompt_profile='game-offline-v1',
        id='g', source_language='en', target_language='zh-CN', chapters=jobs, **kwargs),
        event or threading.Event())


def backend():
    model = object.__new__(worker.HyMt)
    model.usage = 'game'
    model.device = 'cuda'
    model.chapter_window = 16384
    model.window_limit = 65536
    model.key = 'test'
    model._http = Mock(return_value={'tokens':range(200)})
    return model


@contextmanager
def server(slow_path):
    entered, disconnected = threading.Event(), threading.Event()
    lock = threading.Lock()
    active = closed = 0

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            nonlocal active, closed
            body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
            if self.path == slow_path:
                with lock:
                    active += 1
                    if active == (1 if self.path == '/tokenize' else 8):
                        entered.set()
                if select.select([self.connection], [], [], 4)[0] and not self.connection.recv(1):
                    with lock:
                        closed += 1
                        if closed == active:
                            disconnected.set()
                return
            self.send_response(200)
            self.end_headers()
            if self.path == '/tokenize':
                data = json.dumps(dict(tokens=[1,2,3])).encode()
            else:
                prompt = body['messages'][0]['content']
                rows = [row for row in prompt.splitlines() if '|' in row and row[:3].isdigit()]
                text = ''.join(row[:4]+'测试。\n' for row in rows)
                choice = dict(finish_reason='stop', delta=dict(content=text))
                data = ('data: '+json.dumps(dict(choices=[choice]))+'\n\ndata: [DONE]\n\n').encode()
            self.wfile.write(data)

    class TestServer(ThreadingHTTPServer):
        request_queue_size = 64
    http = TestServer(('127.0.0.1',0), Handler)
    serving = threading.Thread(target=http.serve_forever, kwargs={'poll_interval':.025}, daemon=True)
    serving.start()
    model = backend()
    del model._http
    model.url = 'http://127.0.0.1:'+str(http.server_port)
    try:
        yield model, entered, disconnected
    finally:
        http.shutdown()
        http.server_close()
        serving.join(timeout=2)


class GameGroupTests(unittest.TestCase):
    def test_only_game_uses_unified_pool_and_adaptive_cpu_threads(self):
        for logical, expected in [(1,1),(4,1),(16,7),(128,8)]:
            with patch.object(worker.os,'process_cpu_count',return_value=logical,create=True):
                self.assertEqual(expected,worker.game_threads())
        for usage,device in [('game','cuda'),('game','cpu'),('browser','cpu'),('standalone','cpu')]:
            with patch.object(worker, 'CHILDREN', []), patch.object(worker.subprocess,'Popen') as start, \
                    patch.object(worker.HyMt,'_http',return_value={'status':'ok'}), \
                    patch.object(worker.HyMt,'translate'),patch.object(worker,'game_threads',return_value=7), \
                    patch.object(worker.sys,'stderr',io.StringIO()):
                start.return_value.stdout = io.BytesIO(b'offloaded 33/33 layers to GPU\n' if device=='cuda' else b'')
                start.return_value.poll.return_value = None
                worker.HyMt(Path('.'), device, usage)
                cmd = start.call_args.args[0]
                self.assertEqual('32' if device=='cuda' else '4',cmd[cmd.index('-np')+1])
                self.assertEqual(usage=='game','--kv-unified' in cmd)
                if usage=='game':
                    window = '32768' if device=='cuda' else '16384'
                    for arg,value in [('-c',window),('--kv-unified-per-slot',window),('--cache-ram','32'),
                                      ('--threads-http','36' if device=='cuda' else '8')]:
                        self.assertEqual(value,cmd[cmd.index(arg)+1])
                    self.assertIn('--cont-batching',cmd)

    def test_retry_smaller_cuda_before_automatic_cpu_fallback(self):
        for device,failures in [('auto',1),('auto',2),('cuda',2)]:
            attempts=[]
            def start(model):
                attempts.append((model.device,model.chapter_window))
                if len(attempts)<=failures:raise RuntimeError('allocation')
            with patch.object(worker.HyMt,'_start',start),patch.object(worker,'CHILDREN',[]):
                if device=='cuda':
                    with self.assertRaises(RuntimeError):worker.HyMt(Path('.'),device)
                else:
                    model=worker.HyMt(Path('.'),device)
                    self.assertEqual('cpu' if failures==2 else 'cuda',model.device)
                    self.assertEqual('GPU_UNAVAILABLE' if failures==2 else '',model.fallback)
            self.assertEqual([('cuda',32768),('cuda',16384)]+
                ([('cpu',16384)] if device=='auto' and failures==2 else []),attempts)

    def test_group_admission_and_protocol_boundaries(self):
        model = backend()
        for jobs in [None, [], [{}]*33]:
            with self.assertRaisesRegex(ValueError,'INPUT_LIMIT'):
                group(model,jobs)
        for extra in [{'live':1},{'texts':['Hey']},{'contexts':[]}]:
            with self.assertRaisesRegex(ValueError,'INPUT_LIMIT'):
                group(model,[{'texts':['Hey']}],**extra)
        for model.usage in ['standalone','browser']:
            with self.assertRaisesRegex(ValueError,'INPUT_LIMIT'):
                group(model,[{'texts':['Hey']}])
        model._http.assert_not_called()

    def test_jsonl_malformed_envelope_and_invalid_first_chapter_do_not_block_following_jobs(self):
        complete = threading.Event()
        class Wire(io.StringIO):
            def reconfigure(self, **kw):
                pass
            def readline(self, *args):
                line = super().readline(*args)
                if not line:
                    complete.wait(2)
                return line
            def write(self, value):
                if '"type":"complete"' in value:
                    complete.set()
                return super().write(value)
        requests = [dict(type='translate',id=i,prompt_profile='game-offline-v1',live=True,chapters=jobs)
                    for i,jobs in enumerate([[],[dict(texts=[]),dict(texts=['OK'])]])]
        incoming,outgoing = Wire(''.join(json.dumps(m)+'\n' for m in requests)),Wire()
        with server(None) as (model,_,_),patch.object(worker,'HyMt',return_value=model), \
                patch.object(worker.sys,'argv',['worker.py','--root','.','--model','hy-mt3']), \
                patch.object(worker.sys,'stdin',incoming),patch.object(worker.sys,'stdout',outgoing):
            model.compute,model.fallback = 'test',''
            worker.main()
        records = [json.loads(line) for line in outgoing.getvalue().splitlines()]
        self.assertEqual('ready',records[0]['type'])
        self.assertEqual(dict(id=0,error='INPUT_LIMIT'),records[1])
        self.assertEqual(dict(type='chapter',id=1,index=0,error='CHAPTER_LIMIT'),records[2])
        self.assertEqual(dict(type='chapter',id=1,index=1,texts=['测试。']),records[3])
        self.assertEqual(dict(type='complete',id=1,cancelled=False),records[4])
        self.assertEqual(5,len(records))

    def test_mixed_jobs_live_first_progress_and_terminal_contract_over_http(self):
        context = dict(previous='',following='',utterance='',speaker='',terms='',kind='ui',related='')
        jobs = [dict(texts=['One','Two','Three'], terms=''),
                dict(texts=['Start','Load'],terms='',contexts=[context,context]),
                dict(texts=['Broken [V1]']),dict(texts=['x'],contexts=[]),None]
        records=[]
        with server(None) as (model,_,_),patch.object(worker,'emit',records.append):
            group(model,jobs,live=True).run()
        self.assertEqual({'type':'complete','cancelled':False,'id':'g'},records.pop())
        self.assertEqual([1,2],[m['done'] for m in records if m['type']=='progress' and m['index']==0])
        results={m['index']:m for m in records if m['type']=='chapter'}
        self.assertEqual([1],[m['done'] for m in records if m['type']=='progress' and m['index']==1])
        self.assertEqual(8,len(records))
        self.assertEqual(['测试。']*3,results[0]['texts'])
        self.assertEqual(['测试。']*2,results[1]['texts'])
        self.assertEqual('CHAPTER_MARKERS',results[2]['error'])
        self.assertEqual('INPUT_LIMIT',results[3]['error'])
        self.assertEqual('INPUT_LIMIT',results[4]['error'])
        self.assertTrue(all(('error' in m)!=('texts' in m) for m in results.values()))

    def test_32_slots_first_sent_before_siblings_and_no_cross_chapter_prompts(self):
        records, prompts = [], []
        jobs = [dict(texts=['Input '+str(i),'Next'],terms='') for i in range(32)]
        peak = threading.Barrier(32,timeout=3)
        released = threading.Event()
        def stream(model,prompt,count,event,report,available,sent,scope,penalty):
            self.assertEqual(1.0,penalty)
            prompts.append(prompt.splitlines()[-2:])
            if sent:sent()
            peak.wait()
            if sent:released.wait(2)
            return '001|首行\n002|次行'
        def receive(record):
            records.append(record)
            if record.get('index',0)>0:released.set()
        model=backend()
        model.chapter_window = 32768
        with patch.object(worker,'chapter_http',side_effect=stream),patch.object(worker,'emit',receive):
            group(model,jobs,live=True).run()
        self.assertEqual('001|Input 0',prompts[0][0])
        self.assertCountEqual([['001|Input '+str(i),'002|Next'] for i in range(32)],prompts)
        self.assertNotEqual(0,records[0]['index'])
        self.assertEqual(33,len(records))
        self.assertCountEqual(range(32),[m['index'] for m in records[:-1] if 'texts' in m])

    def test_bad_ui_controls_fail_only_that_job(self):
        context = dict(previous='',following='',utterance='',speaker='',terms='',kind='ui',related='')
        jobs = [dict(texts=['Start'],contexts=[context]),dict(texts=['Hello']),
                dict(texts=['Start'],contexts=[context],terms='invalid')]
        records = []
        with patch.object(worker,'translate_game_batch',return_value=['开\t始']), \
                patch.object(worker,'chapter_http',return_value='001|你好'),patch.object(worker,'emit',records.append):
            group(backend(),jobs).run()
        results = {m['index']:m for m in records[:-1]}
        self.assertEqual('INVALID_OUTPUT',results[0]['error'])
        self.assertEqual(['你好'],results[1]['texts'])
        self.assertEqual('INPUT_LIMIT',results[2]['error'])

    def test_long_jobs_start_together_and_temporary_tokenizer_failure_is_retried(self):
        # One failure before decoding must not discard an entire sibling.
        model = backend()
        model.chapter_window = 32768
        attempts = []
        def tokenize(path, body):
            attempts.append(1)
            if len(attempts)==1:
                raise worker.urllib.error.URLError('local busy')
            return {'tokens':range(256)}
        model._http.side_effect = tokenize
        gate = threading.Barrier(3, timeout=3)
        records = []
        jobs = [dict(texts=['Start']*64) for _ in range(3)] + [dict(texts=['Short'])]
        def stream(model,prompt,count,event,report,available,sent,scope,penalty):
            if count==64:
                gate.wait()
            return '\n'.join('%03d|译文' % (i+1) for i in range(count))
        with patch.object(worker,'chapter_http',side_effect=stream),patch.object(worker,'emit',records.append):
            group(model,jobs).run()
        self.assertEqual(5,len(attempts))
        self.assertEqual([1,64,64,64],sorted(len(m['texts']) for m in records if 'texts' in m))

    def test_budget_drain_grow_once_reuse_and_overflow_isolation(self):
        model = backend()
        model._http.side_effect = lambda path,body: {'tokens':range(
            40000 if 'Huge' in body['content'] else 12000 if 'Long' in body['content'] else 4000)}
        model.child = Mock()
        model._start = Mock()
        jobs = [dict(texts=[s]) for s in ['Short','Long','Huge','Short','Short']]
        records, resized = [], []
        def stream(model,prompt,count,event,report,available,sent,scope,penalty):
            if sent:
                sent()
                time.sleep(.04)
            with run.capacity:
                self.assertLessEqual(run.reserved,model.chapter_window)
            return '001|译文'
        run = group(model,jobs,live=True)
        model._start.side_effect = lambda:resized.append((model.chapter_window,run.active))
        with patch.object(worker,'CHILDREN',[model.child]),patch.object(worker,'emit',records.append), \
                patch.object(worker,'chapter_http',side_effect=stream):
            run.run()
            group(model,[jobs[0]]).run()
        self.assertEqual([(32768,0)],resized)
        self.assertEqual(32768,model.chapter_window)
        self.assertEqual(['CHAPTER_LIMIT'],[m['error'] for m in records if 'error' in m])
        self.assertEqual(5,sum('texts' in m for m in records))
        self.assertEqual(0,run.reserved)

    def test_failed_growth_restores_previous_window_and_blocks_repeated_failed_restarts(self):
        model = backend()
        model.child = Mock()
        model._start = Mock(side_effect=[RuntimeError('allocation'),None])
        with patch.object(worker,'CHILDREN',[model.child]):
            for _ in range(2):
                with self.assertRaisesRegex(ValueError,'CHAPTER_LIMIT'):
                    worker.ensure_chapter_window(model,30000)
            worker.ensure_chapter_window(model,9000)
        self.assertEqual(16384,model.chapter_window)
        self.assertEqual(2,model._start.call_count)
        model.child.terminate.assert_called_once()

    def test_output_limit_retries_whole_job_with_full_window_and_monotone_progress(self):
        records, limits = [], []
        def stream(model,prompt,count,event,report,available,sent,scope,penalty):
            self.assertEqual(1.05,penalty)
            limits.append((available,count))
            report(1)
            if len(limits)==1:raise ValueError('OUTPUT_LIMIT')
            return '001|首行\n002|次行'
        with patch.object(worker,'chapter_http',side_effect=stream),patch.object(worker,'emit',records.append):
            group(backend(),[dict(texts=['One','Two'])],live=True).run()
        self.assertEqual([(512,2),(16384-200-128,2)],limits)
        self.assertEqual(['progress','chapter','complete'],[m['type'] for m in records])

    def test_visible_result_does_not_wait_for_sibling_tokenization(self):
        model=backend()
        records=[]
        waiting,release,finished = threading.Event(),threading.Event(),threading.Event()
        def tokenize(path,body):
            if 'Background' in body['content']:
                waiting.set()
                release.wait(3)
            return {'tokens':range(200)}
        def stream(model,prompt,count,event,report,available,sent,scope,penalty):
            if sent:
                sent()
                # A POST alone does not release the other requests immediately.
                if waiting.wait(.025):raise ValueError('early admission')
                report(1)
                if not waiting.wait(1):raise ValueError('sibling never started')
                return '001|你好\n002|走吧'
            return '001|后台'
        def receive(record):
            records.append(record)
            if record.get('index')==0 and 'texts' in record:
                finished.set()
        model._http.side_effect = tokenize
        jobs = [dict(texts=['Hello','Go']),dict(texts=['Background'])]
        with patch.object(worker,'chapter_http',side_effect=stream),patch.object(worker,'emit',receive), \
                concurrent.futures.ThreadPoolExecutor(1) as pool:
            run = group(model,jobs,live=True)
            future = pool.submit(run.run)
            try:
                self.assertTrue(finished.wait(1.5))
                self.assertEqual(1,run.tokenizers)
                self.assertEqual(['progress','chapter'],[m['type'] for m in records])
            finally:
                release.set()
            future.result(timeout=2)
        self.assertEqual((0,0,0),(run.active,run.reserved,run.tokenizers))
        self.assertEqual(['后台'],records[-2]['texts'])

    def test_live_length_retry_uses_remaining_capacity_before_slow_peer_finishes(self):
        records,limits = [],[]
        peer,release = threading.Event(),threading.Event()
        def stream(model,prompt,count,event,report,available,sent,scope,penalty):
            if sent:
                sent()
                limits.append(available)
                report(1)
                if len(limits)==1:
                    if not peer.wait(1):raise ValueError('no peer')
                    raise ValueError('OUTPUT_LIMIT')
                return '001|当前\n002|优先'
            peer.set()
            release.wait(3)
            return '001|后台'
        def receive(record):
            records.append(record)
            if record.get('index')==0 and 'texts' in record:
                release.set()
        jobs = [dict(texts=['Visible','First']),dict(texts=['Background'])]
        with patch.object(worker,'chapter_http',side_effect=stream),patch.object(worker,'emit',receive), \
                concurrent.futures.ThreadPoolExecutor(1) as pool:
            future = pool.submit(group(backend(),jobs,live=True).run)
            try:
                future.result(timeout=2)
            finally:
                release.set()
        self.assertEqual([512,16384-(200+512+128)-200-128],limits)
        self.assertEqual([0,1],[m['index'] for m in records if m['type']=='chapter'])
        self.assertEqual(1,sum(m['type']=='progress' for m in records))

    def test_resize_waits_for_all_tokenizers_and_lower_window_cap_fails_immediately(self):
        model=backend()
        records,resized=[],[]
        reading,blocked,release=threading.Event(),threading.Event(),threading.Event()
        def tokenize(path,body):
            if 'Long' in body['content']:
                if not reading.wait(1):raise ValueError('serialized tokenization')
                blocked.set()
                return {'tokens':range(12000)}
            reading.set()
            release.wait(3)
            return {'tokens':range(200)}
        model._http.side_effect=tokenize
        model.child=Mock()
        run=group(model,[dict(texts=['Short']),dict(texts=['Long'])])
        model._start=lambda:resized.append((run.active,run.tokenizers))
        with patch.object(worker,'CHILDREN',[model.child]),patch.object(worker,'emit',records.append), \
                patch.object(worker,'chapter_http',return_value='001|完成'), \
                concurrent.futures.ThreadPoolExecutor(1) as pool:
            future=pool.submit(run.run)
            try:
                self.assertTrue(blocked.wait(1.5))
                self.assertEqual([],resized)
            finally:
                release.set()
            future.result(timeout=2)
            self.assertEqual([(0,0)],resized)
            self.assertEqual(2,sum('texts' in m for m in records))
            model.chapter_window=model.window_limit=16384
            run.active=1
            try:
                with self.assertRaisesRegex(ValueError,'CHAPTER_LIMIT'):
                    pool.submit(run._reserve,'Long',1,False,False).result(timeout=.5)
            finally:
                run.event.set()

    def test_cancel_interrupts_all_inference_and_tokenizer_sockets_and_drains_queued_work(self):
        for path in ['/tokenize','/v1/chat/completions']:
            event,records = threading.Event(),[]
            with self.subTest(path=path),server(path) as (model,entered,disconnected), \
                    patch.object(worker,'emit',records.append),concurrent.futures.ThreadPoolExecutor(1) as pool:
                run = group(model,[dict(texts=['One'])]*32,event,live=True)
                run.slots = 8
                future = pool.submit(run.run)
                try:
                    self.assertTrue(entered.wait(3))
                finally:
                    event.set()
                future.result(timeout=2)
                self.assertTrue(disconnected.wait(1))
                self.assertEqual([dict(type='complete',id='g',cancelled=True)],records)
                self.assertEqual((0,0),(run.active,run.reserved))
                model._http = Mock(return_value={'tokens':[1]})
                with patch.object(worker,'chapter_http',return_value='001|新请求'):
                    group(model,[dict(texts=['New'])]).run()
                self.assertEqual(['新请求'],records[-2]['texts'])
                self.assertEqual(dict(type='complete',id='g',cancelled=False),records[-1])
