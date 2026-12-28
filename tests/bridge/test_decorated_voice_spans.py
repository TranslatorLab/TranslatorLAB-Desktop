"""Retain short vocalizations between decorations without treating masks as names."""
import importlib.util
from pathlib import Path
import threading
import unittest

spec = importlib.util.spec_from_file_location(
    'decorated_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class DecoratedVoiceTests(unittest.TestCase):
    source = '~~~!!![V001]Whooo!![V002]Cha!![V003]Pata!![V004]Pata!![V005]'
    value = '~~~!!![V001]呜！！[V002]嚓！！[V003]啪嗒！！[V004]啪嗒！！[V005]'

    def damaged(self, source, value, target='zh-CN'):
        return worker.chapter_rows('001|'+value+'\n002|到了。', [source, 'At last.'], target)[1]

    def test_each_interior_sound_must_remain_visible(self):
        for lang in ('zh-CN', 'zh-TW'):
            self.assertEqual([], self.damaged(self.source, self.value, lang))
            for i in range(1, 5):
                left, right = f'[V{i:03d}]', f'[V{i+1:03d}]'
                for blank in ('', ' ', '\u3000'):
                    value = self.value.split(left)[0]+left+blank+right+self.value.split(right)[1]
                    with self.subTest(lang=lang, index=i, blank=blank):
                        self.assertEqual([0], self.damaged(self.source, value, lang))
        self.assertEqual([], self.damaged(self.source, self.value.replace('嚓！！', '  Cha  ')))
        self.assertEqual([], worker.chapter_rows(
            '001|'+self.source.replace('Cha!!', ''), [self.source], 'fr')[1])

    def test_keep_bound_masks_alphabets_and_optional_original_spaces(self):
        for bounded in (True, False):
            root = worker.chapter_grammar([self.source], bounded, None, True, dialogue=True).splitlines()[0]
            self.assertEqual(worker._CHAPTER_TAG.findall(self.source), worker._CHAPTER_TAG.findall(root))
            self.assertIn('"[V002]" '+('t15' if bounded else 'body')+' "[V003]"', root)
            # A source gap consisting of a space or no text is not a voice.
            for gap in ['', ' ']:
                source = self.source.replace('Cha!!', gap)
                value = self.value.replace('嚓！！', gap)
                self.assertEqual([], self.damaged(source, value))
                part = worker.chapter_grammar([source], bounded, None, True, dialogue=True).splitlines()[0]
                marker = part.split('"[V002]"')[1].split('"[V003]"')[0].strip()
                self.assertEqual(('t12?' if bounded else 'span') if gap else '', marker)
        for chinese, dialogue in [(False, True), (True, False)]:
            root = worker.chapter_grammar([self.source], chinese=chinese, dialogue=dialogue).splitlines()[0]
            self.assertIn('"[V002]" span "[V003]"', root)

    def test_repetition_chant_and_mixed_speech(self):
        for source, value in [
                ('Floo[V001]Zapizapi[V002]Glee[V003]Pata[V004]Pata[V005]',
                 '呼[V001][V002]嘻[V003]啪嗒[V004]啪嗒[V005]'),
                ('Aaa[V001]Chobi[V002]Fluti[V003]Haha[V004]Floo[V005]Kya~[V006]',
                 '啊[V001][V002]哔[V003]哈哈[V004]呼[V005]呀～[V006]'),
                ('Mm-oo~![V001]Mm-dadada~![V002]I can do this!',
                 '呜～！[V001][V002]我能做到！')]:
            with self.subTest(source=source):
                self.assertEqual([0], self.damaged(source, value))
                self.assertEqual([], self.damaged(source, value.replace('[V001]', '[V001]嗒')))

    def test_no_constraint_on_normal_variables_labels_or_names(self):
        for source in [
                'One[V001]Alice[V002]Two[V003]', 'Lulu[V001]Nana[V002]Coco[V003]',
                'The box [V001] is near [V002] here.[V003]',
                'Mm-bo![V001]Anna[V002]Mm-ga![V003]',
                'Mmm![V001]HP[V002]Whoa![V003]',
                '[V001]Empty[V002][V003]']:
            with self.subTest(source=source):
                root = worker.chapter_grammar([source], chinese=True, dialogue=True).splitlines()[0]
                self.assertIn('"[V001]" span "[V002]"', root)
                self.assertEqual([], self.damaged(source, '好了[V001][V002]完毕[V003]'))

    def test_retry_uses_every_row_and_keeps_the_previous_output_checks(self):
        rows = [self.source, 'Hello.']
        for repair in (True, False):
            attempts = []
            def stream(backend, prompt, count, event, report):
                attempts.append((prompt.retry, count))
                value = self.value if repair and prompt.retry else self.value.replace('嚓！！', '')
                return '001|'+value+'\n002|你好。'
            def run():
                return worker.translate_chapter(None, rows, 'zh-CN', '', threading.Event(), None, stream)
            if repair:
                self.assertEqual([self.value, '你好。'], run())
            else:
                with self.assertRaisesRegex(ValueError, 'CHAPTER_OUTPUT_REJECTED'):
                    run()
            self.assertEqual([(False, 2), (True, 2)], attempts)
        self.assertEqual([0], self.damaged(self.source, self.value.replace('[V001]', '[V002]')))
