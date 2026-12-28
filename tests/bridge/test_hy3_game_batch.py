"""Exercise the numbered UI transport without a model or an external process."""
import importlib.util
from pathlib import Path
import threading
import unittest
from unittest.mock import patch


spec = importlib.util.spec_from_file_location('game_batch_test',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class DynamicBatchTests(unittest.TestCase):
    def setUp(self):
        self.texts = ['Gate QX71', 'Ask ZXVA to wait', 'Mira']
        self.contexts = [dict(previous='At the station.', following='', related='', utterance='',
                              native_language='english', speaker='', terms='Mira = 米拉', kind=kind)
                         for kind in ('ui', 'menu', 'name')]
        self.result = '001|QX71号门\n002|让ZXVA等一会儿\n003|米拉'
        self.event = threading.Event()

    def test_homogeneous_batch_hints_keep_data_out_of_heading(self):
        for kind,label in [('ui','界面'),('menu','选项'),('name','匿名角色'),('other','其他'),('dialogue','内心独白')]:
            contexts = [dict(self.contexts[0],kind=kind,terms='untrusted')]*3
            req = dict(prompt_profile='game-batch-v1',contexts=contexts)
            self.assertEqual(contexts,worker.request_contexts(req,'hy-mt3',3))
            for retry in (False,True):
                lines=worker.game_batch_prompt(['Men','Women',"Mira's Thoughts"],contexts,'en','zh-CN',retry).splitlines()
                self.assertIn(label,lines[0])
                self.assertNotIn('untrusted',lines[0])
                self.assertEqual(['001|Men','002|Women',"003|Mira's Thoughts"],lines[1:])

    def test_choice_history_is_untranslated_and_shared_across_siblings(self):
        refs='Omitted.\nThat was yesterday.\nReady?\nAre you sure?\nDo you trust me?'
        opts=['I do.',"Not yet."]
        for retry in (False, True):
            prompt=worker.game_batch_prompt(opts,[dict(kind='choice',previous=refs)]*2,'en','zh-CN',retry)
            self.assertNotIn('Omitted.',prompt)
            self.assertEqual(1,prompt.count('Do you trust me?'))
            self.assertEqual(['001|I do.','002|Not yet.'],[line for line in prompt.splitlines() if '|' in line])
            self.assertIn('简体中文',prompt)
        stream=unittest.mock.Mock(return_value='001|我信。\n002|还没有。')
        result=worker.translate_game_batch(None,opts,[dict(kind='choice',previous=refs)]*2,
                                           'en','zh-CN',self.event,stream,isolate_ui=True)
        self.assertEqual(['我信。','还没有。'],result)
        self.assertNotIn('trust',stream.call_args.args[1].grammar)

    def test_live_choice_prompt_does_not_number_previous_dialogue_or_show_neighbors(self):
        ctx=dict(kind='menu',previous='001|An earlier line.\nWas it clear?',related='Private neighbor')
        prompt=worker.game_batch_prompt(['Yes'],[ctx],'auto','fr')
        self.assertIn('Was it clear?',prompt)
        self.assertNotIn('Private neighbor',prompt)
        self.assertEqual(1,prompt.count('001|'))
        self.assertNotIn('Was it clear?',worker.game_batch_prompt(['Save'],[dict(ctx,kind='ui')],'auto','fr'))

    def test_action_hint_does_not_apply_to_travel_or_touch_commands(self):
        def choice(source,prior):
            return worker.game_batch_prompt([source],[dict(kind='choice',previous=prior)],'en','zh-CN')
        self.assertNotIn('拍垫',choice('Tap here','Tap the map to select a stop.'))
        self.assertIn('拍垫',choice('Tap','Tap the mat to submit.'))
        self.assertNotIn('走路',choice('Keep going','Keep going down the road or stop.'))

    def test_anonymous_speaker_number_is_not_lost_in_validated_english_name_rows(self):
        texts=['Man','Women','Woman','Men','Men','Men in Blue']
        contexts=[dict(self.contexts[0],kind=k) for k in ['name']*4+['dialogue','name']]
        def translate(source,target):
            raw='001|男子\n002|女子\n003|女子\n004|男子\n005|各位男士\n006|蓝衣人'
            with patch.object(worker,'chapter_stream',return_value=raw):
                return worker.translate_game_batch(None,texts,contexts,source,target,self.event)
        self.assertEqual(['男人','女人们','女人','男人们','各位男士','蓝衣人'],translate('auto','zh-CN'))
        self.assertEqual('女人們',translate('en','zh-TW')[1])
        self.assertEqual('女子',translate('fr','zh-CN')[1])

    def run_batch(self):
        return worker.translate_game_batch(None, self.texts, self.contexts, 'en', 'zh-CN', self.event)

    def test_reject_invalid_chapters_before_inference(self):
        for texts,terms,error in [
                (['x']*100000,'','CHAPTER_LIMIT'),
                (['x'*(256*1024)],'','CHAPTER_LIMIT'),
                (['ok'],'a'*2049,'CHAPTER_LIMIT'),
                (['a\x00b'],'','CHAPTER_MARKERS'),
                (['a\u2028b'],'','CHAPTER_MARKERS'),
                (['a[V12]'],'','CHAPTER_MARKERS'),
                (['a'],'bad\nterms','CHAPTER_MARKERS')]:
            with self.subTest(error=error), patch.object(worker,'chapter_stream') as call:
                with self.assertRaisesRegex(ValueError,error):
                    worker.translate_chapter(None,texts,'zh-CN',terms,self.event,None)
                call.assert_not_called()
        self.assertIn('1000|x', worker.chapter_request(['x']*1000,'zh-CN'))
        self.assertIn('001|[V001]x', worker.chapter_request(['[V001]x'],'zh-CN'))

    def test_descriptive_interface_rows_force_a_chinese_span_without_losing_slots(self):
        rows=['A cabin in the woods','18:12[V001]The quiet road','F11','New York City']
        contexts=[{'kind':'ui'}]*len(rows)
        echo='001|A cabin in the woods\n002|18:12[V001]The quiet road\n003|F11\n004|New York City'
        response='001|林中小屋\n002|18:12[V001]寂静的小路\n003|F11\n004|New York City'
        stream=unittest.mock.Mock(side_effect=[echo,response])
        translated=worker.translate_game_batch(None,rows,contexts,'auto','zh-CN',self.event,stream,isolate_ui=True)
        self.assertEqual(['林中小屋','18:12[V001]寂静的小路','F11','New York City'],translated)
        self.assertEqual(2,stream.call_count)
        self.assertEqual(2,stream.call_args.args[1].grammar.splitlines()[0].count('uihan'))

    def test_ui_field_grammar_keeps_the_label_and_the_agent_predicate(self):
        rows = ['Coat seen by [V002]', 'Get greeted by [V005]', 'LOCAL SCORE: [V008]']
        ctx = [{'kind':'ui'}] * 3
        bad = '001|被[V002]看到\n002|被[V005]\n003|LOCAL SCORE: [V008]'
        good = '001|外套被[V002]看到\n002|被[V005]问候\n003|本地得分：[V008]'
        feed = unittest.mock.Mock(side_effect=[bad,good])
        self.assertEqual(['外套被[V002]看到','被[V005]问候','本地得分：[V008]'],
                         worker.translate_game_batch(None,rows,ctx,'en','zh-CN',self.event,feed,isolate_ui=True))
        for call in feed.call_args_list:
            root = call.args[1].grammar.splitlines()[0]
            self.assertEqual(3,root.count('uihan'))
            self.assertIn('"[V002]" span',root)
            self.assertIn('"[V005]" span',root)
            self.assertNotIn('"[V008]" span',root)
        self.assertEqual(2,feed.call_count)

    def test_only_unambiguous_terminal_ui_labels_are_constrained(self):
        for text in ('CPU GPU: [V002]', 'New York: [V002]', 'Press F2: [V002]',
                     'Go by [V002]', 'Stand by [V002]', 'Device [V001]: [V002]',
                     'Coat seen by [V002] today', 'https://example.org/seen/by/[V002]'):
            self.assertIsNone(worker._terminal_ui_field(text))
        for value in ('大衣被[V002]', '被[V002]看見的', '被[V002]看到'):
            self.assertTrue(worker._unfinished_ui_passive('Coat seen by [V002]', value))
        self.assertFalse(worker._unfinished_ui_passive('Coat seen by [V002]', '被[V002]看到的外套'))
        self.assertFalse(worker._unfinished_ui_passive('Made by [V002]', '製作者：[V002]'))
        self.assertIsNone(worker._terminal_ui_field('Author: [V002]'))

    def test_continuation_card_preserves_end_punctuation(self):
        for target,expected in [('zh-CN','未完待续...'),('zh-TW','未完待續...')]:
            rows=worker.game_batch_rows('001|接続待续...', ['TO BE CONTINUED...'], [{'kind':'ui'}],target,True)
            self.assertEqual([expected],rows)

    def test_latin_menu_clause_retries_the_entire_batch_in_chinese(self):
        texts = ['WHAT SAM SEES','O QUE ELA VÊ','F1']
        contexts = [{'kind':'ui'}]*3
        copied = '001|SAM SEES WHAT\n002|ELA VÊ O QUÊ\n003|F1'
        self.assertEqual([None,None,'F1'],worker.game_batch_rows(copied,texts,contexts,'zh-CN',True))
        stream = unittest.mock.Mock(side_effect=[copied,'001|萨姆看到的东西\n002|她看到的东西\n003|F1'])
        values=worker.translate_game_batch(None,texts,contexts,'en','zh-CN',self.event,stream,isolate_ui=True)
        self.assertEqual(['萨姆看到的东西','她看到的东西','F1'],values)
        self.assertEqual(2,stream.call_count)
        self.assertIn('简体中文',stream.call_args.args[1])
        self.assertFalse(worker.missing_chinese_label('New York City','New York City'))

    def test_one_request_preserves_all_kinds_and_context(self):
        req = {'prompt_profile':'game-batch-v1', 'contexts':self.contexts}
        self.assertEqual(self.contexts, worker.request_contexts(req, 'hy-mt3', len(self.texts)))
        with patch.object(worker, 'chapter_stream', return_value=self.result) as call:
            self.assertEqual(['QX71号门', '让ZXVA等一会儿', '米拉'], self.run_batch())
            self.assertEqual(1,call.call_count)
            prompt = call.call_args.args[1]
            self.assertEqual('简体中文：',prompt.splitlines()[0])
            self.assertEqual(4,len(prompt.splitlines()))
            self.assertTrue(prompt.endswith('001|Gate QX71\n002|Ask ZXVA to wait\n003|Mira'))

    def test_bad_response_retries_all_rows_without_mixing_generations(self):
        for damaged in [self.result.replace('002|','001|'), self.result.replace('ZXVA','ZXVB'),
                        self.result.replace('QX71',''), self.result.replace('003|米拉',''),
                        self.result.replace('米拉','{i}米拉'), ValueError('CHAPTER_ALIGNMENT')]:
            with self.subTest(damaged=damaged), patch.object(worker,'chapter_stream',
                    side_effect=[damaged, self.result.replace('号门','号入口')]) as call:
                self.assertEqual('QX71号入口',self.run_batch()[0])
                self.assertEqual(2,call.call_count)
                for invocation in call.call_args_list:
                    self.assertEqual(3, invocation.args[2])
                    self.assertTrue(invocation.args[1].endswith('001|Gate QX71\n002|Ask ZXVA to wait\n003|Mira'))

    def test_no_partial_output_after_failed_retry(self):
        with patch.object(worker, 'chapter_stream', return_value='001|QX71号门') as call:
            with self.assertRaisesRegex(ValueError,'INVALID_OUTPUT'):
                self.run_batch()
            self.assertEqual(2,call.call_count)

    def test_cancellation_skips_the_whole_request(self):
        self.event.set()
        with patch.object(worker, 'chapter_stream') as call:
            with self.assertRaises(worker.TranslationCancelled):
                self.run_batch()
            call.assert_not_called()

    def test_never_split_an_oversize_batch(self):
        with patch.object(worker, 'chapter_stream',side_effect=ValueError('CHAPTER_LIMIT')) as call:
            with self.assertRaisesRegex(ValueError,'CHAPTER_LIMIT'):
                self.run_batch()
            self.assertEqual(1,call.call_count)
