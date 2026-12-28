"""Three dots at either end of narration cannot replace all of its words."""
import importlib.util
from pathlib import Path
import re
import threading
import unittest

spec = importlib.util.spec_from_file_location(
    'ellipsis_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class EllipsisAsideTests(unittest.TestCase):
    source = '...Helena and Theodore wandered slowly...'

    def damaged(self, source, value, target='zh-CN'):
        return worker.chapter_rows('001|早上好。\n002|'+value, ['Good morning.', source], target)[1]

    def test_punctuation_alone_is_not_a_sentence(self):
        for target in ('zh-CN', 'zh-TW'):
            for value in ('...', '……', '......', '…！？', '（...）', '—', '... 123 ...'):
                with self.subTest(target=target, value=value):
                    self.assertEqual([1], self.damaged(self.source, value, target))
        self.assertEqual([1], self.damaged('...We are almost home...', '...'))
        self.assertEqual([1], self.damaged("...The guard can't wait...", '...'))

    def test_names_and_visible_text_remain_available(self):
        for value in ('...Helena和Theodore慢慢走着……', '......“他们走了。”', '……小路很长。',
                      '...Rita...', '……好。', '走', '（走吧。）'):
            with self.subTest(value=value):
                self.assertEqual([], self.damaged(self.source, value))
        for source in ('...', '......', '...!!...', '...Ha ha ha ha...', '...Max and Sam...',
                       '...The New North Gate...', '...Ahora salen muy despacio...',
                       '...Take the map.', 'We are almost home...', '…We are almost home…',
                       '...radio.channel.name...', '...Map 22...'):
            with self.subTest(source=source):
                self.assertEqual([], self.damaged(source, '...'))
        self.assertEqual([], worker.chapter_rows('001|...', [self.source], 'fr')[1])
        self.assertEqual([], self.damaged('[V001]...[V002]', '[V001]...[V002]'))
        self.assertEqual([1], self.damaged('[V001]...[V002]', '[V002]...[V001]'))

    def test_grammar_requires_a_visible_start_after_optional_punctuation(self):
        for bounded in (False, True):
            grammar = worker.chapter_grammar([self.source], bounded, None, True, dialogue=True)
            root = grammar.splitlines()[0]
            self.assertIn('asideword', root)
            self.assertIn(r'asideword ::= [A-Za-z\u3400-\u9fff]', grammar)
            classes = dict(line.split(' ::= ', 1) for line in grammar.splitlines()[1:])
            for text in ('...H', '……行', '......“林', '（好'):
                self.assertTrue(all(re.fullmatch(classes['asidepunct'], c) for c in text[:-1]))
                self.assertIsNone(re.fullmatch(classes['asidepunct'], text[-1]))
                self.assertIsNotNone(re.fullmatch(classes['asideword'], text[-1]))
            if bounded:
                # The first punctuation consumes one character of the old cap.
                cap = len(self.source)+9
                self.assertIn(f'asideword plaint{cap}?', root)
                self.assertIn(f'beforeword{cap}', root)
                self.assertIn('beforeword1 ::= asideword\n', grammar)
                self.assertNotIn(f'beforeword{cap+1} ::=', grammar)
                self.assertIn(f'beforeword{cap} ::= asideword plaint{cap-1}? | asidepunct beforeword{cap-1}', grammar)
                chars = next(line for line in grammar.splitlines() if line.startswith('asidepunct ::= '))
                self.assertIn('0-9０-９', chars)
                self.assertIn('A-Za-z', chars)
            else:
                self.assertIn('asidepunct* asideword span', root)
        for src, opts in [(self.source, dict(refs={0})), (self.source, dict(chinese=False)),
                          (self.source, dict(dialogue=False)), ('...Who is [V001] today...', {}),
                          ('...Alice and Bob...', {}), ('...', {})]:
            options = dict(chinese=True, dialogue=True, bounded=True)
            options.update(opts)
            self.assertNotIn('asideword', worker.chapter_grammar([src], **options))

    def test_only_one_whole_chapter_retry_including_cached_context(self):
        rows = ['Keep the first line.', self.source, 'Wait for me.']
        good = ['...两人慢慢走着……', '等一下。']
        for repair in (True, False):
            calls = []
            def stream(backend, prompt, count, event, report):
                calls.append((prompt.retry, count))
                self.assertTrue(all(s in prompt for s in rows))
                return '001|'+(good[0] if repair and prompt.retry else '...')+'\n002|'+good[1]
            def run():
                return worker.translate_chapter(None, rows, 'zh-CN', '', threading.Event(), None, stream, [0])
            if repair:
                self.assertEqual([rows[0]]+good, run())
            else:
                with self.assertRaisesRegex(ValueError, 'CHAPTER_OUTPUT_REJECTED'):
                    run()
            self.assertEqual([(False, 2), (True, 2)], calls)
