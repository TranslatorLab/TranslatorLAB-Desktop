"""Exercise the name-only HY3 contract with a scripted inference stream."""
import threading
import unittest
from test_hy3_game_batch import worker


class SpeakerLabelTests(unittest.TestCase):
    def batch(self, rows, replies, source='auto', target='zh-CN', kind='name'):
        prompts = []
        def stream(backend, prompt, count, event, report):
            self.assertEqual(len(rows), count)
            prompts.append(prompt)
            return '\n'.join('%03d|%s' % (i, t) for i, t in enumerate(replies[len(prompts)-1], 1))
        return worker.translate_game_batch(None, rows, [{'kind':kind}]*len(rows),
            source, target, threading.Event(), stream, isolate_ui=True), prompts

    def test_whole_batch_echo_then_clean_reply(self):
        rows = ['Mira', 'Lilly', 'Coach']
        good = ['米拉', '莉莉', '教练']
        values, prompts = self.batch(rows, [rows, good])
        self.assertEqual(good, values)
        self.assertEqual(2, len(prompts))
        self.assertNotEqual(prompts[0], prompts[1])
        for prompt in prompts:
            self.assertIn('汉字', prompt)
            self.assertIn('speaker ::=', prompt.grammar)
            self.assertNotIn('Mira', prompt.grammar)
            self.assertNotIn('→', prompt)

    def test_keeps_siblings_and_removes_exact_arrow_source_only(self):
        rows = ['Mira','Nora','Ari']
        first = ['Mira','Nora → 诺拉','阿里']
        second = ['Mira','替换','替换']
        values, _ = self.batch(rows, [first,second])
        self.assertEqual([None,'诺拉','阿里'],values)
        with self.assertRaises(ValueError):
            self.batch(['Nora'],[['Someone → 诺拉']]*2)

    def test_anonymous_roles_numbers_initials_and_masks(self):
        rows = ['Dad','Mom','Men #2','V','MC','A.J.','[V001]','[V002] Anna']
        raw = ['Dad','Mom','男人','维','麦克','艾杰','[V001]','[V002] 安娜']
        values, prompts = self.batch(rows,[raw],target='zh-TW')
        self.assertEqual(['爸爸','媽媽','男人們 #2','V','MC','A.J.','[V001]','[V002] 安娜'],values)
        self.assertIn('"[V002]"',prompts[0].grammar)
        self.assertNotIn('008|" speaker',prompts[0].grammar)

    def test_names_do_not_change_other_roles_or_targets(self):
        for target,kind in [('fr','name'), ('zh-CN','ui')]:
            values,prompts = self.batch(['Mira'],[['Mira']],target=target,kind=kind)
            self.assertEqual(['Mira'],values)
            self.assertNotIn('speaker ::=',prompts[0].grammar)
