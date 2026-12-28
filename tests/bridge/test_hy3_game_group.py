"""Grouped game jobs against an isolated mock server, no GPU or game required."""
from contextlib import contextmanager
import concurrent.futures
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import io
import json
from pathlib import Path
import queue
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


def rolling(jobs, identifier='r', live=False):
    return dict(type='translate',prompt_profile='game-rolling-v1',id=identifier,live=live,
                source_language='en',target_language='zh-CN',chapters=jobs)


@contextmanager
def wire(model):
    """Keep stdin open between messages and exercise the real reader loop."""
    incoming, outgoing = queue.Queue(), queue.Queue()
    def send(message):
        incoming.put('' if message is None else json.dumps(message)+'\n')
    reader_input = Mock()
    reader_input.readline.side_effect = lambda _limit: incoming.get()
    model.compute,model.fallback='test',''
    with patch.object(worker.sys,'argv',['worker.py','--root','.','--model','hy-mt3']), \
            patch.object(worker.sys,'stdin',reader_input),patch.object(worker.sys,'stdout',Mock()), \
            patch.object(worker,'start_backend',return_value=model), \
            patch.object(worker,'emit',outgoing.put):
        reader = threading.Thread(target=worker.main,daemon=True)
        reader.start()
        try:
            assert outgoing.get(timeout=3)['type']=='ready'
            yield send,outgoing
        finally:
            send(None)
            reader.join(timeout=3)
            assert not reader.is_alive()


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


