"""Keep marker boundaries while translating short dialogue between decorations."""
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location(
    'dialogue_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class MarkedDialogueTests(unittest.TestCase):
    def test_marked_syllables_still_have_all_slots(self):
        source = 'Mm-ha![V001]Oo-oo![V002]Da-da![V003]'
        grammar = worker.chapter_grammar([source], chinese=True, dialogue=True)
        root=grammar.splitlines()[0]
        self.assertEqual(3,root.count('voice'))
        self.assertEqual(['[V001]', '[V002]', '[V003]'],worker._CHAPTER_TAG.findall(root))
        self.assertIn('voice ::= han',grammar)
        for kw in ({'chinese':False,'dialogue':True},{'chinese':True}):
            self.assertNotIn('voice',worker.chapter_grammar([source],**kw))

    def test_normal_names_are_not_vocalizations(self):
        lines=['Ann[V001]Lily[V002]Paul[V003]', 'ABC-12[V004]HP[V005]A-III[V006]',
               'S-Sorry![V007]P-Please![V008]Listen![V009]']
        grammar = worker.chapter_grammar(lines,chinese=True,dialogue=True)
        self.assertNotIn('voice',grammar)
        self.assertEqual(2,grammar.splitlines()[0].count('han'))
        self.assertIn('han ::= ',grammar)

    def test_prose_after_a_mask_and_full_response_validation(self):
        src='[V001]I know where to go[V002][V003]'
        grammar = worker.chapter_grammar([src],chinese=True,dialogue=True)
        self.assertIn('"[V001]" han span "[V002]" "[V003]"',grammar)
        _,bad=worker.chapter_rows('001|[V001]我知道该往哪走[V003][V002]',[src],'zh-CN')
        self.assertEqual([0],bad)
        _,bad=worker.chapter_rows('001|[V001]我知道该往哪走[V002][V003]',[src],'zh-CN')
        self.assertEqual([],bad)

    def test_do_not_force_names_or_codes_in_a_sound_sequence(self):
        self.assertFalse(list(worker.marked_dialogue_spans(['MM-VI', 'AB-CD', 'HP', ''])))
        mixed=dict(worker.marked_dialogue_spans(['A-Ah!', 'Alex', 'M-Mmm...', '']))
        self.assertNotIn(1, mixed)
        self.assertEqual('voice', mixed[2])
        self.assertFalse(list(worker.marked_dialogue_spans(['Atlas', 'Alpha', 'Omega', ''])))

    def test_embedded_number_with_previous_line_requires_whole_retry(self):
        import threading
        from unittest.mock import Mock
        lines=['Wait here.', '(What?)', '(My book.)']
        stream=Mock(side_effect=['001|等一下。\n002|等一下。\n003|(What?) 003/(我的书。)',
                                 '001|请等一下。\n002|（什么？）\n003|（我的书。）'])
        result=worker.translate_chapter(None,lines,'zh-CN','',threading.Event(),None,stream=stream)
        self.assertEqual(['请等一下。','（什么？）','（我的书。）'],result)
        self.assertEqual(2,stream.call_count)

    def test_numbers_without_adjoining_leaked_dialogue_are_safe(self):
        src=['(What?)', 'Record 009/West', 'Open my book.']
        _,bad=worker.chapter_rows('001|（什么？）\n002|(What?) 009/西\n003|档案 009/西区',src,'zh-CN')
        self.assertEqual([],bad)
