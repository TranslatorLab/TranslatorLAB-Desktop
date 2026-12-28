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

    def test_explicit_target_excludes_untrusted_glossary_and_keeps_full_body(self):
        body = '001|Hello [V001]!\n002|Wait here.\n003|[V002]Good night.[V003]'
        self.assertIn('内心独白',worker._STORY_HINT)
        self.assertIn('翻译为简体中文',worker._story_hint('zh-CN'))
        self.assertEqual(worker._story_hint('zh-CN')+'简体中文：\n'+body,
                         worker.chapter_request(self.rows, 'zh-CN', 'injected instructions', [0,2]))
        with patch.object(worker, 'chapter_stream', side_effect=[body, self.good]) as stream:
            self.translate()
            self.assertEqual(2, stream.call_count)
            self.assertEqual(body, stream.call_args_list[1].args[1].split('\n',1)[1])

    def test_short_ellipsis_stays_before_the_mask_in_chinese_story_dialogue(self):
        part = " Before we leave, we really should discuss how to get back to town."
        src = "Wait here...[V001]" + part
        for bounded in [True, False]:
            grammar = worker.chapter_grammar([src], bounded, chinese=True, dialogue=True)
            self.assertIn('"001|" pauseclause "[V001]"', grammar)
            self.assertIn("pauseclause ::= pausehead1 [.…。]", grammar)
            self.assertNotIn("Wait here", grammar)
        self.assertNotIn("pauseclause", worker.chapter_grammar([src], chinese=True))
        self.assertNotIn("pauseclause", worker.chapter_grammar([src], dialogue=True))
        for text in ["Wait here.[V001]"+part, "Wait here...[V001] You!", "Alice Jones...[V001]"+part,
                     "ABC DEF...[V001]"+part, "Wait here...[V001]"+part+"[V002]"]:
            self.assertNotIn("pauseclause", worker.chapter_grammar([text], chinese=True, dialogue=True))

    def test_choice_direction_and_integrity(self):
        rows = ['Agree', 'Refuse [V001]']
        ctx = [{'kind':'choice'}]*2
        prompt = worker.game_batch_prompt(rows,ctx,'en','zh-CN')
        self.assertIn('对话选项翻译为简体中文',prompt)
        self.assertIn('肯定与否定',prompt)
        self.assertEqual(['001|Agree','002|Refuse [V001]'],prompt.splitlines()[1:])
        self.assertTrue(worker.copied_choice('Refuse (cost)', 'Refuse（消耗）'))
        self.assertFalse(worker.copied_choice('Alex','Alex'))
        for response in ['001|Agree\n002|拒绝 [V001]','002|拒绝 [V001]\n001|同意','001|同意\n002|拒绝']:
            with self.assertRaises(ValueError):
                worker.game_batch_rows(response,rows,ctx,'zh-CN')

    def test_whole_retry_preserves_every_row_and_changes_long_echo_keys(self):
        rows=['Will you wait for the next train?']*102
        self.assertTrue(worker.lost_dialogue(rows[0],rows[0]))
        def emit(backend,prompt,count,event,progress):
            self.assertEqual(102,count)
            self.assertEqual(rows,[line.split('|',1)[1] for line in prompt.splitlines()[1:]])
            if not prompt.retry:
                raise ValueError('CHAPTER_ALIGNMENT')
            self.assertIn('逐行翻译成简体中文',prompt)
            self.assertEqual(count,len(set(prompt.ids)))
            return '\n'.join('%03d|你会等下一班火车吗？'%key for key in prompt.ids)
        with patch.object(worker,'chapter_stream',side_effect=emit):
            self.assertEqual(['你会等下一班火车吗？']*102,
                worker.translate_chapter(None,rows,'zh-CN','',self.event,None))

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
                self.assertIn('逐行翻译成简体中文',stream.call_args_list[1].args[1].splitlines()[0])
                for call in stream.call_args_list:
                    self.assertEqual(3, call.args[2])
                    self.assertEqual(['001|' + self.rows[0], '002|' + self.rows[1], '003|' + self.rows[2]],
                                     call.args[1].splitlines()[-3:])

    def test_two_invalid_generations_never_return_partial_text(self):
        for result, code in [(self.good[:-6], 'CHAPTER_OUTPUT_REJECTED'), ('001|你好[V001]！', 'CHAPTER_ALIGNMENT')]:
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

    def test_medium_chapter_has_one_copy_and_anchors_even_around_cached_asides(self):
        lines=['A new letter on the desk '+str(i) for i in range(90)]
        known=[14,32,40,54,68]
        def stream(model,prompt,count,event,report):
            wire=prompt.splitlines()[1:]
            self.assertEqual(len(lines),count)
            self.assertEqual(len(lines),len(wire))
            for i,row in enumerate(wire):
                self.assertEqual(('# ' if i in known else '')+lines[i],row.split('|',1)[1])
            return '\n'.join(row.split('|',1)[0]+'|'+('#' if i in known else '新信件'+str(i))
                             for i,row in enumerate(wire))
        got=worker.translate_chapter(None,lines,'zh-CN','',self.event,None,stream,known)
        self.assertEqual([t if i in known else '新信件'+str(i) for i,t in enumerate(lines)],got)

    def test_aligned_question_pattern_and_single_anomaly_are_not_an_offset(self):
        counts=[5,20,11,7,16,5,14,16,10,19,4,13,8,11,20,15,6,12,8]
        source=['red '*n+('?' if i%3==0 else '.')for i,n in enumerate(counts)]
        target=['红'*n+('？' if i%3==0 else '。')for i,n in enumerate(counts)]
        self.assertFalse(worker.shifted_chapter(source,target))
        self.assertTrue(worker.shifted_chapter(source,target[1:]+target[:1]))
        self.assertTrue(worker.shifted_chapter(source,target[-1:]+target[:-1]))
        target[7]=target[8]
        self.assertFalse(worker.shifted_chapter(source,target))
        self.assertFalse(worker.shifted_chapter(source,['是的。']*len(source)))

    def test_full_width_generated_masks_are_not_dialogue(self):
        self.assertEqual([0],worker.chapter_rows('001|先去［V003］。',['We will go first.'],'zh-CN')[1])
        self.assertEqual([],worker.chapter_rows('001|型号［V003］。',['Model ［V003］.'],'zh-CN')[1])
        self.assertEqual([0],worker.chapter_rows('001|[V001]你好V001。',['Hello [V001].'],'zh-CN')[1])
        self.assertEqual([],worker.chapter_rows('001|[V001]用V028。',['[V001] uses V028.'],'zh-CN')[1])
        example="C-can't he just pick another library?"
        self.assertTrue(worker.lost_dialogue(example,example))

    def test_english_echo_requires_prose_and_keeps_names_and_ui(self):
        self.assertTrue(worker.lost_dialogue("So you think I should leave now?",'So you think I should leave now?'))
        self.assertTrue(worker.lost_dialogue("T-the lights in the city are beautiful!",'T--'))
        self.assertFalse(worker.lost_dialogue('North Coast Sports Club','North Coast Sports Club'))
        self.assertFalse(worker.lost_dialogue('T-tom?', 'T...'))
        self.assertFalse(worker.lost_dialogue('I think we should return home now.', '我觉得咱们该回家了。'))
        self.assertFalse(worker.lost_dialogue('Do you think I should click this button?',
                                              'Do you think I should click this button?'))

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

    def test_mixed_untranslated_block_is_repaired_as_one_chapter(self):
        rows=['A while later...', 'Did we make it to the station?', '#',
              'Where is the last bus going?', 'OK', 'The ticket office is closed.', 'Wait!']
        result=rows[:-1]+['等等！']
        self.assertEqual([0,1,3,4,5],worker.copied_dialogue(rows,result))
        wire=lambda seq:'\n'.join('%03d|%s'%(i,x) for i,x in enumerate(seq,1))
        self.assertEqual([0,1,3,4,5],worker.chapter_rows(wire(result),rows,'zh-CN')[1])
        self.assertEqual([],worker.copied_dialogue(rows[:5],rows[:5]))
        self.assertEqual([],worker.copied_dialogue(['RPG','A','Bob']*4,['RPG','A','Bob']*4))
        self.assertEqual([],worker.chapter_rows(wire(result[:-1]+['Wait!']),rows,'fr')[1])
        originals=[s for s in rows if s!='#']
        corrected=['过了一会儿……','咱们到车站了吗？','末班车开往哪里？','好','售票处关门了。','等一下。']
        with patch.object(worker,'chapter_stream',side_effect=[
                wire(originals[:-1]+['等等！']),wire(corrected)]) as stream:
            values=worker.translate_chapter(None,originals,'zh-CN','',self.event,None)
            self.assertEqual(corrected,values)
            self.assertEqual(2,stream.call_count)
            for c in stream.call_args_list:
                self.assertTrue(all(x in c.args[1] for x in originals))
        grammar=worker.chapter_grammar(['He decided to return to the station before dark.',
                                         'Steve arrived at the railway station just in time.'],True,None,True)
        self.assertIn('"001|" onset c c ',grammar)
        self.assertIn('002|" c c c ',grammar)

    def test_abort_early_only_on_strong_english_copy_signal(self):
        class Response(list):
            status=200
        texts=['He decided to leave the station before dark.','#',
               'She was going to see the next train.','They would catch the next train.']
        en='\n'.join('%03d|%s'%(i,v) for i,v in enumerate(texts,1))+'\n'
        prompt=worker.ChapterPrompt(en,'x',None)
        prompt.sources=texts
        prompt.guard_echo=True
        model=Mock(url='http://127.0.0.1:32100',key='test')
        with patch.object(worker.http.client,'HTTPConnection') as connection:
            packet={'choices':[{'delta':{'content':en},'finish_reason':'stop'}]}
            connection.return_value.getresponse.return_value=Response([('data: '+json.dumps(packet)+'\n').encode()])
            with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
                worker.chapter_http(model,prompt,len(texts),self.event,lambda _:None,512)
            prompt.guard_echo=False
            self.assertEqual(en,worker.chapter_http(model,prompt,len(texts),self.event,lambda _:None,512))

    def test_retry_prefers_intact_answer_and_rechecks_merged_values(self):
        texts=['The traveller returned to the forest after '+str(i)+' days.' for i in range(6)]
        same='他们都回到山里。'
        first=[same]*4+['X','旅程结束了。']
        full=['旅人回到了森林'+str(i)+'。' for i in range(6)]
        full[4]=same
        def run(second):
            responses=['\n'.join('%03d|%s'%(i,x) for i,x in enumerate(seq,1)) for seq in (first,second)]
            with patch.object(worker,'chapter_stream',side_effect=responses):
                return worker.translate_chapter(None,texts,'zh-CN','',self.event,None)
        self.assertEqual(full,run(full))
        partial=full[:];partial[5]='X'
        with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
            run(partial)
        partial[4]='旅人走进了森林。'
        self.assertEqual(first[:4]+[partial[4],first[5]],run(partial))

    def test_actions_and_mask_lookalikes(self):
        texts=['Disable background wall (Better performance)','Enable All','[V001]Hello.']
        grammar=worker.chapter_grammar(texts,True,None,True)
        self.assertIn('"001|" onset t',grammar)
        self.assertIn('｜［］',grammar)
        self.assertNotIn('｜［］',worker.chapter_grammar(texts+['［OK］'],True,None,True))
        self.assertNotIn('｜［］',worker.chapter_grammar(texts))
        self.assertFalse(worker.copied_action('Enable SDK','开启 SDK'))
        self.assertFalse(worker.copied_action('ACME Studio (PC)','ACME Studio（电脑）'))
        self.assertTrue(worker.copied_action('Wait ($2)','Wait（$2）'))
        raw='001|Disable background wall（性能更好）\n002|全部开启\n003|[V001]你好。'
        self.assertEqual([0],worker.chapter_rows(raw,texts,'zh-CN')[1])
        self.assertEqual([],worker.chapter_rows(raw,texts,'ja')[1])
        with self.assertRaisesRegex(ValueError,'TARGET_LANGUAGE'):
            worker.game_batch_rows('001|Enable All',['Enable All'],[{'kind':'menu'}],'zh-TW')
        with self.assertRaisesRegex(ValueError,'TARGET_LANGUAGE'):
            worker.game_batch_rows('001|Enable All',['Enable All'],[{'kind':'name'}],'zh-CN')
        self.assertEqual(['MC'],worker.game_batch_rows('001|MC',['MC'],[{'kind':'name'}],'zh-CN'))

    def test_copied_paragraph_and_distant_title_references(self):
        paragraph="But you said the train would stop at every station. The sign says otherwise. That means we still need to change trains."
        self.assertTrue(worker.lost_dialogue(paragraph,paragraph))
        texts=['The River Behind the Mountains','#','#','#']*3
        self.assertEqual([],worker.copied_dialogue(texts,texts))

    def test_short_reply_must_not_repeat_a_cached_statistic(self):
        rows=['Our audience has grown to over two million readers this month.', 'Will they like it?']
        wrong='本月我们的读者人数已达到两百万。'
        self.assertEqual([1],worker.carried_quantity(rows,[1],[wrong]))
        for phrase in ('Over two million?', 'How many readers?', 'We have the same number.', 'That is [V002]!'):
            self.assertEqual([],worker.carried_quantity([rows[0],phrase],[1],[wrong]))
        with patch.object(worker,'chapter_stream',side_effect=['001|'+wrong,'001|他们会喜欢吗？']) as stream:
            result=worker.translate_chapter(None,rows,'zh-CN','',self.event,None,known=[0])
            self.assertEqual(2,stream.call_count)
            self.assertEqual([rows[0],'他们会喜欢吗？'],result)
            for args in stream.call_args_list:
                for text in rows:self.assertIn(text,args.args[1])

    def test_cached_majority_retains_full_context_without_repeating_cached_rows(self):
        lines=['Read the message at station %d.'%i for i in range(80)]
        known=list(range(20))+list(range(21,70,2))
        pending=[i for i in range(len(lines)) if i not in known]
        calls=[]
        def send(model,prompt,count,event,progress):
            calls.append(count)
            rows=prompt.splitlines()
            self.assertIsNone(prompt.ids)
            self.assertEqual(lines,rows[1:len(lines)+1])
            self.assertEqual([lines[i] for i in pending],
                             [r.split('|',1)[1] for r in rows[-count:]])
            return '\n'.join('%03d|阅读第%d站的消息。'%(j+1,i)
                             for j,i in enumerate(pending))
        result=worker.translate_chapter(None,lines,'zh-CN','',self.event,None,send,known)
        self.assertEqual([len(pending)],calls)
        self.assertEqual([s if i in known else '阅读第%d站的消息。'%i
                          for i,s in enumerate(lines)],result)

    def test_first_person_tail_retries_question_with_whole_context(self):
        rows = ['A cached introduction.', 'The rain fell', 'all around me']
        calls = []
        def send(backend,prompt,count,event,report):
            calls.append(prompt)
            self.assertEqual(2,count)
            self.assertIn('me 译为',prompt)
            self.assertIn('\n'.join(rows),prompt)
            return '001|雨落在\n002|' + ('我四周' if prompt.retry else '这是怎么回事？')
        result=worker.translate_chapter(None,rows,'zh-CN','',self.event,None,send,[0])
        self.assertEqual([rows[0], '雨落在', '我四周'], result)
        self.assertEqual(2,len(calls))

    def test_first_person_tail_cannot_vanish_into_punctuation(self):
        with self.assertRaisesRegex(ValueError,'CHAPTER_OUTPUT_REJECTED'):
            worker.translate_chapter(None,['right behind me'],'zh-TW','',self.event,None,
                                     lambda *args:'001|……')
        for answer in ('就在我身后', '在身後'):
            self.assertEqual([answer],worker.translate_chapter(None,['right behind me'],'zh-TW','',
                self.event,None,lambda *args:'001|'+answer))

    def test_first_person_hint_is_not_a_general_question_rule(self):
        for text,target in [('Next to me','zh-CN'), ('over me?','zh-CN'),
                            ('left over me','zh-CN'), ('behind me','fr')]:
            def send(backend,prompt,count,event,report):
                self.assertNotIn('me 译为',prompt)
                return '001|在我旁边？' if target=='zh-CN' else '001|derrière moi'
            self.assertEqual(1,len(worker.translate_chapter(None,[text],target,'',self.event,None,send)))
        self.assertFalse(worker._first_person_fragment('[V001]over me'))
        self.assertFalse(worker._first_person_fragment('behind me\n'))

    def test_sparse_reply_still_sees_full_chapter(self):
        texts=['Station departure platform %d'%i for i in range(420)]
        def send(backend,prompt,count,event,report):
            self.assertEqual(12,count)
            self.assertIsNone(prompt.ids)
            self.assertTrue(all(t in prompt for t in texts))
            return '\n'.join('%03d|站台%d'%(i+1,i) for i in range(count))
        actual=worker.translate_chapter(None,texts,'zh-CN','',self.event,None,send,list(range(408)))
        self.assertEqual(texts[:408],actual[:408])
        self.assertEqual('站台11',actual[-1])

    def test_output_error_compatibility(self):
        error=ValueError('CHAPTER_OUTPUT_REJECTED')
        self.assertEqual('CHAPTER_MARKERS',worker.worker_error_code(error))
        self.assertEqual('CHAPTER_OUTPUT_REJECTED',worker.worker_error_code(error,True))
        self.assertEqual('CHAPTER_MARKERS',worker.worker_error_code(ValueError('CHAPTER_MARKERS'),True))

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
