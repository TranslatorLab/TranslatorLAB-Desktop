"""Actual localhost HTTP cancellation, without loading a model or a game."""
import concurrent.futures
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
from pathlib import Path
import select
import threading
import time
import unittest

spec = importlib.util.spec_from_file_location('worker_http_cancel_test',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


@contextmanager
def controlled_server(wait_in_body=False, tokenize=False):
    entered, disconnected, release = threading.Event(), threading.Event(), threading.Event()
    requests = []
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            payload = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
            requests.append((self.path, payload, self.headers.get('Authorization')))
            source = payload.get('content', '') if self.path == '/tokenize' else payload['messages'][0]['content']
            slow = 'slow' in source and (not tokenize or self.path == '/tokenize')
            if 'bad' in source:
                entered.wait(3)
                self.send_error(500)
                return
            data = json.dumps({'tokens': [1]} if self.path == '/tokenize' else
                {'choices': [{'finish_reason': 'stop', 'message': {'content': '当前句。'}}]}).encode()
            if slow:
                if wait_in_body:
                    self.send_response(200)
                    self.send_header('Content-Length', str(len(data)))
                    self.end_headers()
                    self.wfile.write(data[:1])
                    self.wfile.flush()
                entered.set()
                deadline = time.monotonic() + 5
                while not release.is_set() and time.monotonic() < deadline:
                    ready, _, _ = select.select([self.connection], [], [], .02)
                    if ready and self.connection.recv(1) == b'':
                        disconnected.set()
                        return
            try:
                if not slow or not wait_in_body:
                    self.send_response(200)
                    self.send_header('Content-Length', str(len(data)))
                    self.end_headers()
                    self.wfile.write(data)
                else:
                    self.wfile.write(data[1:])
            except OSError:
                disconnected.set()
    server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
    server.daemon_threads = True
    serving = threading.Thread(target=server.serve_forever, kwargs={'poll_interval': .02}, daemon=True)
    serving.start()
    backend = object.__new__(worker.HyMt)
    backend.url = 'http://127.0.0.1:' + str(server.server_port)
    backend.key = 'controlled-test-key'
    try:
        yield backend, entered, disconnected, release, requests
    finally:
        release.set()
        server.shutdown()
        server.server_close()
        serving.join(timeout=2)


class HttpCancellationTests(unittest.TestCase):
    def assert_interruptible(self, wait_in_body=False, tokenize=False):
        with controlled_server(wait_in_body, tokenize) as (backend, entered, disconnected, release, requests):
            cancelled, delivered = threading.Event(), []
            contexts = [{'kind': 'dialogue', 'previous': '', 'terms': '', 'speaker': ''}] if tokenize else None
            with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
                result = pool.submit(backend.translate, ['slow'], cancelled,
                    lambda *item: delivered.append(item), contexts=contexts)
                try:
                    self.assertTrue(entered.wait(2), 'Slow request never reached the HTTP server')
                    started = time.monotonic()
                    cancelled.set()
                    self.assertIsNone(result.result(timeout=1.5))
                    self.assertLess(time.monotonic() - started, 1.5)
                    self.assertTrue(disconnected.wait(1), 'Native HTTP request was left connected')
                    self.assertEqual([], delivered)
                    # The same worker accepts the priority fragment immediately
                    # after the cancelled batch's terminal drain.
                    self.assertEqual(['当前句。'], backend.translate(['current'], threading.Event()))
                    self.assertTrue(all(row[2] == 'Bearer controlled-test-key' for row in requests))
                finally:
                    cancelled.set()
                    release.set()

    def test_cancel_interrupts_wait_for_response_headers_and_allows_next_fragment(self):
        self.assert_interruptible()

    def test_cancel_interrupts_partial_response_body(self):
        self.assert_interruptible(wait_in_body=True)

    def test_cancel_interrupts_prompt_tokenization(self):
        self.assert_interruptible(tokenize=True)

    def test_failed_fragment_interrupts_inflight_siblings_before_terminal_error(self):
        with controlled_server() as (backend, entered, disconnected, release, requests):
            cancelled, delivered = threading.Event(), []
            with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
                result = pool.submit(backend.translate, ['slow', 'bad'], cancelled,
                    lambda *item: delivered.append(item))
                try:
                    with self.assertRaises(worker.urllib.error.HTTPError):
                        result.result(timeout=1.5)
                    self.assertTrue(cancelled.is_set())
                    self.assertTrue(disconnected.wait(1))
                    self.assertEqual([], delivered)
                finally:
                    cancelled.set()
                    release.set()

    def test_cancelled_request_does_not_open_a_socket(self):
        with controlled_server() as (backend, entered, disconnected, release, requests):
            cancelled = threading.Event()
            cancelled.set()
            self.assertIsNone(backend.translate(['slow'], cancelled))
            self.assertEqual([], requests)

    def test_http_transport_rejects_non_loopback_addresses(self):
        backend = object.__new__(worker.HyMt)
        backend.url, backend.key = 'http://example.com:80', 'unused'
        with self.assertRaisesRegex(ValueError, '^INVALID_REQUEST$'):
            backend._http('/health')


if __name__ == '__main__':
    unittest.main()
