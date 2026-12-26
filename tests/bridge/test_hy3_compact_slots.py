"""Only the model transport uses compact symbols. External IDs stay lossless."""
import importlib.util
from pathlib import Path
import threading
import unittest
from types import SimpleNamespace

spec = importlib.util.spec_from_file_location('slots_worker',
           Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
w = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


class CompactSlotTests(unittest.TestCase):
    def test_last_line_of_long_chapter_does_not_follow_250_hash_rows(self):
        source=['Day %d. '%i+'The train had left the station. '*5 for i in range(250)]+['Where are you?']
        requested=[]
        def send(backend,prompt,count,event,report):
            requested.append(count)
            self.assertEqual(prompt.splitlines()[1:252],source)
            self.assertNotIn('#',prompt)
            return '001|你在哪里？'
        result=w.translate_chapter(None,source,'zh-CN','',threading.Event(),None,send,list(range(250)))
        self.assertEqual([1],requested)
        self.assertEqual(source[:-1],result[:-1])
        self.assertEqual('你在哪里？',result[-1])

    def test_stammer_is_a_sentence_and_not_an_initial(self):
        source = 'C-can I get inside...?'
        self.assertTrue(w.lost_dialogue(source, 'C'))
        self.assertIn('"001|" onset',w.chapter_grammar([source],True,None,True))
        self.assertFalse(w.lost_dialogue(source, '我能进去吗？'))
        self.assertFalse(w.lost_dialogue('C', 'C'))

    def test_invented_numbered_sentences_fail_the_entire_chapter(self):
        with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
            w.chapter_rows('001|你好。 323-我要走了。 432-你还在吗？',['Hello.'],'zh-CN')
        self.assertFalse(w.invented_row_list('323-Go 432-Stay','323-我要走了。 432-你还在吗？'))
        self.assertFalse(w.invented_row_list('A number','我猜是 520-真的。'))

    def test_literals_never_collide_with_context_and_repeated_slots(self):
        sources = ['◆◇●', '[V001]a[V002]', 'b[V003][V004]', 'c[V005]']
        codec = w.ChapterSlots.create(sources)
        self.assertEqual(codec.encode('[V001][V002]'), codec.encode('[V003][V004]'))
        self.assertNotIn(codec.symbols[0],sources[0])
        grammar = codec.grammar(w.chapter_grammar(sources, True, set(), True))
        self.assertNotIn('[V', grammar)
        self.assertIn('"'+codec.symbols[1]+'"',grammar)
        for row in grammar.splitlines():
            if '::= [^' in row:self.assertIn(codec.symbols,row)
        raw='\n'.join('%03d|%s'%(i,s)for i,s in enumerate(sources,1))
        self.assertEqual(codec.restore(codec.encode(raw),sources),raw)

    def test_ambiguous_or_excess_slot_shapes_keep_standard_ids(self):
        for values in (['hello'],['[V001]','[V001]'],[w.ChapterSlots.alphabet,'[V232]'],
                       [''.join('[V%03d]'%i for i in range(30))]):
            self.assertIsNone(w.ChapterSlots.create(values))

    def test_reject_wrong_order_invented_and_moved_slots(self):
        source=['a[V001]b[V002]','c']
        codec=w.ChapterSlots.create(source)
        a,b=codec.symbols
        for body in (a,'',a+a,b+a,a+b+a,'[V001]'+b,a+b+'[V222]',a+b+'◇◆○',a+b+'\ufe0f',a+'\n002|'+b):
            with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
                codec.restore('001|'+body+'\n002|x',source)
        with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
            codec.restore('001|'+a+'\n002|'+b,source)

    def test_complete_retry_recovers_original_ids_and_context(self):
        src=['Hello [V001].','The [V002] train [V003].','Where is it?']
        answers=['测试[V002]样本[V003]。','测试。']
        calls=[]
        def reply(model,prompt,count,event,report):
            self.assertEqual(count,2)
            calls.append(prompt)
            if len(calls)==1:
                self.assertNotIn('[V',prompt)
                self.assertNotIn('[V',prompt.grammar)
                self.assertIn('Hello ',prompt)
                return '001|x\n002|x'
            for s in src:self.assertIn(s,prompt)
            self.assertIn('[V002]',prompt.grammar)
            return '001|'+answers[0]+'\n002|'+answers[1]
        self.assertEqual(w.translate_chapter(SimpleNamespace(compact_slots=True),src,'zh-CN','',
            threading.Event(),None,reply,[0]),[src[0]]+answers)
        self.assertEqual(len(calls),2)

    def test_anchors_and_adjacent_controls_use_one_full_request(self):
        sources=['Read [V%03d] now.'%i for i in range(17)]
        known=[1,4,6]
        calls=[]
        def submit(model,prompt,count,event,report):
            calls.append(prompt)
            self.assertEqual(count,len(sources))
            self.assertEqual(len(prompt.splitlines()),count+1)
            self.assertNotIn('[V',prompt)
            self.assertIn('◆',prompt)
            return '\n'.join('%03d|%s'%(k,'#' if i in known else '文本%d◆。'%i)
                             for i,k in enumerate(prompt.ids))
        result=w.translate_chapter(SimpleNamespace(compact_slots=True),sources,'zh-CN','',
                                    threading.Event(),None,submit,known)
        self.assertEqual(len(calls),1)
        for i,t in enumerate(result):
            self.assertIn('[V%03d]'%i,t)
            if i in known:self.assertEqual(t,sources[i])

    def _chapter_with_next_id(self,repeat,calls):
        sources=['Show [V001] the map, [V002]!', 'The train is leaving!']+[
            'Open door %d.'%i for i in range(11)]
        def send(model,prompt,count,event,report):
            calls.append(prompt.ids[1])
            self.assertEqual(count,len(sources))
            for s in sources:self.assertIn(s,prompt)
            leak=' %03d 火车要开了！'%prompt.ids[1] if repeat or len(calls)==1 else ''
            values=['给[V001]看看地图！'+leak+'[V002]！','火车要开了！']+[
                '打开%d号门。'%i for i in range(10)]+['#']
            return '\n'.join('%03d|%s'%pair for pair in zip(prompt.ids,values))
        return w.translate_chapter(None,sources,'zh-CN','',threading.Event(),None,send,[12])

    def test_leaked_next_row_id_retries_whole_chapter_without_rejecting_numbers(self):
        calls=[]
        result=self._chapter_with_next_id(False,calls)
        self.assertEqual(len(calls),2)
        self.assertNotEqual(*calls)
        self.assertEqual(result[:2],['给[V001]看看地图！[V002]！','火车要开了！'])
        self.assertEqual(result[-1],'Open door 10.')
        self.assertFalse(w.leaked_next_id('Take 630 steps.', '走 630 步就到了。',630))
        self.assertFalse(w.leaked_next_id('Call [V630]!', '请给[V630]打电话！',630))
        self.assertFalse(w.leaked_next_id('Check the sign.', '写着 520 米到站。',630))

    def test_repeated_next_row_id_leak_rejects_chapter(self):
        calls=[]
        with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
            self._chapter_with_next_id(True,calls)
        self.assertEqual(len(calls),2)
        self.assertNotEqual(*calls)

    def test_slot_and_period_are_not_a_sentence(self):
        self.assertTrue(w.empty_slot_sentence('Are you ready to go [V001]?', '？'))
        self.assertFalse(w.empty_slot_sentence('[V001]!', '！'))
        self.assertFalse(w.empty_slot_sentence('Oh [V001]!', '！'))
        self.assertFalse(w.empty_slot_sentence('Are you ready to go [V001]?', '测试？'))
        for target in ['zh-CN','zh-TW']:
            values,bad=w.chapter_rows('001|[V001]？\n002|文本。',
                ['Are you ready to go [V001]?','Test'],target)
            self.assertEqual([0],bad)
