"""A complete dialogue row must not collapse to an opening or closing parenthesis."""
import importlib.util
from pathlib import Path
import threading
import unittest

spec = importlib.util.spec_from_file_location(
    'orphan_parenthesis_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class OrphanParenthesisTests(unittest.TestCase):
    sources = ["*speaks quietly* Oh... please, come closer...",
               "Sure, thanks. We don't need to rush.",
               "Yes, I'm ready. Thank you.", "Well... ha-ha."]

    def test_single_bracket_is_rejected_in_mixed_chinese_chapter(self):
        for target in ('zh-CN', 'zh-TW'):
            for mark in '()（）':
                for source in self.sources + ['Well… he-he!', 'Sure... ho-ho?']:
                    with self.subTest(target=target, source=source, mark=mark):
                        rows = '001|有客人。\n002|  '+mark+'  \n003|请坐。'
                        values, bad = worker.chapter_rows(rows, ['Guests!', source, 'Please sit.'], target)
                        self.assertEqual([1], bad)
                        self.assertEqual(mark, values[1])

    def test_preserve_asides_binding_help_masks_and_sounds(self):
        cases = [(self.sources[1], value) for value in ['(...)', '（……）', '(谢谢。)', '（好。）', '好']]
        cases += [(source, '(') for source in [
            'Press the left key.', 'Name the opening parenthesis.', 'Check this symbol.',
            'Which of these brackets?', 'Type the right letter.', 'Read the punctuation.',
            '...?!', '(', '*click*', 'Ha-ha!', 'Boom... boom-boom.', 'Oh… ha-ha!',
            'Use the mark (here).', 'À demain, mon ami.', 'Read number 12.', 'Hello there.']]
        cases += [('[V001]', '[V001]'), ('([V001])', '([V001])'),
                  ('I spoke to [V001].', '我见到[V001]。')]
        for source, value in cases:
            with self.subTest(source=source, value=value):
                self.assertEqual([], worker.chapter_rows(
                    '001|有客人。\n002|'+value, ['Guests!', source], 'zh-CN')[1])
        self.assertEqual([], worker.chapter_rows('001|(', [self.sources[1]], 'fr')[1])
        self.assertEqual([1], worker.chapter_rows(
            '001|有客人。\n002|(', ['Guests!', 'I spoke to [V001].'], 'zh-CN')[1])

    def test_bounded_lead_needs_a_suffix_only_after_a_parenthesis(self):
        # Keep the same length bound and digit exclusions as each previous lead.
        grammar = worker.chapter_grammar(self.sources, True, None, True, dialogue=True)
        pieces = grammar.splitlines()[0].split(r'\n')
        for source, piece in zip(self.sources, pieces):
            tail = ('plain' if worker._plain_chapter_prose(source) else '')+'t'+str(len(source)+9)
            self.assertIn(tail+'? | [()（）] '+tail+' )', piece)
        for name in ['nonparen', 'plainnonparen']:
            rule = next(x for x in grammar.splitlines() if x.startswith(name+' ::= '))
            self.assertIn('()（）', rule)
            self.assertIn(r'\x20', rule)
            self.assertEqual(name == 'plainnonparen', '0-9０-９' in rule)
        for rows, args in [(['Press a keyboard key.', 'Ah!', '...', 'Well... ha-ha.'], dict(refs={3})),
                           (self.sources, dict(dialogue=False)), (self.sources, dict(chinese=False)),
                           (self.sources, dict(bounded=False)), (['Hello [V001] there.'], {})]:
            options = dict(bounded=True, chinese=True, dialogue=True)
            options.update(args)
            self.assertNotIn('nonparen', worker.chapter_grammar(rows, **options))

    def test_retry_once_with_the_entire_chapter_or_reject(self):
        rows = ['Hello!'] + self.sources
        good = ['你好！', '请走近些……', '没关系，不急。', '准备好了，谢谢。', '好吧……哈哈。']
        for recover in [True, False]:
            attempts = []
            def reply(backend, prompt, count, event, report):
                attempts.append((prompt.retry, count, prompt.sources))
                values = good if recover and prompt.retry else [good[0]]+['(']*4
                return '\n'.join('%03d|%s' % (i, v) for i, v in enumerate(values, 1))
            def run():
                return worker.translate_chapter(None, rows, 'zh-CN', '', threading.Event(), None, reply)
            if recover:
                self.assertEqual(good, run())
            else:
                with self.assertRaisesRegex(ValueError, 'CHAPTER_OUTPUT_REJECTED'):
                    run()
            self.assertEqual([(False, 5, rows), (True, 5, rows)], attempts)
