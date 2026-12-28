"""Invalid Unicode must be handled before accepting a group or a chapter."""
import importlib.util
from pathlib import Path
import threading
import unittest
from unittest.mock import Mock

spec = importlib.util.spec_from_file_location(
    'draft_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class DraftUnicodeTests(unittest.TestCase):
    def test_grammar_discourages_decoder_replacements(self):
        grammar = worker.chapter_grammar(['I must find the way home today.', '[V001]Next'], True, chinese=True)
        for rule in ('body', 'span', 'onset', 'c'):
            line = next(row for row in grammar.splitlines() if row.startswith(rule+' ::= '))
            self.assertIn(r'\ufffd', line)

    def test_single_damaged_row_retried_with_context(self):
        lines = ['Wait here.', 'Good morning, [V002]!', 'Take care!']
        reply = Mock(side_effect=[
            '001|请等等。\n002|早上好�[V002]！\n003|保重！',
            '001|等一会儿。\n002|早上好，[V002]！\n003|再见！'])
        actual = worker.translate_chapter(None, lines, 'zh-CN', '', threading.Event(), None, stream=reply)
        self.assertEqual(['等一会儿。', '早上好，[V002]！', '再见！'], actual)
        self.assertEqual(2, reply.call_count)
        self.assertIn('Take care!', reply.call_args.args[1])

    def test_complementary_retry_is_checked_after_combining(self):
        reply = Mock(side_effect=['001|告别�\n002|明天见。', '001|再见。\n002|明天�见。'])
        actual = worker.translate_chapter(None, ['Goodbye.', 'See you tomorrow.'], 'zh-CN',
                                          '', threading.Event(), None, stream=reply)
        self.assertEqual(['再见。', '明天见。'], actual)

    def test_persistently_broken_response_is_not_published(self):
        answer = Mock(return_value='001|早上好♥�')
        with self.assertRaisesRegex(ValueError, 'CHAPTER_OUTPUT_REJECTED'):
            worker.translate_chapter(None, ['Good morning!'], 'zh-CN', '',
                                     threading.Event(), None, stream=answer)
        self.assertEqual(2, answer.call_count)

    def test_isolated_ui_keeps_unaffected_items(self):
        self.assertEqual([None, '退出'],worker.game_batch_rows(
            '001|菜�单\n002|退出', ['Menu','Exit'], [{'kind':'ui'}]*2, 'zh-CN', True))
        with self.assertRaisesRegex(ValueError,'INVALID_OUTPUT'):
            worker.game_batch_rows('001|小�明', ['Alex'], [{'kind':'name'}], 'zh-CN')
        self.assertFalse(worker.damaged_unicode('A�B', '甲�乙'))
        self.assertTrue(worker.damaged_unicode('A�B', '甲��乙'))
        self.assertFalse(worker.damaged_unicode('A♥', '甲♥'))
