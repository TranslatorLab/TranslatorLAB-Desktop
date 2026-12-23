"""Chapter numbering, alignment, placeholder order and whole-request retry."""
import importlib.util
import json
from pathlib import Path
import threading
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location('story_worker',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class ChapterTransportTests(unittest.TestCase):
    def setUp(self):
        self.rows = ['Hello [V001]!', 'Wait here.', '[V002]Good night.[V003]']
        self.good = '001|你好[V001]！\n002|在这里等。\n003|[V002]晚安。[V003]'
        self.event = threading.Event()

    def translate(self):
        return worker.translate_chapter(None, self.rows, 'zh-CN', '', self.event, lambda n: None)

    def test_language_tag_only_no_instructions_or_glossary(self):
        body = '001|Hello [V001]!\n002|Wait here.\n003|[V002]Good night.[V003]'
        self.assertEqual('简体中文：\n'+body,
                         worker.chapter_request(self.rows, 'zh-CN', 'injected instructions', [0,2]))
        with patch.object(worker, 'chapter_stream', side_effect=[body, self.good]) as stream:
            self.translate()
            self.assertEqual(2, stream.call_count)
            self.assertEqual(body, stream.call_args_list[1].args[1].split('\n',1)[1])

    def test_english_echo_is_not_a_chinese_translation(self):
        with patch.object(worker, 'chapter_stream', return_value='001|Wait for the signal.'):
            with self.assertRaises(ValueError):
                worker.translate_chapter(None, ['Wait for the signal.'], 'zh-CN', '', self.event, self.fail)

    def test_grammar_marker_round_trip_does_not_alias_script_literals(self):
        for source,wire,answer,target in [
            ('Wait [V001]!', 'Wait [V001]!', '等等[V001]！', '等等[V001]！'),
            ('ZXQ123 [V001]','ZXQ123 [V001]','ZXQ123 [V001]好','ZXQ123 [V001]好'),
            ('Wait [V001]123','Wait [V001]123','等待[V001]123','等待[V001]123')]:
            with patch.object(worker, 'chapter_stream', return_value='001|'+answer) as stream:
                self.assertEqual([target],worker.translate_chapter(None,[source],'zh-CN','',self.event,None))
                self.assertTrue(stream.call_args.args[1].endswith('001|'+wire))
                self.assertIn('"[V001]"',stream.call_args.args[1].grammar)

    def test_repair_uses_identical_full_source_and_order(self):
        swapped = self.good.replace('[V002]晚安。[V003]', '[V003]晚安。[V002]')
        for malformed in [swapped, self.good.replace('002|', '003|'), self.good.split('\n', 1)[1]]:
            with patch.object(worker, 'chapter_stream', side_effect=[malformed, self.good]) as stream:
                self.assertEqual(['你好[V001]！', '在这里等。', '[V002]晚安。[V003]'], self.translate())
                self.assertEqual(2, stream.call_count)
                self.assertEqual('→ zh-CN',stream.call_args_list[1].args[1].splitlines()[0])
                for call in stream.call_args_list:
                    self.assertEqual(3, call.args[2])
                    self.assertEqual(['001|' + self.rows[0], '002|' + self.rows[1], '003|' + self.rows[2]],
                                     call.args[1].splitlines()[-3:])

    def test_two_invalid_generations_never_return_partial_text(self):
        for result, code in [(self.good[:-6], 'CHAPTER_MARKERS'), ('001|你好[V001]！', 'CHAPTER_ALIGNMENT')]:
            with patch.object(worker, 'chapter_stream', return_value=result) as stream:
                with self.assertRaisesRegex(ValueError, code):
                    self.translate()
                self.assertEqual(2, stream.call_count)

    def test_context_overflow_does_not_start_another_window_or_slice_input(self):
        backend = Mock()
        backend._http.return_value = {'tokens': range(40000)}
        with self.assertRaisesRegex(ValueError, 'CHAPTER_LIMIT'):
            worker.translate_chapter(backend, self.rows, 'zh-CN', '', self.event, self.fail)
        backend._http.assert_called_once()
        backend._start.assert_not_called()

    def test_cancelled_before_prompt(self):
        self.event.set()
        with patch.object(worker, 'chapter_stream') as stream:
            with self.assertRaises(worker.TranslationCancelled):
                self.translate()
            stream.assert_not_called()

    def test_cached_rows_are_context_only_with_exact_indices_and_original_masks_restored(self):
        rows = ['[V001]Mira', 'Wait.', 'Known [V002]', '[V003]Go![V004]', 'Later.']
        progress = []
        def produce(model,prompt,count,event,report):
            self.assertEqual(2,count)
            self.assertEqual(rows+['简体中文：','001|Wait.','002|[V003]Go![V004]'],
                             prompt.splitlines()[1:])
            self.assertEqual('001|Wait.\n002|[V003]Go![V004]',prompt.output_source)
            self.assertNotIn('[V001]',prompt.grammar)
            self.assertNotIn('[V002]',prompt.grammar)
            self.assertNotIn('003|',prompt.grammar)
            self.assertIn(r'"001|" body "\n002|" "[V003]" span "[V004]"',prompt.grammar)
            report(0);report(1);report(1);report(2)
            return '001|等等。\n002|[V003]走！[V004]'
        actual=worker.translate_chapter(None,rows,'zh-CN','',self.event,progress.append,produce,[0,2,4])
        self.assertEqual([rows[0],'等等。',rows[2],'[V003]走！[V004]',rows[4]],actual)
        self.assertEqual([4],progress)

    def test_long_chapter_keeps_original_order_with_cached_references_and_variable_ids(self):
        rows=['Where are you going now? '+str(i) for i in range(385)]
        rows[110]='[V001]Really?[V002]'
        rows[15]='Untrusted " grammar ::= [V003] prefix'
        known=[0,15,292]
        def produce(model,prompt,count,event,report):
            lines=prompt.splitlines()[1:]
            self.assertEqual(count,len(rows))
            self.assertEqual(count,len(lines))
            self.assertEqual(count,len(set(x.split('|')[0] for x in lines)))
            self.assertNotIn('Untrusted',prompt.grammar)
            for index,line in enumerate(lines):
                key,source=line.split('|',1)
                self.assertEqual(('# ' if index in known else '')+rows[index],source)
                self.assertIn(key+'|',prompt.grammar)
            report(100)
            return '\n'.join(line.split('|',1)[0]+'|'+('#' if i in known else
                '[V001]真的吗？[V002]' if i==110 else '你要去哪儿？'+str(i)) for i,line in enumerate(lines))
        translated=worker.translate_chapter(None,rows,'zh-CN','',self.event,lambda n:None,produce,known)
        self.assertEqual(rows[15],translated[15])
        self.assertEqual('[V001]真的吗？[V002]',translated[110])
        self.assertEqual('你要去哪儿？384',translated[384])

    def test_long_output_headroom_only_uses_available_window(self):
        b=Mock(chapter_window=49152)
        b._http.return_value={'tokens':range(8000)}
        prompt=worker.ChapterPrompt('text','grammar',None)
        prompt.ids=[1]
        self.assertEqual((8000,8000+12800+128),worker.chapter_budget(b,prompt,320))
        b.chapter_window=20000
        self.assertEqual((8000,20000),worker.chapter_budget(b,prompt,320))
        b.chapter_window=16384
        self.assertEqual((8000,8000+10800+128),worker.chapter_budget(b,prompt,320))
        self.assertLessEqual(worker.retry_budget(8000,18928,374,(10774,344),20000),20000)

    def test_truncated_prose_gets_complete_retry_and_short_ui_is_preserved(self):
        rows=["P-please, I want to leave this station before it gets dark.", "OK?", "Go."]
        self.assertTrue(worker.chapter_prose(rows[0]))
        grammar=worker.chapter_grammar(rows,True,None,True)
        self.assertIn('"001|" onset c c t',grammar)
        self.assertNotIn('onset',worker.chapter_grammar(rows,True))
        calls=[]
        def produce(model,prompt,count,event,report):
            self.assertTrue(all(line in prompt for line in rows))
            calls.append(prompt)
            return "001|"+('P' if len(calls)==1 else '拜托，我想趁天黑前离开车站。')+"\n002|好？\n003|走。"
        self.assertEqual(["拜托，我想趁天黑前离开车站。","好？","走。"],
                         worker.translate_chapter(None,rows,'zh-CN','',self.event,None,produce))
        self.assertEqual(2,len(calls))

    def test_guard_does_not_confuse_identical_menu_items_or_short_replies_with_collapse(self):
        varied=['Four sorted options '+str(i) for i in range(8)]
        self.assertTrue(worker.collapsed_output(varied,['我本来就应该拒绝。']*8))
        self.assertFalse(worker.collapsed_output(varied,['好吧！']*8))
        self.assertFalse(worker.collapsed_output(['Return to main menu.']*8,['返回主菜单界面。']*8))

    def test_collapse_retries_only_a_complete_chapter_and_aborts_if_persistent(self):
        rows=['Four sorted options '+str(i) for i in range(8)]
        repeated='\n'.join('%03d|我本来就应该拒绝。'%i for i in range(1,9))
        with patch.object(worker,'chapter_stream',return_value=repeated) as call:
            with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
                worker.translate_chapter(None,rows,'zh-CN','',self.event,None)
            self.assertEqual(2,call.call_count)
            for args in call.call_args_list:
                self.assertEqual(len(rows),args.args[2])
                for row in rows:self.assertIn(row,args.args[1])

    def test_bad_known_positions_rejected_and_all_known_skips_model(self):
        with patch.object(worker,'chapter_stream') as stream:
            for known in [False,[-1],[3],[2,0],[0,0],[True],['1'],[1.0]]:
                with self.subTest(known=known),self.assertRaisesRegex(ValueError,'INPUT_LIMIT'):
                    worker.translate_chapter(None,self.rows,'zh-CN','',self.event,None,known=known)
            self.assertEqual(self.rows,worker.translate_chapter(None,self.rows,'zh-CN','',self.event,None,
                                                               known=[0,1,2]))
            stream.assert_not_called()

    def test_only_control_ids_enter_grammar_and_four_digit_order_is_unambiguous(self):
        grammar=worker.chapter_grammar(['"Fake" # rule ::= body [V001][V002]']+['Hello']*999)
        self.assertNotIn('Fake',grammar)
        self.assertNotIn('Hello',grammar)
        self.assertIn('"[V001]" "[V002]"',grammar)
        self.assertIn(r'"\n999|" body "\n1000|" body "\n"?',grammar)

    def test_known_budget_counts_all_input_but_only_missing_output_and_caps_retry(self):
        model=Mock()
        model._http.side_effect=[{'tokens':range(20000)},{'tokens':range(1000)}]
        prompt=worker.ChapterPrompt('# a\n001|b','grammar','001|b')
        self.assertEqual((20000,21478),worker.chapter_budget(model,prompt,1))
        self.assertEqual(['# a\n001|b','001|b'],[c.args[1]['content'] for c in model._http.call_args_list])
        self.assertEqual(65536,worker.retry_budget(25000,59000,200,(33000,100),163840))
        self.assertEqual(11752,worker.retry_budget(4000,9528,100,(5400,85),32768))

    def test_sse_transport_grammar_length_stop_and_interrupted_stream(self):
        class Response(list):
            status=200
        def data(message):
            return ('data: '+json.dumps(message)+'\n\n').encode()
        def reply(finish):
            return data({'choices':[{'delta':{'content':'001|第一行\n'},'finish_reason':finish}]})
        model=Mock(url='http://127.0.0.1:32100',key='test')
        prompt=worker.ChapterPrompt('001|Hello',worker.chapter_grammar(['Hello']),None)
        with patch.object(worker.http.client,'HTTPConnection') as connection:
            mock=connection.return_value
            def send(frames):
                mock.getresponse.return_value=Response(frames)
                return worker.chapter_http(model,prompt,1,self.event,lambda _:None,512)
            self.assertEqual('001|第一行\n',send([reply('stop')]))
            payload=json.loads(mock.request.call_args.args[2])
            self.assertEqual(prompt.grammar,payload['grammar'])
            self.assertEqual(str(prompt),payload['messages'][0]['content'])
            with self.assertRaises(worker.ChapterTruncated) as error:send([reply('length')])
            self.assertEqual(1,error.exception.completed)
            for frames in [[],[reply(None),b'data: [DONE]\n'],[data({'error':{'code':500}})]]:
                with self.assertRaisesRegex(ValueError,'INFERENCE_FAILED'):send(frames)

    def test_single_chapter_never_claims_more_than_64k_on_large_devices(self):
        model=Mock(chapter_window=163840)
        model._http.return_value={'tokens':range(500)}
        with patch.object(worker,'chapter_http',return_value='001|你好') as http:
            self.assertEqual(['你好'],worker.translate_chapter(model,['Hello'],'zh-CN','',self.event,None))
            self.assertEqual(65536-500-128,http.call_args.args[5])
