"""A single punctuation choice is not evidence for removing a line."""
import importlib.util
from pathlib import Path
import threading
import unittest

spec = importlib.util.spec_from_file_location(
    'dash_cluster_worker', Path(__file__).resolve().parents[2] / 'tools/offline/worker.py')
w = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


class DashClusterTests(unittest.TestCase):
    lines = [
        'She took the wrong train.',
        'When do we return the coats?',
        'We should wait for the others.',
        'His bag is by the door.',
        'They went to see the garden.',
        'Take the bags into the hall.',
        'Look up here...',
        'Good night...',
    ]
    answers = ['她上错车了。','我们什么时候还外套？','我们应该等等其他人。','他的包在门边。',
               '他们去看花园了。','把包提到大厅里去。','看这里……','晚安……']

    def rejected(self, rows, source='auto', target='zh-CN', answers=None):
        if answers is None:
            answers=['-']*len(rows)
        first='Bonjour !' if target=='fr' else '你好。'
        wire='\n'.join('%03d|%s'%(i,x)for i,x in enumerate([first]+answers,1))
        return w.chapter_rows(wire,['Hello!']+rows,target,source)[1]

    def test_cluster_is_local_to_the_current_request(self):
        self.assertEqual([],self.rejected(self.lines[:-1]))
        self.assertEqual(list(range(1,9)),self.rejected(self.lines))
        self.assertEqual(list(range(1,9)),self.rejected(self.lines,'en','zh-TW'))
        self.assertEqual([],self.rejected(self.lines,'es'))
        self.assertEqual([],self.rejected(self.lines,'en','fr'))
        self.assertEqual([],self.rejected(self.lines,answers=self.answers))
        self.assertEqual([],self.rejected(self.lines,answers=['-']*7+['晚安。']))
        self.assertEqual([],self.rejected(self.lines,answers=['—']*8))

    def test_evidence_requires_both_variety_and_substantial_english(self):
        self.assertEqual([],self.rejected(self.lines[:7]*3))
        self.assertEqual([],self.rejected(self.lines[:7]+['Look up here!']))
        self.assertEqual([],self.rejected(self.lines[:5]+['Look up here...', 'Good night...', 'Hello world.']))
        self.assertEqual([],self.rejected(['They said '+word+' was in the hall.' for word in
            ('red','orange','green','blue','white','black','yellow','gray')]))

    def test_excludes_shortcuts_marks_names_and_ambiguous_fragments(self):
        extras=['Sandy Beach...', 'When do we return the keys?', 'The panel says USB.', 'We read the subtitles.', 'Say a dash...', 'Press the button now.', 'Sing this song again.',
                'We need to type a dash.', 'Left-right...', 'Ah ah...', 'Mmm...', '---', 'Boom boom!',
                'Hit [V001] to exit.']
        self.assertEqual(list(range(1,9)), self.rejected(self.lines+extras,
            answers=['-']*(len(self.lines)+len(extras)-1)+['[V001]-']))

    def test_whole_chapter_retry_is_atomic(self):
        for good in (True,False):
            attempts=[]
            rows=['Hello!']+self.lines
            def send(backend,prompt,count,event,report):
                attempts.append(list(prompt.sources))
                replies=self.answers if good and prompt.retry else ['-']*8
                return '\n'.join('%03d|%s'%(i,v)for i,v in enumerate(['你好。']+replies,1))
            def run():
                return w.translate_chapter(None,rows,'zh-CN','',threading.Event(),None,send)
            if good:
                self.assertEqual(['你好。']+self.answers,run())
            else:
                with self.assertRaisesRegex(ValueError,'CHAPTER_OUTPUT_REJECTED'):
                    run()
            self.assertEqual([rows,rows],attempts)