class SingleChapterGenerationTests(unittest.TestCase):
    class Response:
        status = 200

        def __init__(self, clock, entries):
            self.clock, self.entries = clock, entries

        def __iter__(self):
            for delay, content, finish in self.entries:
                self.clock[0] += delay
                if isinstance(content, bytes):
                    yield content
                    continue
                packet = dict(choices=[dict(delta=dict(content=content), finish_reason=finish)])
                yield ('data: ' + json.dumps(packet) + '\n\n').encode()

    @staticmethod
    def model():
        model = backend()
        model.chapter_window = model.window_limit
        model.url = 'http://127.0.0.1:32100'
        return model

    @staticmethod
    def request(identifier, **options):
        return dict(type='translate', prompt_profile='game-chapter-v1', id=identifier,
                    texts=['Hello.', 'Wait.'], **options)

    @staticmethod
    def drain(out):
        frames = []
        while True:
            frames.append(out.get(timeout=3))
            if 'type' not in frames[-1]:
                return frames

    def test_real_delta_clock_and_sequence_span_a_truncated_retry(self):
        clock, emitted = [0], []
        first = self.Response(clock, [(14, '001|', None), (1, '你好。\n', None), (9, '002|', 'length')])
        retry = self.Response(clock, [(2, '001|', None), (4, '你好。\n', None), (1, '002|', None),
                                     (13, '等', None), (1, '一会', None), (15, '。', None),
                                     (30, '', 'stop')])
        with patch.object(worker.time, 'monotonic', lambda: clock[0]), \
                patch.object(worker.http.client, 'HTTPConnection') as connection, \
                patch.object(worker, 'retry_budget', wraps=worker.retry_budget) as budget, \
                wire(self.model()) as (send, out):
            connection.return_value.getresponse.side_effect = [first, retry]

            def record(frame):
                if frame.get('type') == 'generation':
                    emitted.append(clock[0])
                out.put(frame)

            with patch.object(worker, 'emit', record):
                send(self.request('retry', report_generation=True))
                frames = self.drain(out)
            self.assertEqual(2, connection.return_value.getresponse.call_count)
            budget.assert_called_once()
            self.assertEqual((65536 - 200 - 128, 1), budget.call_args.args[3])
        self.assertEqual([15, 30, 45, 60], emitted)
        self.assertEqual([dict(type='generation', id='retry', seq=i) for i in range(1, 5)],
                         [f for f in frames if f.get('type') == 'generation'])
        self.assertEqual([dict(type='progress', id='retry', done=1)],
                         [f for f in frames if f.get('type') == 'progress'])
        self.assertEqual(['你好。', '等一会。'], frames[-1]['texts'])
        self.assertFalse(frames[-1]['cancelled'])

    def test_ping_empty_delta_and_legacy_clients_never_emit_activity(self):
        clock = [0]
        with patch.object(worker.time, 'monotonic', lambda: clock[0]), \
                patch.object(worker.http.client, 'HTTPConnection') as connection, \
                wire(self.model()) as (send, out):
            for index, opt in enumerate([None, False, 1, 'true', True, True]):
                with self.subTest(opt=opt):
                    args = {} if opt is None else dict(report_generation=opt)
                    connection.return_value.getresponse.return_value = self.Response(clock, [
                        (20, b': ping\n', None), (20, b'data: {"choices":[]}\n', None),
                        (20, '', None), (20, None, None), (20, '001|你好。\n002|等等。', 'stop')])
                    send(self.request(index, **args))
                    frames = self.drain(out)
                    expected = [dict(type='generation', id=index, seq=1)] if opt is True else []
                    self.assertEqual(expected, [f for f in frames if f.get('type') == 'generation'])
                    self.assertEqual(['你好。', '等等。'], frames[-1]['texts'])

    def test_cancellation_suppresses_late_generation_callback_and_completion(self):
        clock, entered = [0], threading.Event()

        def delayed(model, prompt, count, event, report, available, generated=None):
            clock[0] += 15
            if generated:
                generated()
            entered.set()
            if not event.wait(timeout=2):
                raise AssertionError('Reader did not pass cancellation to the active request')
            clock[0] += 30
            if generated:
                generated()
            raise worker.TranslationCancelled()

        with patch.object(worker.time, 'monotonic', lambda: clock[0]), \
                patch.object(worker, 'chapter_http', side_effect=delayed), \
                wire(self.model()) as (send, out):
            send(self.request('cancel-one', report_generation=True))
            self.assertTrue(entered.wait(timeout=2))
            send(dict(type='cancel', id='cancel-one'))
            frames = self.drain(out)
        self.assertEqual([dict(type='generation', id='cancel-one', seq=1),
                          dict(id='cancel-one', texts=[], cancelled=True)], frames)

    def test_generation_does_not_claim_success_or_add_an_extra_attempt(self):
        clock = [0]
        with patch.object(worker.time, 'monotonic', lambda: clock[0]), \
                patch.object(worker.http.client, 'HTTPConnection') as connection, \
                wire(self.model()) as (send, out):
            connection.return_value.getresponse.side_effect = [
                self.Response(clock, [(16, '001|你', 'length')]) for _ in range(2)]
            send(self.request('failed', report_generation=True, report_chapter_errors=True))
            frames = self.drain(out)
            self.assertEqual(2, connection.return_value.getresponse.call_count)
        self.assertEqual([dict(type='generation', id='failed', seq=1),
                          dict(type='generation', id='failed', seq=2),
                          dict(id='failed', error='OUTPUT_LIMIT')], frames)


