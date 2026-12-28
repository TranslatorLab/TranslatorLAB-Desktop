"""A second sentence after a marked cry must keep its own span."""
import importlib.util
import re
import threading
from pathlib import Path
import unittest
from unittest.mock import Mock

spec = importlib.util.spec_from_file_location(
    'chapter_tail_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class ChapterMarkedTailTests(unittest.TestCase):
    source = '[V120]Really..?![V121] When does the last train leave the station?'

    def test_bounded_chinese_requires_tail_after_two_slots(self):
        root=worker.chapter_grammar([self.source],True,None,True,dialogue=True).splitlines()[0]
        tail=len(self.source.split('[V121]')[1])
        self.assertIn('"[V121]" plainlead plainc plainc plaint%d?'%(tail+7),root)
        self.assertEqual(['[V120]','[V121]'],worker._CHAPTER_TAG.findall(root))

    def test_short_flexible_or_technical_tails_are_unaffected(self):
        for text in ('[V001]Wait![V002] Why?', '[V001]Ready[V002] Come to the lake in the morning.',
                     '[V001]Please![V002] The last train to town leaves at 7.',
                     'Hi [V001]Wait![V002] You need to get on the train.',
                     '[V001]Look![V002] The new timetable is on www.example.org.',
                     '[V001]Wait![V002] You should take the next train to [V003].'):
            with self.subTest(text=text):
                root=worker.chapter_grammar([text],True,None,True,dialogue=True).splitlines()[0]
                self.assertNotIn('"[V002]" plainlead plainc plainc',root)
        for bounded,chinese,story in ((False,True,True),(True,False,True),(True,True,False)):
            root=worker.chapter_grammar([self.source],bounded,None,chinese,dialogue=story).splitlines()[0]
            self.assertNotIn('"[V121]" plainlead plainc plainc',root)

    def test_partitive_does_not_enable_digits_inside_plain_dialogue(self):
        for text in ('One of your friends was here.', 'One of the guests called.', 'We met one of those guests.',
                     '[V102]one[V103] of your coaches?', 'One of our guards left.', 'one of these visitors.'):
            with self.subTest(text=text):
                self.assertTrue(worker._plain_chapter_prose(text))
                root = worker.chapter_grammar([text], True, None, True, dialogue=True).splitlines()[0]
                self.assertIn('plain', root)
                for bounded, chinese, story in ((False,True,True), (True,False,True), (True,True,False)):
                    root = worker.chapter_grammar([text], bounded, None, chinese, dialogue=story).splitlines()[0]
                    self.assertNotIn('plain', root)

    def test_partitives_with_numbers_codes_and_amounts_stay_flexible(self):
        for text in ('One of your friends is in room three.', 'One of your room numbers.', 'Only one more.',
                     'One of these costs $5.', 'One of your 12 cats.', 'One of the three servers.',
                     'One of my phones has the code.', 'One of the horses was second.', 'One of our IDs is 568.',
                     'One of our three officers.', 'One of the guards at midnight.', 'Only one of us came.'):
            with self.subTest(text=text):
                self.assertFalse(worker._plain_chapter_prose(text))

    def test_english_copy_with_only_the_first_word_corrupted(self):
        tail = ' carry those heavy travel bottles back inside a bag, -haha!-'
        self.assertTrue(worker.lost_dialogue("C'mon, please. If we leave now, we can still reach the station before dark.", "C'mon, please. If we hurry, we can still reach the station before dark."))
        self.assertTrue(worker.lost_dialogue('Better'+tail, "B'mon,"+tail))
        for variant in (tail.replace('travel', 'Travel'), tail.replace('travel', 'buttons'),
                        tail.replace('inside', '[V102]'), ' carry those heavy bottles back inside a bag, -haha!-'):
            self.assertFalse(worker.lost_dialogue('Better'+variant, "B'mon,"+variant))
        self.assertFalse(worker.lost_dialogue('Better'+tail, '中文'+tail))
        self.assertFalse(worker.lost_dialogue('Better'+tail, "B'mon,"+tail.replace('bag', 'box')))
        for text in ('Better'+tail, "C'mon, please. If we leave now, we can still reach the station before dark."):
            root = worker.chapter_grammar([text], True, None, True, dialogue=True).splitlines()[0]
            self.assertIn('onset', root)
            self.assertNotIn('onset', worker.chapter_grammar([text], True, None, False, dialogue=True).splitlines()[0])

    def test_context_and_row_identifiers_survive_the_same_retry(self):
        known=[0,1]
        texts=['At the station.', 'Wait.'] + ['Go to the station entrance %s.'%n for n in range(12)]+[self.source]
        attempts=[]
        def reply(b,prompt,count,event,report):
            attempts.append(prompt.retry)
            self.assertEqual(len(texts),count)
            self.assertIn('At the station.',prompt)
            self.assertIn('When does the last train leave the station?',prompt)
            self.assertIn('plainlead plainc plainc',prompt.grammar.splitlines()[0].split('|')[-1])
            self.assertEqual(list(prompt.ids),[int(v)for v in re.findall(r'([0-9]{3})\|',prompt.grammar)])
            if not prompt.retry:
                self.assertTrue(prompt.short_slots)
                raise worker.ChapterRejection('CHAPTER_REPEAT')
            results=['#','#']+['去车站的%s号入口。'%n for n in range(12)]+['[V120]真的？！[V121]末班车几点发车？']
            return '\n'.join('%03d|%s'%(key,v) for key,v in zip(prompt.ids,results))
        results=worker.translate_chapter(Mock(compact_slots=True),texts,'zh-CN','',threading.Event(),None,reply,known)
        self.assertEqual([False,True],attempts)
        self.assertEqual(texts[:2],results[:2])
        self.assertEqual('[V120]真的？！[V121]末班车几点发车？',results[-1])


if __name__ == '__main__':
    unittest.main()
