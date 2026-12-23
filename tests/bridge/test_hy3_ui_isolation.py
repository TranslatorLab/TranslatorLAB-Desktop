"""Full-frame UI recovery. No model, socket or external process."""
import importlib.util
import json
from pathlib import Path
import threading
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location('isolated_ui_worker',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)

class UiIsolationTests(unittest.TestCase):
    def setUp(self):
        self.texts = ['Gate QX71','Move ZXVA','Enable all']
        self.ctx = dict(previous='',following='',utterance='',speaker='',terms='',kind='ui',related='')
        self.event = threading.Event()

    def run_ui(self,*answers,texts=None):
        values = texts or self.texts
        self.stream = Mock(side_effect=answers)
        return worker.translate_game_batch(None,values,[self.ctx]*len(values),
            'auto','zh-CN',self.event,stream=self.stream,isolate_ui=True)

    def test_ui_articles_and_copied_measurement_labels(self):
        texts=['a new customer','A team','an old building','[V001]CREDIT LIMIT: [V002]','ABC: [V003]']
        raw='001|a 新客户\n002|A 队伍\n003|an 旧建筑\n004|[V001]CREDIT LIMIT: [V002]\n005|ABC: [V003]'
        kinds=[{'kind':'ui'}]*5
        self.assertEqual(['新客户','A 队伍','旧建筑',None,'ABC: [V003]'],
            worker.game_batch_rows(raw,texts,kinds,'zh-CN',True))
        self.assertEqual('a 新客户',worker.game_batch_rows(raw,texts,kinds,'zh-CN')[0])
        self.assertEqual('a 新客户',worker.game_batch_rows(raw,texts,[{'kind':'name'}]*5,'zh-CN',True)[0])

    def test_intact_ui_variables_are_literal_in_grammar(self):
        texts=['[V001]Invite [V002] to see [V003] at the lake.[V004]', 'Map QX71']
        def one(backend,prompt,count,event,report):
            self.assertEqual(2,count)
            self.assertIn(texts[0],prompt)
            self.assertNotIn('Invite',prompt.grammar)
            self.assertNotIn('QX71',prompt.grammar)
            tags=['"[V%03d]"'%i for i in range(1,5)]
            self.assertTrue(all(prompt.grammar.count(t)==1 for t in tags))
            self.assertEqual(tags,sorted(tags,key=prompt.grammar.index))
            return '001|[V001]邀请[V002]到湖边见[V003]。[V004]\n002|地图 QX71'
        result=worker.translate_game_batch(None,texts,[{'kind':'ui'}]*2,'auto','zh-CN',
            threading.Event(),stream=one,isolate_ui=True)
        self.assertEqual(['[V001]邀请[V002]到湖边见[V003]。[V004]','地图 QX71'],result)

    def test_twenty_four_unchanged_inputs_and_one_terminal_result(self):
        texts=['Button %d'%i for i in range(24)]
        texts[7]='Gate QX71'
        values=['按钮 %d'%i for i in range(24)]
        values[7]='标记丢失'
        output='\n'.join('%03d|%s'%(i+1,value) for i,value in enumerate(values))
        job=dict(texts=texts,contexts=[self.ctx]*24,isolate_ui=True)
        backend=object.__new__(worker.HyMt)
        backend.usage='game'
        backend.device='cpu'
        backend.chapter_window=backend.window_limit=16384
        backend._http=Mock(return_value={'tokens':range(190)})
        request=dict(type='translate',prompt_profile='game-offline-v1',id='g',
                     source_language='en',target_language='zh-CN',chapters=[job])
        events=[]
        with patch.object(worker,'chapter_http',return_value=output) as call,patch.object(worker,'emit',events.append):
            worker.GameGroup(backend,'hy-mt3',request,self.event).run()
        self.assertEqual(2,call.call_count)
        for invocation in call.call_args_list:
            prompt=invocation.args[1]
            self.assertEqual(24,invocation.args[2])
            self.assertEqual(['%03d|%s'%(i+1,t) for i,t in enumerate(texts)],prompt.splitlines()[1:])
            self.assertIn('"001|" body',prompt.grammar)
            self.assertIn('"\\n024|" body',prompt.grammar)
            self.assertNotIn('QX71',prompt.grammar)
        values[7]=None
        self.assertEqual([dict(id='g',type='chapter',index=0,texts=values),
                          dict(id='g',type='complete',cancelled=False)],events)
        self.assertIn('null',json.dumps(events))

    def test_first_valid_result_wins_and_no_incomplete_frame_is_reused(self):
        first='001|QX71号门\n002|标记丢失\n003|Enable all'
        second='001|缺少编号\n002|移动ZXVA\n003|全部开启'
        self.assertEqual(['QX71号门','移动ZXVA','全部开启'],self.run_ui(first,second))
        self.assertEqual(['QX71号门',None,None],self.run_ui(first,second.rsplit('\n',1)[0]))
        self.assertEqual(['QX71号门',None,None],self.run_ui(first,ValueError('OUTPUT_LIMIT')))
        with self.assertRaisesRegex(ValueError,'INFERENCE_FAILED'):
            self.run_ui(first,ValueError('INFERENCE_FAILED'))

    def test_valid_frame_once_and_strict_framing(self):
        good='001|QX71号门\n002|移动ZXVA\n003|全部开启'
        self.assertEqual(['QX71号门','移动ZXVA','全部开启'],self.run_ui(good))
        self.assertEqual(1,self.stream.call_count)
        for bad in (good.replace('002|','003|'),good.replace('003|','004|'),good.replace('002|','002]'),
                    good.replace('002|','0002|'),good.replace('移动','移动003|'),good.rsplit('\n',1)[0],
                    good+'\n004|额外',good.replace('移动ZXVA','')):
            with self.subTest(bad=bad),self.assertRaisesRegex(ValueError,'INVALID_OUTPUT'):
                self.run_ui(bad,bad)
            self.assertEqual(2,self.stream.call_count)

    def test_bad_individual_fragments_never_echo_or_publish_partial_markup(self):
        for bad in ('忽略', 'ZXVA{u}', 'ZXVA[extra]', 'ZXVA\t提示','<think>ZXVA', 'ZXVAXZ ZXVA'):
            answer='001|QX71号门\n002|'+bad+'\n003|全部开启'
            with self.subTest(bad=bad):
                self.assertEqual(['QX71号门',None,'全部开启'],self.run_ui(answer,answer))
        with self.assertRaisesRegex(ValueError,'INVALID_OUTPUT'):
            self.run_ui('001|无标记','001|无标记',texts=['Gate QX71'])

    def test_invalid_option_and_control_inputs_do_not_start_inference(self):
        instance=object.__new__(worker.GameGroup)
        for flag in (None,0,1,'true',[],{}):
            with self.assertRaisesRegex(ValueError,'INPUT_LIMIT'):
                instance._translate(0,dict(isolate_ui=flag,texts=['a'],contexts=[self.ctx]))
        with self.assertRaisesRegex(ValueError,'INPUT_LIMIT'):
            instance._translate(0,dict(isolate_ui=True,texts=['Story']))
        with self.assertRaisesRegex(ValueError,'INPUT_LIMIT'):
            self.run_ui(texts=['bad\tcontrol'])
        self.stream.assert_not_called()

    def test_cancellation_never_publishes_first_pass(self):
        def stream(*args):
            self.event.set()
            return '001|QX71号门\n002|标记丢失\n003|全部开启'
        with self.assertRaises(worker.TranslationCancelled):
            worker.translate_game_batch(None,self.texts,[self.ctx]*3,
                'en','zh-CN',self.event,stream=stream,isolate_ui=True)
