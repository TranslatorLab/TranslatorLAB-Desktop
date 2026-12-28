"""Focused recovery cannot change anchors or publish unverified rows."""
import importlib.util
import threading
import unittest
from pathlib import Path

spec=importlib.util.spec_from_file_location(
    "worker_line_recovery",Path(__file__).resolve().parents[2]/"tools/offline/worker.py")
w=importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


class ChapterLineRecoveryTests(unittest.TestCase):
    def test_question_grammar_only_for_visible_title_slots(self):
        title="Would you unlock [V011]Stage[V012]Mission[V013]?"
        for text in (title, "Do you want to open [V010]Quest[V011]?"):
            g=w.chapter_grammar([text],chinese=True,dialogue=True)
            self.assertEqual(text.count("[V")-1,g.splitlines()[0].count("caption"))
            self.assertIn("caption ::=",g)
        for text in ("Where is [V001]Nico[V002]?", "Do you see [V001]Alex[V002]?",
                     "Are you at [V001]A41[V002]?", "Read [V001]Item[V002]."):
            self.assertNotIn('caption ::=',w.chapter_grammar([text],chinese=True,dialogue=True))
        self.assertNotIn('caption ::=',w.chapter_grammar([title],chinese=True,dialogue=True,source_language='fr'))
        self.assertNotIn('caption ::=',w.chapter_grammar([title],chinese=True))

    def test_fragmented_vowel_keeps_ambiguous_short_pronunciation(self):
        rows=['...Ka...na...shi...i...', '...Na...ni...ka...na...']
        prompt=w._mora_prompt(w.chapter_request(rows,'zh-CN'),rows)
        self.assertIn('001|'+rows[0],prompt)
        self.assertIn('002|……なにかな……',prompt)

    def test_cached_gap_not_bridged_or_used_as_output(self):
        src=['The train will depart from the last platform.']*9
        values=['火车从最后的站台出发。']*9
        values[3]='就……'
        self.assertEqual([3,4],w._short_dialogue_holes(src,values,[3],[0,1,2,6,7,8,9,10,11]))
        self.assertEqual([],w._short_dialogue_holes(src,values,[3,4],range(9)))
        values[3]='[V020]就……'
        self.assertEqual([],w._short_dialogue_holes(src,values,[3],range(9)))

    def test_repair_both_sides_then_revalidate_all_and_preserve_cached_hole(self):
        texts=['Rain.', 'Monday.', 'A wolf.', 'Very late.', 'Keep this.', 'My old house was carefully rebuilt by the architect [V011]',
               'The post office opens before the bridge closes.', 'Sunset.', 'A letter.']
        expected=['雨天。','周一。','一匹狼。','很晚了。','Keep this.','我的旧屋由[V011]重建。',
                  '邮局在大桥封闭前开门。','日落。','一封信。']
        calls=[]
        def send(backend,prompt,count,event,report):
            calls.append(count)
            if count==1:
                self.assertIn(prompt.sources[0],texts[5:7])
                return '001|'+expected[texts.index(prompt.sources[0])]
            outputs=expected[:4]+['由[V011]','重建的邮局在桥封闭前开门。']+expected[7:]
            return '\n'.join('%03d|%s'%(i,v) for i,v in enumerate(outputs,1))
        got=w.translate_chapter(None,texts,'zh-CN','',threading.Event(),None,send,[4])
        self.assertEqual([8,8,1,1],calls)
        self.assertEqual(expected,got)

    def test_recovery_preserves_markers_and_cancellation(self):
        src=['Some items were found near the house of [V010]']
        stop=threading.Event()
        def lose(*args):return '001|物品在屋边。'
        with self.assertRaises(ValueError):
            w._recover_dialogue(None,lose,stop,'zh-CN','auto',src,['由[V010]'],[0],{})
        stop.set()
        with self.assertRaises(w.TranslationCancelled):
            w._recover_dialogue(None,lose,stop,'zh-CN','auto',src,['由[V010]'],[0],{})

    def test_known_majority_keeps_anchors_and_phonetic_context(self):
        rows=['Another letter '+str(i) for i in range(30)]
        known=[i for i in range(len(rows)) if i%5 not in (0,2)]
        rows[:2]=["...Zg'naal mra'kth...[V012]", "Tha'lagh ra'zznak...[V013]"]
        def send(backend,prompt,count,event,report):
            self.assertEqual(len(rows),count)
            self.assertIn('chant ::=',prompt.grammar)
            wire=prompt.splitlines()[1:]
            self.assertEqual(count,len(wire))
            values=[]
            for i,row in enumerate(wire):
                key,src=row.split('|',1)
                self.assertEqual(('# ' if i in known else '')+rows[i],src)
                result='#' if i in known else ('扎纳尔[V012]' if not i else '另一封信'+str(i))
                values.append(key+'|'+result)
            return '\n'.join(values)
        got=w.translate_chapter(None,rows,'zh-CN','',threading.Event(),None,send,known)
        self.assertEqual('扎纳尔[V012]',got[0])
        for i in known:self.assertEqual(rows[i],got[i])

    def test_absorbed_utterances_rejected_even_with_matching_slot(self):
        text='I will always remember you... [V004]'
        merged='等一等！明天早上就出发。我们在哪里集合？你要去哪里？这可不行。先过来吧！然后等信号。快点上车！所有人都准备好了！我们没有时间再继续这样等下去了！[V004]'
        self.assertTrue(w._absorbed_dialogue(text,merged))
        self.assertFalse(w._absorbed_dialogue(text,'我会永远记住你的……[V004]'))
        self.assertFalse(w._absorbed_dialogue(text, '很长的说明'*15+'[V004]'))
        self.assertFalse(w._absorbed_dialogue(text.replace('[V004]',''), merged))
        rows=['A book '+str(i) for i in range(12)]
        rows[3]=text
        attempts=[]
        def send(backend,prompt,count,event,report):
            attempts.append(prompt.retry)
            return '\n'.join('%03d|%s'%(i+1,merged if i==3 else '书本'+str(i)) for i in range(count))
        with self.assertRaises(w.ChapterRejection) as ctx:
            w.translate_chapter(None,rows,'zh-CN','',threading.Event(),None,send)
        self.assertEqual('CHAPTER_SHIFT',ctx.exception.reason)
        self.assertEqual([False,True],attempts)

    def test_question_continuation_cannot_cross_cached_lines(self):
        texts=['You said you wanted to visit the station','for just one short while, right?']
        values=['你说你想在车站待一会儿，对吧？','for 一会儿，对吧？']
        self.assertEqual({0,1},w._carried_question(texts,values,[7,8]))
        self.assertEqual(set(),w._carried_question(texts,values,[7,9]))
        self.assertEqual(set(),w._carried_question(texts,['你说想去车站','待一会儿，对吧？'],[7,8]))

    def test_carried_question_retranslated_in_separate_rows(self):
        texts=['The hill.','Snow.','You said you wanted to visit the station',
               'for just one short while, right?', 'A train.','The park.','A tree.','A river.']
        expected=['山坡。','白雪。','你说想去车站','待一会儿，对吧？','一列火车。','公园。','一棵树。','一条河。']
        calls=[]
        def send(backend,prompt,count,event,report):
            calls.append(count)
            if count==1:
                if prompt.sources[0]==texts[3]:
                    self.assertIn(r'"001|" [\u3400-\u9fff] ',prompt.grammar)
                return '001|'+expected[texts.index(prompt.sources[0])]
            out=expected.copy()
            out[2]='你说想去车站待一会儿，对吧？'
            return '\n'.join('%03d|%s'%(i,v) for i,v in enumerate(out,1))
        self.assertEqual(expected,w.translate_chapter(None,texts,'zh-CN','',threading.Event(),None,send))
        self.assertEqual([8,8,1,1],calls)