class RollingGroupTests(unittest.TestCase):
    def test_retry_generation_only_for_real_deltas_and_opted_in_clients(self):
        # The first attempt reached the penultimate line. No further visible
        # progress is possible, even across a six-minute retry.
        class Response:
            status = 200
            def __init__(self, entries):
                self.entries = entries
            def __iter__(self):
                for seconds, content, finish in self.entries:
                    clock[0] += seconds
                    packet = dict(choices=[dict(delta=dict(content=content),finish_reason=finish)])
                    yield ('data: '+json.dumps(packet)+'\n\n').encode()
        for opt_in in (False, True):
            clock = [0]
            model = backend()
            model.url = 'http://127.0.0.1:32100'
            job = dict(texts=['Hello.', 'Wait.'])
            request = rolling([job])
            request['report_activity'] = True
            if opt_in:
                request['report_generation'] = True
            group = worker.GameGroup(model,'hy-mt3',request,threading.Event())
            frames = []
            first = Response([(0, '001|你好。\n', 'length')])
            retry = Response([(20, '', None), (20, '001|你', None), (1, '好。\n', None),
                              (20, '002|', None)] + [(20,'等',None)] * 16 + [(0,'。','stop')])
            with patch.object(worker.time, 'monotonic', lambda: clock[0]), \
                    patch.object(worker.http.client, 'HTTPConnection') as connection, \
                    patch.object(worker, 'emit', frames.append):
                connection.return_value.getresponse.side_effect = [first,retry]
                self.assertEqual(['你好。','等'*16+'。'], group._translate(0,job))
                self.assertEqual(2, connection.return_value.getresponse.call_count)
            self.assertEqual([1], [r['done'] for r in frames if r['type']=='progress'])
            self.assertEqual(list(range(1,19)) if opt_in else [],
                             [r['seq'] for r in frames if r['type']=='generation'])

    def test_known_positions_roundtrip_single_group_then_rolling_refill(self):
        job=dict(texts=['One','Kept [V001]','Two'],known=[1])
        def stream(model,prompt,count,event,report,available,*rest):
            self.assertEqual(['One','Kept [V001]','Two','简体中文：','001|One','002|Two'],prompt.splitlines()[1:])
            self.assertEqual(2,count)
            return '001|一\n002|二'
        expected=['一','Kept [V001]','二']
        with patch.object(worker,'chapter_http',side_effect=stream) as http,wire(backend()) as (send,out):
            send(dict(type='translate',prompt_profile='game-chapter-v1',id='single',**job))
            self.assertEqual(expected,out.get(timeout=2)['texts'])
            send(dict(type='translate',prompt_profile='game-offline-v1',id='fixed',chapters=[job]))
            self.assertEqual(expected,out.get(timeout=2)['texts'])
            self.assertEqual('complete',out.get(timeout=2)['type'])
            send(rolling([job]))
            send(dict(type='refill',id='r',index=1,chapter=job))
            send(dict(type='finish',id='r'))
            self.assertEqual(expected,out.get(timeout=2)['texts'])
            self.assertEqual(expected,out.get(timeout=2)['texts'])
            self.assertEqual('complete',out.get(timeout=2)['type'])
            self.assertEqual(4,http.call_count)

    def test_offline_retry_does_not_wait_for_another_active_chapter(self):
        peer,release=threading.Event(),threading.Event()
        available=[]
        def stream(model,prompt,count,event,report,limit,*rest):
            if 'Slow' in prompt:
                peer.set()
                release.wait(3)
            else:
                available.append(limit)
                if len(available)==1:
                    if not peer.wait(1):raise ValueError('no peer')
                    raise worker.ChapterTruncated(1)
            return '001|一\n002|二'
        with patch.object(worker,'chapter_http',side_effect=stream),wire(backend()) as (send,out):
            send(rolling([dict(texts=['Slow','Peer']),dict(texts=['Fast','Retry'])]))
            send(dict(type='finish',id='r'))
            try:
                first=out.get(timeout=1.5)
                self.assertEqual(dict(type='chapter',id='r',index=1,texts=['一','二']),first)
                self.assertEqual([512,1024],available)
            finally:
                release.set()
            self.assertEqual(0,out.get(timeout=2)['index'])
            self.assertEqual('complete',out.get(timeout=2)['type'])

    def test_live_start_protects_visible_chapter_then_opens_all_slots(self):
        release, end, one, many = (threading.Event() for _ in range(4))
        calls = []
        lock = threading.Lock()

        def stream(model,prompt,count,event,report,available,sent,scope,penalty):
            if sent:
                sent()
                report(1)
                release.wait(4)
            else:
                with lock:
                    calls.append(prompt)
                    if len(calls) == 1:
                        one.set()
                    if len(calls) == 4:
                        many.set()
                end.wait(4)
            return '001|结果\n002|结束' if sent else '001|结果'

        with patch.object(worker,'chapter_http',side_effect=stream),wire(backend()) as (send,out):
            send(rolling([dict(texts=['One','Two'])]+[dict(texts=['One']) for _ in range(4)],live=True))
            send(dict(type='finish',id='r'))
            try:
                self.assertTrue(one.wait(2))
                self.assertFalse(many.wait(.06))
                self.assertEqual(1,len(calls))
                release.set()
                self.assertTrue(many.wait(2))
            finally:
                release.set()
                end.set()
            results = [out.get(timeout=2) for _ in range(7)]
            self.assertEqual(list(range(5)),sorted(r['index'] for r in results if r['type']=='chapter'))
            self.assertEqual('complete',results[-1]['type'])

    def test_refill_before_slow_sibling_and_finish_drains_outstanding_work(self):
        release = threading.Event()
        def stream(model,prompt,count,event,report,available,sent,scope,penalty):
            if sent:
                sent()
                report(1)
                release.wait(3)
                return '001|第一行\n002|第二行'
            return '001|补位'
        context = dict(previous='',following='',utterance='',speaker='',terms='',kind='ui',related='')
        with patch.object(worker,'chapter_http',side_effect=stream),wire(backend()) as (send,out):
            send(rolling([dict(texts=['One','Two']),dict(texts=['Other'])],live=True))
            try:
                self.assertEqual(dict(type='progress',id='r',index=0,done=1),out.get(timeout=2))
                self.assertEqual(1,out.get(timeout=2)['index'])
                send(dict(type='refill',id='r',index=2,chapter=dict(texts=['Enter'],contexts=[context])))
                self.assertEqual(dict(type='chapter',id='r',index=2,texts=['补位']),out.get(timeout=2))
                send(dict(type='refill',id='r',index=3,chapter=dict(texts=['Bad [V1]'])))
                send(dict(type='finish',id='r'))
                send(dict(type='refill',id='r',index=4,chapter=dict(texts=['Late'])))
                self.assertEqual(dict(type='chapter',id='r',index=3,error='CHAPTER_MARKERS'),out.get(timeout=2))
                with self.assertRaises(queue.Empty):out.get(timeout=.03)
            finally:
                release.set()
            self.assertEqual(0,out.get(timeout=2)['index'])
            self.assertEqual(dict(type='complete',id='r',cancelled=False),out.get(timeout=2))

    def test_multi_window_indices_and_explicit_finish_after_all_results(self):
        # An initial request may be followed immediately by 31 more admissions.
        with patch.object(worker,'chapter_http',return_value='001|成功'),wire(backend()) as (send,out):
            send(rolling([dict(texts=['First'])]))
            def refill(i):
                send(dict(type='refill',id='r',index=i,chapter=dict(texts=['Row '+str(i)])))
            for i in range(1,32):refill(i)
            received=[]
            for i in range(100):
                row=out.get(timeout=2)
                self.assertEqual(['成功'],row['texts'])
                received.append(row['index'])
                if i+32<100:refill(i+32)
            self.assertCountEqual(range(100),received)
            with self.assertRaises(queue.Empty):out.get(timeout=.05)
            send(dict(type='finish',id='r'))
            self.assertEqual(dict(type='complete',id='r',cancelled=False),out.get(timeout=2))

    def test_cancel_idle_late_frames_next_session_and_eof(self):
        with server(None) as (model,_,_),wire(model) as (send,out):
            send(rolling([dict(texts=['One'])]))
            self.assertEqual(['测试。'],out.get(timeout=2)['texts'])
            send(dict(type='cancel',id='r'))
            send(dict(type='refill',id='r',index=1,chapter=dict(texts=['Stale'])))
            self.assertEqual(dict(type='complete',id='r',cancelled=True),out.get(timeout=1))
            send(rolling([dict(texts=['Two'])],'new'))
            send(dict(type='refill',id='r',index=1,chapter=dict(texts=['Stale'])))
            send(dict(type='finish',id='r'))
            self.assertEqual(dict(type='chapter',id='new',index=0,texts=['测试。']),out.get(timeout=2))
            send(None)
            self.assertEqual(dict(type='complete',id='new',cancelled=True),out.get(timeout=1))

    def test_cancel_active_connections_without_finish(self):
        with server('/tokenize') as (model,entered,disconnected),wire(model) as (send,out):
            send(rolling([dict(texts=['Wait'])]))
            self.assertTrue(entered.wait(2))
            send(dict(type='cancel',id='r'))
            self.assertEqual(dict(type='complete',id='r',cancelled=True),out.get(timeout=1))
            self.assertTrue(disconnected.wait(1))

    def test_protocol_rejects_overflow_duplicate_gap_bool_and_missing_task(self):
        for count,index in [(32,32),(2,1),(2,3),(1,True),(1,'1'),(1,1)]:
            with self.subTest(count=count,index=index):
                feed=worker.RollingFeed(count,threading.Event())
                frame=dict(type='refill',id='r',index=index)
                if type(index) is not int or index!=count or count==32:frame['chapter']={}
                feed.control(frame)
                self.assertTrue(feed.event.is_set())
                self.assertIsNone(feed.take())
                self.assertEqual([],feed.pending)
        with patch.object(worker,'ROLLING_IDLE_SECONDS',.025):
            feed=worker.RollingFeed(1,threading.Event())
            feed.delivered()
            self.assertIsNone(feed.take())
            self.assertTrue(feed.event.is_set())

    def test_only_small_offline_refills_can_pass_blocked_head_for_bounded_time(self):
        run=worker.GameGroup(backend(),'hy-mt3',rolling([dict(texts=['One'])]),threading.Event())
        head,ticket=object(),object()
        run.slots=32
        run.grants=16
        run.waiters={head:(16,10000),ticket:(24,800)}
        run.reserved=9000
        self.assertFalse(run._defer(head,ticket,800))
        self.assertTrue(run._defer(head,ticket,2200))
        run.live=True
        self.assertTrue(run._defer(head,ticket,800))
        run.live=False
        run.reserved=5900
        self.assertTrue(run._defer(head,ticket,800))
        run.reserved=9000
        run.grants=24
        self.assertTrue(run._defer(head,ticket,800))
        self.assertFalse(run._defer(head,head,10000))
        run.priority_waiting=True
        self.assertTrue(run._defer(head,head,10000))

    def test_offline_small_cpu_isolates_large_prefills_in_either_order(self):
        for device,live,slots,first,second,blocked in [
                ('cpu', False, 2, 4096, 1024, True),
                ('cpu', False, 2, 1024, 4096, True),
                ('cpu', False, 2, 4095, 1024, False),
                ('cpu', False, 3, 4096, 1024, False),
                ('cuda',False, 2, 4096, 1024, False),
                ('cpu', True,  2, 4096, 1024, False)]:
            with self.subTest(device=device,live=live,slots=slots,first=first,second=second):
                model=backend()
                model.device,model.slots=device,slots
                run=worker.GameGroup(model,'hy-mt3',rolling([dict(texts=['One'])],live=live),threading.Event())
                # Simulate completion at the first capacity wait, without a timer race.
                def finish_first(timeout):
                    self.assertEqual((1,first),(run.active,run.reserved))
                    run.active=run.reserved=0
                with patch.object(worker,'chapter_budget',side_effect=[(200,first),(200,second)]), \
                        patch.object(run.capacity,'wait',side_effect=finish_first) as wait:
                    run._reserve('First',1,False,False)
                    run._reserve('Second',1,False,False)
                self.assertEqual(int(blocked),wait.call_count)
                self.assertEqual((1,second) if blocked else (2,first+second),(run.active,run.reserved))
                self.assertFalse(run.waiters)

    def test_limited_backfill_keeps_slots_available_for_head(self):
        model=backend()
        model._http.side_effect=lambda path,body:{'tokens':range(4500 if body['content']=='Big' else 160)}
        event=threading.Event()
        run=worker.GameGroup(model,'hy-mt3',rolling([dict(texts=['One'])]),event)
        run.slots=4
        def release(n):
            with run.capacity:
                run.active-=1
                run.reserved-=n
                run.capacity.notify_all()
        def small():
            n,_=run._reserve('Small',1,False,False)
            self.assertLessEqual(run.reserved,model.chapter_window)
            release(n)
        occupied,_=run._reserve('Big',1,False,False)
        with concurrent.futures.ThreadPoolExecutor(2)as pool:
            try:
                other=pool.submit(run._reserve,'Big',1,False,False)
                with run.capacity:
                    self.assertTrue(run.capacity.wait_for(lambda:bool(run.waiters),timeout=1))
                for _ in range(5):
                    pool.submit(small).result(timeout=2)
                held=pool.submit(small)
                with self.assertRaises(concurrent.futures.TimeoutError):held.result(timeout=.05)
                release(occupied)
                n,_=other.result(timeout=2)
                release(n)
                held.result(timeout=2)
                self.assertEqual((0,0,{}),(run.active,run.reserved,run.waiters))
            finally:
                event.set()

    def test_backfill_stops_for_an_older_resize_then_resumes(self):
        model=backend()
        model.child=Mock()
        model._start=Mock()
        model._http.side_effect = lambda path,body: {'tokens':range(12000 if 'Large' in body['content'] else 200)}
        event=threading.Event()
        run=worker.GameGroup(model,'hy-mt3',rolling([dict(texts=['One'])]),event)
        run.slots=4
        def release(budget):
            with run.capacity:
                run.active-=1
                run.reserved-=budget
                run.capacity.notify_all()
        def small_job():
            budget,_=run._reserve('Short',1,False,False)
            release(budget)
        occupied,_=run._reserve('Short',1,False,False)
        with patch.object(worker,'CHILDREN',[model.child]),concurrent.futures.ThreadPoolExecutor(2) as pool:
            try:
                large=pool.submit(run._reserve,'Large',1,False,False)
                with run.capacity:
                    self.assertTrue(run.capacity.wait_for(lambda:bool(run.waiters),timeout=.5))
                for _ in range(4):small_job()
                fifth=pool.submit(small_job)
                with self.assertRaises(concurrent.futures.TimeoutError):fifth.result(timeout=.04)
                release(occupied)
                reserved,_=large.result(timeout=1)
                release(reserved)
                fifth.result(timeout=1)
                self.assertEqual((0,0,{}),(run.active,run.reserved,run.waiters))
                self.assertEqual(32768,model.chapter_window)
            finally:
                event.set()


