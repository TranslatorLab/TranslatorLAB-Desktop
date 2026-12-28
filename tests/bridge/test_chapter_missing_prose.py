"""A short translated heading or interjection must not hide a dropped paragraph."""
import importlib.util
from pathlib import Path
import threading
import unittest


spec = importlib.util.spec_from_file_location('missing_prose_worker',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
w = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


class MissingProseTests(unittest.TestCase):
    speech = ('We reached the old station just before the train arrived. '
              'I thought you were waiting near the main entrance, so I went back to find you.')
    head = '[V001][V002]Market report:[V003][V004]'
    label = '[V001][V002]市场，消息：[V003][V004]'
    question = ' Should the market reopen?'

    def bad(self,source,value,target='zh-CN'):
        return w.chapter_rows('001|走吧。\n002|'+value,['Go!',source],target)[1]

    def test_multi_sentence_speech_and_empty_title_body(self):
        for target in ('zh-CN','zh-TW'):
            for value in ('我知道。','好，明白了。','是 是　是','知道了，谢谢！','好，我马上回来。'):
                with self.subTest(value=value,target=target):
                    self.assertEqual([1],self.bad(self.speech,value,target))
            for body in (self.question,' The market should reopen tomorrow.'):
                for label in (self.label, self.label.replace('市场，消息：','市場消息:')):
                    self.assertEqual([1],self.bad(self.head+body,label,target))

    def test_normal_short_renderings_and_ambiguous_sources_are_unchanged(self):
        for source in ('I will come back tomorrow.',self.speech.replace('. I',', and I'),
                       self.speech.replace('the old','the North'),
                       self.speech.replace('station','website.test'),
                       self.speech.replace('station','café'),
                       self.speech.replace('station','keyboard'),
                       self.speech.replace('station','subtitle'),
                       self.speech.replace('station','station [V001]'),
                       'Well, well, well, here we go again. '*5):
            with self.subTest(source=source):
                value='我知道。'+('[V001]' if '[V001]' in source else '')
                self.assertEqual([],self.bad(source,value))
        for value in ('好的，我马上回来。','我知道。马上到！','没事了，OK。','知道了…嗯。'):
            with self.subTest(value=value):
                self.assertEqual([],self.bad(self.speech,value))
        self.assertEqual([],w.chapter_rows('001|我知道。',[self.speech],'ja')[1])

    def test_explicit_source_is_checked_even_when_dialogue_looks_english(self):
        rows=[self.speech,self.head+self.question]
        answers=['我知道。',self.label]
        def reply(backend,prompt,count,event,report):
            self.assertFalse(prompt.retry)
            return '001|'+answers[0]+'\n002|'+answers[1]
        self.assertEqual(answers,w.translate_chapter(None,rows,'zh-CN','',threading.Event(),None,
                                                    reply,source_language='fr'))
        self.assertEqual([0,1],w.chapter_rows('001|'+answers[0]+'\n002|'+answers[1],
                                              rows,'zh-CN','en')[1])

    def test_control_tags_and_moved_body_are_not_missing_speech(self):
        source = self.head+self.question
        for text,value in (
            (source,self.label+'市场还开吗？'),
            (source,self.label.replace('：','：市场还开吗？')),
            (source,self.label.replace('：','。')),
            (self.head+' Now?',self.label),
            (self.head+' The answer is here.',self.label),
            (self.head+' Should [V005] reopen tomorrow?',self.label+'[V005]'),
            (source.replace('Market report','Menu'),self.label),
            (source.replace('Market report','Market: report'),self.label),
            (source.replace('Should','Pourquoi déjà'),self.label),
            (source.replace('market','keyboard'),self.label),
            (source.replace('[V002]',''),self.label.replace('[V002]',''))):
            with self.subTest(text=text,value=value):
                self.assertFalse(w._missing_prose(text,value))
        reordered=self.label.replace('[V003][V004]','[V004][V003]')
        self.assertFalse(w._missing_prose(source,reordered))
        self.assertEqual([1],self.bad(source,reordered))

    def test_whole_chapter_retries_once_and_never_accepts_persistent_damage(self):
        rows=['Go!',self.speech,self.head+self.question]
        answers=['走吧。','我们到车站时，火车快到了。我以为你在正门等，就回去找你。',self.label+'市场应该重开吗？']
        for recover in (True,False):
            attempts=[]
            def reply(backend,prompt,count,event,report):
                attempts.append((count,prompt.retry,prompt.sources))
                values=answers if prompt.retry and recover else [answers[0],'我知道。',self.label]
                return '\n'.join('%03d|%s'%(i,v) for i,v in enumerate(values,1))
            def run():
                return w.translate_chapter(None,rows,'zh-CN','',threading.Event(),None,reply)
            if recover:
                self.assertEqual(answers,run())
            else:
                with self.assertRaisesRegex(ValueError,'CHAPTER_OUTPUT_REJECTED'):
                    run()
            self.assertEqual([(3,False,rows),(3,True,rows)],attempts)


if __name__=='__main__':
    unittest.main()
