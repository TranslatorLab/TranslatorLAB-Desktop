"""RPG Maker repeated decorated vocalizations, not ordinary names or codes."""
import importlib.util
import unittest
from pathlib import Path

spec = importlib.util.spec_from_file_location(
    "worker_stressed", Path(__file__).resolve().parents[2] / "tools/offline/worker.py")
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class StressedVoiceTests(unittest.TestCase):
    @staticmethod
    def grammar(parts, zh=True, dialogue=True):
        text=''.join(value+'[V%03d]'%(i+1) for i,value in enumerate(parts))
        return worker.chapter_grammar([text],chinese=zh,dialogue=dialogue).splitlines()[0]

    def test_only_the_strong_syllables_are_anchored(self):
        for parts, expected in [
                (["Mmm!! ", "No!! ", "Me!! "], (0,)),
                (["Maaa!!", "Nuuu!!", "He!!"], (0,1)),
                (["Haha Haha!! ", "Mmaa!! ", "La!! "], (1,)),
                (["Hehe!! ", "Nana!! ", "Mmalala!! ", "No!! "], (2,)),
                (["~~~", "Nnn!!", "Mama!!", "So!!"], (1,))]:
            with self.subTest(parts=parts):
                self.assertEqual(expected,worker._stressed_sounds(parts+[""]))
                rule=self.grammar(parts)
                self.assertEqual(len(expected),rule.count("voice"))
                for i in expected:
                    space=' " "' if parts[i].endswith(' ') else ''
                    self.assertIn('voice'+space+' "[V%03d]"'%(i+1),rule)

    def test_names_ordinary_clauses_and_other_targets_stay_free(self):
        p=["Mmm!! ", "No!! ", "Me!! "]
        self.assertNotIn("voice",self.grammar(p,zh=False))
        self.assertNotIn("voice",self.grammar(p,dialogue=False))
        for parts in (["Ana!! ","Morgan!! ","Mia!! "], ["Mmm!! ","Play this audio!! ","Nemo!! "],
                      ["Mmm!! ","No!! ","Wait!! "], ["Mmm!! ","NNO!! ","Main!! "],
                      ["Mmm!!  ","Mia!! ","No!! "], ["Mmm!! ","","Mia!! ","No!! "], p*3):
            self.assertEqual((),worker._stressed_sounds(parts+[""]))
        self.assertEqual((),worker._stressed_sounds(p+["Text"]))
        self.assertEqual((),worker._stressed_sounds(p))
