"""Check chapter transport limits independently of SSE delta boundaries."""
import importlib.util
import json
from pathlib import Path
import threading
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location(
    'chapter_stream_limits_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class Response(list):
    status = 200


class ChapterStreamLimitsTests(unittest.TestCase):
    def receive(self, sources, chunks, ids=None, finish='stop', event=None, generated=None):
        prompt = worker.ChapterPrompt('chapter', 'grammar', None)
        prompt.sources = sources
        prompt.ids = ids
        model = Mock(url='http://127.0.0.1:32100', key='test')
        packets = Response()
        for chunk in chunks:
            packet = {'choices': [{'delta': {'content': chunk}}]}
            packets.append(('data: ' + json.dumps(packet) + '\n').encode())
        packets.append(('data: ' + json.dumps({'choices': [{'finish_reason': finish}]}) + '\n').encode())
        progress = []
        with patch.object(worker.http.client, 'HTTPConnection') as connection:
            connection.return_value.getresponse.return_value = packets
            text = worker.chapter_http(model, prompt, len(sources), event or threading.Event(),
                                       progress.append, 65536, scope=Mock(), generated=generated)
        return text, progress

    def test_long_chapter_in_one_packet_or_split_inside_rows(self):
        ids = [i * 619 % 997 + 1 if i <= 997 else i for i in range(1, 1003)]
        sources = ['#' if i % 11 == 0 else 'Wait here.' for i in range(len(ids))]
        rows = ['%03d|%s' % (key, '#' if src == '#' else '好' * 75)
                for key, src in zip(ids, sources)]
        raw = '\n'.join(rows)
        self.assertGreater(len(raw), 65536)
        expected = self.receive(sources, raw.splitlines(True), ids)
        self.assertEqual(raw, expected[0])
        self.assertEqual(expected, self.receive(sources, [raw], ids))
        chunks = [raw[i:i+192] for i in range(0, len(raw), 192)]
        self.assertEqual(expected, self.receive(sources, chunks, ids))

    def test_each_row_and_incomplete_tail_use_their_own_source(self):
        # The limit includes the ID and any newline already received.
        short = '001|' + '好' * 175 + '\n'
        long = '002|' + '等' * 276
        sources = ['#', 'x' * 40]
        self.assertEqual(short + long, self.receive(sources, [short + long])[0])
        for chunks in ([short + long + '！'], [short + long, '！'],
                       [short[:-1], '！\n' + long], [short + long + '\n']):
            with self.subTest(sizes=list(map(len, chunks))), self.assertRaisesRegex(ValueError, '^CHAPTER_ALIGNMENT$'):
                self.receive(sources, chunks)

    def test_absolute_row_and_total_limits(self):
        sources = ['x' * 13100] * 8
        rows = ['%03d|' % i + 'a' * 65531 + '\n' for i in range(1, 9)]
        raw = ''.join(rows)
        self.assertEqual(512 * 1024, len(raw))
        self.assertEqual(raw, self.receive(sources, [raw])[0])
        for chunks in ([raw, 'x'], [rows[0][:-1] + 'ab'], [rows[0][:-1], 'a\n']):
            with self.subTest(sizes=list(map(len, chunks))), self.assertRaisesRegex(ValueError, '^INVALID_OUTPUT$'):
                self.receive(sources, chunks)

    def test_overlong_row_is_distinct_from_a_missing_row(self):
        with self.assertRaises(ValueError) as long_row:
            self.receive(['Short'],['001|'+'行'*181])
        with self.assertRaises(ValueError) as wrong_row:
            self.receive(['Short'],['002|不对\n'])
        self.assertEqual('CHAPTER_ROW_LIMIT',worker.worker_error_code(long_row.exception,True,True))
        self.assertEqual('CHAPTER_ALIGNMENT',worker.worker_error_code(long_row.exception,True))
        self.assertEqual('CHAPTER_ALIGNMENT',worker.worker_error_code(wrong_row.exception,True,True))

    def test_alignment_cancellation_and_finish_status(self):
        sources = ['Hi', 'Hello']
        first = '001|你好\n'
        with self.assertRaisesRegex(ValueError, '^CHAPTER_ALIGNMENT$'):
            self.receive(sources, [first + first])
        with self.assertRaises(worker.ChapterTruncated) as limited:
            self.receive(sources, [first], finish='length')
        self.assertEqual(1, limited.exception.completed)
        with self.assertRaisesRegex(ValueError, '^INFERENCE_FAILED$'):
            self.receive(sources, [first], finish=None)
        event = threading.Event()
        with self.assertRaises(worker.TranslationCancelled):
            self.receive(sources, [first, '002|嗨'], event=event, generated=event.set)


if __name__ == '__main__':
    unittest.main()
