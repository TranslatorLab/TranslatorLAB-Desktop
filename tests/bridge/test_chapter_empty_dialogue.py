"""Reject a lost English sentence even when the rest of a chapter is Chinese."""
import importlib.util
from pathlib import Path
import threading
import unittest


spec = importlib.util.spec_from_file_location('empty_dialogue_worker',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
w = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


class EmptyDialogueTests(unittest.TestCase):
    samples = ('Wait. She left hours ago.', "Maybe... it doesn't look right.",
               'Plenty of boats arrived today.', 'Still not sure about that, I guess?')

    def bad(self, src, value, target='zh-CN'):
        return w.chapter_rows('001|你好。\n002|'+value,['Hello!',src],target)[1]

    def test_respect_explicit_source_language(self):
        text = ['Hello!', self.samples[0]]
        wire = '001|你好。\n002|---'
        for language in ('fr', 'es', 'ja'):
            self.assertEqual([], w.chapter_rows(wire, text, 'zh-CN', language)[1])
        for language in ('auto', 'en'):
            self.assertEqual([1], w.chapter_rows(wire, text, 'zh-CN', language)[1])

    def test_only_dashes_replace_a_natural_sentence(self):
        for target in ('zh-CN','zh-TW'):
            for text in self.samples + ('Wait, I’m at the station!',):
                for value in ('---',' ––– ','———','－－－－','—-–－'):
                    with self.subTest(target=target,text=text,value=value):
                        self.assertEqual([1],self.bad(text,value,target))

    def test_keep_pauses_sound_names_masks_symbol_help_and_other_languages(self):
        for text in ('---','...','Ah!','Boom, bang, clang, crash!',
                     'Here we go -- again.', 'This is the Great Hall.',
                     'Open the door for ALICE.', 'Make a dash right now.',
                     'Enter the code in order.', 'We need a separator here.',
                     'What does this symbol mean?', 'Listen to the song again.',
                     "Here is the word 'apple'.", 'Nous jouons à un petit jeu.',
                     'Not yet ready.', 'Wait, I’m at the door!', 'No no no no no no no no!'):
            with self.subTest(text=text):
                self.assertEqual([],self.bad(text,'---'))
        self.assertEqual([],self.bad('[V001]','[V001]---'))
        self.assertEqual([],self.bad('Hello, [V002]!','---[V002]'))
        for value in ('-','——','…','- - -','---?','---别走。','真的——'):
            self.assertEqual([],self.bad(self.samples[0],value))
        self.assertEqual([],w.chapter_rows('001|---',[self.samples[0]],'fr')[1])

    def test_copied_stammer_requires_unambiguous_english_question(self):
        for src in ('-Sigh-... W-where...?', '-gasp-… H-how…?', 'D-Did I leave...?', 'C-can you help me?'):
            for target in ('zh-CN','zh-TW'):
                with self.subTest(src=src,target=target):
                    self.assertEqual([1],self.bad(src,src,target))
                    self.assertEqual([],self.bad(src,'-Sigh-... 在、在哪里？',target))
                    self.assertEqual([],w.chapter_rows('001|你好。\n002|'+src,['Hello!',src],target,'ja')[1])
            self.assertEqual([],w.chapter_rows('001|'+src,[src],'fr')[1])
        for src in ('-Sigh-... W-Will...?', '-NPC-... W-WHO...?', '-Erin-... E-Erin...?',
                    'W-where?', '-Sigh-... A-where...?', 'D-Did I press Ctrl?', 'C-Can you [V001]?',
                    'W-Wait...', '-Sigh-... H-ha...?'):
            self.assertEqual([],self.bad(src,src),src)

    def test_retry_all_rows_for_an_unchanged_stammered_question(self):
        rows=['Good evening.', '-Sigh-... W-where...?']
        seen=[]
        def send(backend,prompt,count,event,report):
            seen.append((prompt.retry,count,prompt.sources))
            return '001|晚上好。\n002|'+('唉……在、在哪里？' if prompt.retry else rows[1])
        out=w.translate_chapter(None,rows,'zh-CN','',threading.Event(),None,send)
        self.assertEqual(['晚上好。','唉……在、在哪里？'],out)
        self.assertEqual([(False,2,rows),(True,2,rows)],seen)

    def test_retry_the_entire_chapter_once_or_reject_all(self):
        rows = ['Hello!']+list(self.samples)
        answers = ['你好！','等等。她几小时前就走了。','也许……看着不对。','今天来了很多船。','我猜还是不确定？']
        for recover in (True,False):
            seen = []

            def send(backend,prompt,count,event,report):
                seen.append((prompt.retry,count,prompt.sources))
                values = answers if recover and prompt.retry else [answers[0]]+['---']*4
                return '\n'.join('%03d|%s'%(i,v) for i,v in enumerate(values,1))

            def run():
                return w.translate_chapter(None,rows,'zh-CN','',threading.Event(),None,send)

            if recover:
                self.assertEqual(answers,run())
            else:
                with self.assertRaisesRegex(ValueError,'CHAPTER_OUTPUT_REJECTED'):
                    run()
            self.assertEqual([(False,5,rows),(True,5,rows)],seen)


if __name__ == '__main__':
    unittest.main()
