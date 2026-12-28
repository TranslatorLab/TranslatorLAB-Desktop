"""Guard the positions of continued narration among marked pauses."""
import importlib.util
import threading
import unittest
from pathlib import Path

spec=importlib.util.spec_from_file_location(
    "worker_aside", Path(__file__).resolve().parents[2] / "tools/offline/worker.py")
w=importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


class ContinuedAsideTests(unittest.TestCase):
    opening="(We cannot take the broken road through the valley"
    middle="and we will have to find a better path"
    end="tomorrow!)"
    pause1="La...[V001] Ah...[V002]"
    pause2="Oh...[V003] La...[V004]"

    def sample(self):
        return [self.pause1,self.opening,self.middle,self.end,self.pause2]

    def test_only_complete_short_runs_among_marked_pauses(self):
        s=self.sample()
        self.assertEqual({1:(True,False),2:(False,False),3:(False,True)},w._continued_asides(s))
        self.assertFalse(w._continued_asides(s,[0,1,3,4,5]))
        self.assertFalse(w._continued_asides(s[:-1]))
        for other in ("#","you can press the button now","we will offer 20 coins",
                      "we can visit the Golden Gate","and we [V036] need some rest","so we can stop)",
                      "les mots très longs", "where we can (all) meet"):
            with self.subTest(other=other):
                self.assertFalse(w._continued_asides(s[:2]+[other]+s[3:]))
        s=[self.pause1,self.pause2,self.opening,"and we should find the lake.)"]
        self.assertEqual({2:(True,False),3:(False,True)},w._continued_asides(s))

    def test_full_retry_rejects_an_early_close_and_lost_tail(self):
        texts=self.sample()
        a="啦……[V001]啊……[V002]"
        b="哦……[V003]啦……[V004]"
        good=[a,"(山谷的路坏了","我们得另找一条路","明天吧！)",b]
        bad=[a,"(山谷的路坏了","我们明天得另找一条路！)",")",b]
        for recovered in (True,False):
            calls=[]
            def generate(backend,prompt,count,event,progress):
                self.assertEqual(texts,prompt.sources)
                self.assertIn("asidecont",prompt.grammar)
                self.assertIn("asidezh",prompt.grammar)
                self.assertEqual(len(texts),count)
                calls.append(count)
                out=good if recovered and len(calls)==2 else bad
                return "\n".join("%03d|%s"%(i,t) for i,t in zip(prompt.ids,out))
            def run():
                return w.translate_chapter(object(),texts,"zh-CN","",threading.Event(),None,generate)
            if recovered:self.assertEqual(good,run())
            else:
                with self.assertRaises(w.ChapterRejection) as exc:run()
                self.assertEqual("CHAPTER_SHIFT",exc.exception.reason)
            self.assertEqual([len(texts)]*2,calls)

    def test_cannot_lose_names_codes_or_unrelated_hash_signs(self):
        for opening,end in [("(We should go over to hangar B","and then look for route X.)"),
                            ("(We cannot use the road through Berlin","and it is getting late.)"),
                            (self.opening,"and we should take the train to Rome.)")]:
            self.assertFalse(w._continued_asides([self.pause1,opening,end,self.pause2]))
        def generate(backend,prompt,count,event,progress):
            self.assertIn("asidecont",prompt.grammar)
            self.assertTrue(prompt.grammar.splitlines()[0].endswith('|\" body "\\n"?'))
            raise RuntimeError("checked")
        with self.assertRaisesRegex(RuntimeError,"checked"):
            w.translate_chapter(object(),self.sample()+["Check #A1 for updates."],"zh-CN","",
                                threading.Event(),None,generate)

    def test_explicit_other_languages_skip_english_only_list_and_sound_rules(self):
        texts=["- Bitte bring das paket an die rezeption in [V008]",
               "Mmm!! [V001]No!! [V002]Me!! [V003]"]
        def generate(backend,prompt,count,event,progress):
            self.assertNotIn('"- " han han han',prompt.grammar)
            self.assertNotIn('voice',prompt.grammar)
            raise RuntimeError("checked")
        with self.assertRaisesRegex(RuntimeError,"checked"):
            w.translate_chapter(object(),texts,"zh-CN","",threading.Event(),None,generate,source_language="de")

    def test_unrelated_languages_and_rows_remain_free(self):
        for lang,target in (("de","zh-TW"),("en","fr")):
            def generate(backend,prompt,count,event,progress):
                self.assertNotIn("asidecont",prompt.grammar)
                self.assertNotIn("asidezh",prompt.grammar)
                raise RuntimeError("checked")
            with self.assertRaisesRegex(RuntimeError,"checked"):
                w.translate_chapter(object(),self.sample(),target,"",threading.Event(),None,
                                    generate,source_language=lang)

    def test_long_list_item_cannot_drop_body_before_final_slot(self):
        prose="- Please bring the spare lantern from the empty shed to [V001]"
        for bounded in (False,True):
            def requires(text,zh=True,story=True):
                g=w.chapter_grammar([text],bounded=bounded,chinese=zh,dialogue=story)
                return '"- " han han han' in g.splitlines()[0]
            self.assertTrue(requires(prose))
            self.assertFalse(requires(prose,zh=False))
            self.assertFalse(requires(prose,story=False))
            for s in ('- Pick [V001]',prose.replace('shed','Hill'),prose.replace('the spare','3 spare'),
                      prose.replace('shed','keyboard'),prose[2:],prose+'.',prose+'[V002]'):
                self.assertFalse(requires(s))
