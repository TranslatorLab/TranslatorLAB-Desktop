"""A long English sentence resumes after an interpolation and an ellipsis."""
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location(
    'paused_name_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class PausedNameTests(unittest.TestCase):
    before="The last train stopped near the station, right next to "
    after="... and the guard... there's nobody waiting on the platform..."
    source=before+'[V001]'+after

    def test_both_clauses_remain_visible(self):
        grammar=worker.chapter_grammar([self.source],True,None,True,dialogue=True)
        first=grammar.splitlines()[0]
        self.assertIn('han pausepart',first)
        self.assertIn('"[V001]" resumepause han plaint',first)
        self.assertIn('\nresumepause ::=',grammar)
        self.assertIn('\nhan ::=',grammar)
        self.assertEqual(['[V001]'],worker._CHAPTER_TAG.findall(first))

    def test_expansion_before_variable_gets_no_credit_for_preserving_the_tag(self):
        expanded="列车进站时发现了站台……车上有很多人，大家都站了起来……我没想到今天会遇见他们"
        for language in ("zh-CN", "zh-TW"):
            for prefix in [expanded, expanded.replace('……','。'),expanded.replace('……','!')]:
                value=prefix+'[V001]……站台上空无一人……'
                with self.subTest(language=language,prefix=prefix):
                    self.assertEqual([0],worker.chapter_rows('001|'+value,[self.source],language)[1])

    def test_extra_punctuation_alone_or_one_pause_is_not_expansion(self):
        same="最后一班火车停在了车站旁边，正好就在原来的站台旁边"
        for prefix in (same,same+'……',same+'?!…', '火车……停了……'):
            value=prefix+'[V001]……站台上空无一人……'
            self.assertEqual([],worker.chapter_rows('001|'+value,[self.source],'zh-CN')[1])
        composed=self.source.replace('station,','station...').replace('train','train...')
        self.assertEqual([],worker.chapter_rows('001|'+same+'。还有一班车。就在[V001]……空无一人……',[composed],'zh-CN')[1])

    def test_bounded_pause_has_no_free_ellipsis_or_replies_before_the_variable(self):
        grammar=worker.chapter_grammar([self.source],True,None,True,dialogue=True)
        predicate=next((s for s in grammar.splitlines()if s.startswith('pausepart ::= ')),'')
        self.assertIn('…',predicate)
        self.assertIn('。',predicate)
        self.assertNotIn('pausepart',worker.chapter_grammar(["The gate is closed."],True,None,True,dialogue=True))

    def test_not_a_label_or_a_code_or_another_sentence(self):
        for text in ['Exit [V001]'+self.after,self.before+'[V001]... please.',
                     self.source.replace('train','train 125'),self.source.replace('stopped','STOP'),
                     self.source.replace('station,','station.'),self.source.replace('... and',' and'),
                     self.source.replace('... and','... Peter and'),self.source+'[V002]']:
            with self.subTest(text=text):
                self.assertNotIn('resumepause',worker.chapter_grammar([text],True,None,True,dialogue=True))
        for bounded,zh,dialogue in ((False,True,True),(True,False,True),(True,True,False)):
            self.assertNotIn('resumepause',worker.chapter_grammar([self.source],bounded,None,zh,dialogue=dialogue))

    def test_known_rows_get_only_the_usual_marker(self):
        for refs in ([0],{0}):
            grammar=worker.chapter_grammar([self.source,"Please come in."],True,refs,True,dialogue=True)
            self.assertNotIn('resumepause',grammar)
            self.assertIn('"001|#"',grammar)
