"""Detect copied four-digit chapter anchors only with local sequential evidence."""
import importlib.util
from pathlib import Path
import threading
import unittest
from unittest.mock import Mock

spec = importlib.util.spec_from_file_location(
    'chapter_long_anchors_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class LongAnchorTests(unittest.TestCase):
    def inspect(self, answers, at=998, total=1080, sources=None, step=619):
        texts = ['Wait!'] * total
        values = ['等等！'] * total
        ids = [i * step % 997 + 1 if i <= 997 else i for i in range(1, total + 1)]
        start = at - 1
        values[start:start + len(answers)] = answers
        if sources:
            texts[start:start + len(sources)] = sources
        return worker.leaked_anchor_run(texts, values, ids)

    def test_pair_in_one_answer_or_adjacent_distinct_answers(self):
        for step in (619, 379):
            self.assertTrue(self.inspect(['嗯！1000走吧。1001后面。'], step=step))
            self.assertTrue(self.inspect(['１０００ 走吧。', '１００１ 后面。'],
                                         sources=['Go!', 'Huh?'], step=step))
        self.assertTrue(self.inspect(['9998走吧。9999后面。'], at=9997, total=10000))

    def test_nearby_real_anchors_and_unbroken_order_are_required(self):
        self.assertFalse(self.inspect(['嗯！1000走吧。'], at=999))
        self.assertFalse(self.inspect(['1000走吧。1002后面。'], at=999))
        self.assertFalse(self.inspect(['1001后面。1000走吧。']))
        self.assertFalse(self.inspect(['1000走吧。1001后面。'], at=970))
        self.assertFalse(self.inspect(['1000走吧。1001后面。'], total=1000))
        self.assertFalse(self.inspect(['1000走吧。', '1001后面。']))
        self.assertFalse(self.inspect(['1000走吧。', '#', '1001后面。'], sources=['Go!', '#', 'Hey!']))
        self.assertFalse(self.inspect(['[V1000]走吧。[V1001]后面。']))
        self.assertFalse(self.inspect(['10000走吧。10001后面。']))

    def test_data_and_units_are_not_anchors(self):
        for result in ('1000年夏天。1001年秋天。', '1000金币。1001金币。', '1000美元。1001欧元。',
                       '1000公里。1001公里。', '1000毫升。1001公斤。', '￥1000一件。￥1001两件。',
                       '1000千克。1001英里。', '1000加元。1001美金。', '1000两白银。1001两白银。',
                       '1000生命值。1001魔法值。', '1000经验值。1001经验值。', '1000代金券。1001代金券。',
                       '1000.5米。1001.5米。', '1000，1001。', '代码1000通过。编号1001通过。'):
            with self.subTest(result=result):
                self.assertFalse(self.inspect([result], at=999))
        for source in ('Rooms 1000 and 1001.', 'One thousand.', 'Read the serial number.', 'Which year?'):
            self.assertFalse(self.inspect(['1000走吧。1001后面。'], at=999, sources=[source]))
        self.assertFalse(self.inspect(['2000年初。2001年末。'], at=1999, total=2100))

    def test_retry_keeps_the_entire_chapter(self):
        texts = ['Wait!'] * 1080
        attempts = []

        def stream(model, prompt, count, event, report):
            attempts.append((count, len(prompt.sources), prompt.retry))
            answers = ['等等！'] * count
            if not prompt.retry:
                answers[997] = '嗯！1000走吧。1001后面。'
            return '\n'.join('%03d|%s' % pair for pair in zip(prompt.ids, answers))

        result = worker.translate_chapter(Mock(compact_slots=False), texts, 'zh-CN', '',
                                          threading.Event(), None, stream)
        self.assertEqual([(1080, 1080, False), (1080, 1080, True)], attempts)
        self.assertEqual(['等等！'] * 1080, result)


if __name__ == '__main__':
    unittest.main()