class GameGroupTests(unittest.TestCase):
    def test_only_game_uses_unified_pool_and_adaptive_cpu_threads(self):
        for logical, expected in [(1,1),(4,1),(16,7),(128,8)]:
            with patch.object(worker.os,'process_cpu_count',return_value=logical,create=True):
                self.assertEqual(expected,worker.game_threads())
        for usage,device in [('game','cuda'),('game','cpu'),('browser','cpu'),('standalone','cpu')]:
            with patch.object(worker, 'CHILDREN', []), patch.object(worker.subprocess,'Popen') as start, \
                    patch.object(worker.HyMt,'_http',return_value={'status':'ok','default_generation_settings':{'n_ctx':32768}}), \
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
        with server(None) as (model,_,_),patch.object(worker,'start_backend',return_value=model), \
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

    def test_output_limit_retries_whole_job_with_bounded_growth_and_monotone_progress(self):
        records, limits = [], []
        def stream(model,prompt,count,event,report,available,sent,scope,penalty):
            self.assertEqual(1.05,penalty)
            limits.append((available,count))
            report(1)
            if len(limits)==1:raise ValueError('OUTPUT_LIMIT')
            return '001|首行\n002|次行'
        with patch.object(worker,'chapter_http',side_effect=stream),patch.object(worker,'emit',records.append):
            group(backend(),[dict(texts=['One','Two'])],live=True).run()
        self.assertEqual([(512,2),(1024,2)],limits)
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
        self.assertEqual([512,1024],limits)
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
