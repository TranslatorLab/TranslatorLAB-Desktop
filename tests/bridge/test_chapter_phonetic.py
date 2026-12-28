"""Chinese chapter prompts for phonetic rows preserve markers and validation."""
import importlib.util
import threading
import unittest
from pathlib import Path

spec=importlib.util.spec_from_file_location(
    "worker_phonetic",Path(__file__).resolve().parents[2]/"tools/offline/worker.py")
w=importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


class ChapterPhoneticTests(unittest.TestCase):
    chant=["...Zg'naal mra'kth...[V012]", "Tha'lagh ra'zznak...[V013][V014]"]
    roman=["...Su...ko...shi...ma...te...", "…Ka…na…shi…i…"]

    def test_terminal_slotted_rows_and_mora_pauses(self):
        rows=self.chant+["Ordinary prose."]+self.roman
        self.assertEqual({0:'chant',1:'chant',3:'mora',4:'mora'}, w._phonetic_dialogue_rows(rows))
        for bounded in (False,True):
            grammar=w.chapter_grammar(rows,bounded,chinese=True,dialogue=True)
            first=grammar.splitlines()[0]
            self.assertIn('"001|" chant "[V012]"',first)
            self.assertIn('"\\n002|" chant "[V013]" "[V014]"',first)
            self.assertIn('"\\n004|" mora',first)
            self.assertNotIn("Zg'naal",grammar)
            slots=w.ChapterSlots.create(rows)
            self.assertNotIn("[V",slots.grammar(grammar))

    def test_names_contractions_languages_and_internal_slots_stay_free(self):
        for sample in (["I'm afraid we're leaving.", "Don't bother, we'll be right back."],
                       ["Oliver O’Brien", "I can't read O'Connor's book."],
                       ["D'Albert went to O'Strand."]*2,
                       self.chant[:1]+["#"]+self.chant[1:],
                       [s+" by the way..." for s in self.chant],
                       self.roman[:1], ["...Ha...ha...ha...ha..."]*2,
                       ["...We...are...out...now..."]*2):
            self.assertFalse(w._phonetic_dialogue_rows(sample),sample)
        for zh,dialogue,lang in [(False,True,'en'),(True,False,'auto'),(True,True,'fr')]:
            gram=w.chapter_grammar(self.chant+self.roman,chinese=zh,dialogue=dialogue,source_language=lang)
            self.assertNotIn('chant ::=',gram)
            self.assertNotIn('mora ::=',gram)

    def test_mora_prompt_never_accepts_an_unchanged_chapter(self):
        calls=[]
        def stream(backend,prompt,count,event,report):
            calls.append(prompt.retry)
            self.assertIn("假名",prompt)
            return "\n".join("%03d|%s"%(i,s) for i,s in enumerate(self.roman,1))
        with self.assertRaises(ValueError):
            w.translate_chapter(None,self.roman,'zh-CN','',threading.Event(),None,stream)
        self.assertEqual([False,True],calls)

    def test_ordinary_english_echoes_and_lost_markers_still_rejected(self):
        regular=["I went out to the store."]*3
        self.assertEqual([0,1,2],w.copied_dialogue(regular,regular))
        def stream(backend,prompt,count,event,report):
            self.assertIn('咒语',prompt)
            return "001|扎纳尔\n002|塔拉赫[V013][V014]"
        with self.assertRaises(ValueError):
            w.translate_chapter(None,self.chant,'zh-TW','',threading.Event(),None,stream)

    def test_hepburn_reading_is_phonetic_only(self):
        self.assertEqual("すこしまて",w._kana_reading(self.roman[0]))
        self.assertEqual("かなしい",w._kana_reading(self.roman[1]))
        self.assertEqual("しゅじんちょう",w._kana_reading("...Shu...jin...cho...u..."))
        self.assertEqual("ふじつる",w._kana_reading("…Fu…ji…tsu…ru…"))
        for text in ["...how...are...you...now...", "...su...ko...shi...!", "...shi...shi...shi...shi...",
                     "...Shi...wi...qan...da...", "text...su...ko...shi...ma...te..."]:
            self.assertEqual("",w._kana_reading(text),text)

    def test_kana_request_preserves_source_controls_and_cached_context(self):
        original=["Leave tomorrow.",self.roman[0]+" [V008]","…Ka…na…shi…mi…[V009][V010]"]
        rows=list(original)
        def stream(backend,prompt,count,event,report):
            self.assertEqual(original[1:],prompt.sources)
            self.assertIn("上下文：\n"+"\n".join(original),prompt)
            self.assertTrue(prompt.endswith("001|……すこしまて…… [V008]\n002|……かなしみ……[V009][V010]"))
            return "001|……稍等片刻…… [V008]\n002|……好难过……[V009][V010]"
        output=w.translate_chapter(None,rows,'zh-CN','',threading.Event(),None,stream,known=[0])
        self.assertEqual(original,rows)
        self.assertEqual(original[0],output[0])
        self.assertEqual(3,len(output))

    def test_unrelated_prose_does_not_transform(self):
        rows=["...We...are...out...now...","...Who...is...this...man..."]
        prompt=w.chapter_request(rows,'zh-CN')
        self.assertEqual(prompt,w._mora_prompt(prompt,rows))
        for lang in ("fr","es"):
            def stream(backend,prompt,count,event,report):
                self.assertNotIn("假名",prompt)
                self.assertIn(self.roman[0],prompt)
                return "001|……稍等片刻……\n002|……好难过……"
            w.translate_chapter(None,self.roman,'zh-CN','',threading.Event(),None,stream,source_language=lang)
