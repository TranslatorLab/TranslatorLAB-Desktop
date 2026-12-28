"""Compact chapter anchors must not turn into translated dialogue."""
import importlib.util
import threading
import unittest
from pathlib import Path

spec=importlib.util.spec_from_file_location("worker_row_test",Path(__file__).resolve().parents[2]/'tools/offline/worker.py')
worker=importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class RowAnchorTests(unittest.TestCase):
    def test_chapter_reasons_are_opt_in_and_keep_both_attempts(self):
        for texts,values,reason,legacy in [
            (['Call me after tomorrow.'],['走吧201继续820出发。'],'CHAPTER_ROW_IDS','CHAPTER_ALIGNMENT'),
            (['Look at the new horse.'],['快看。 翻译结果'],'CHAPTER_NOTE','CHAPTER_OUTPUT_REJECTED'),
            (['Take option number '+str(i) for i in range(6)],['他离开这个地方了。']*6,'CHAPTER_REPEAT','CHAPTER_ALIGNMENT'),
            (['I went out to the store.']*3,['I went out to the store.']*3,'CHAPTER_COPY','CHAPTER_OUTPUT_REJECTED')]:
            attempts=[]
            def stream(model,prompt,count,event,report):
                attempts.append(prompt.retry)
                return '\n'.join('%03d|%s'%(i+1,v) for i,v in enumerate(values))
            with self.subTest(reason=reason):
                with self.assertRaises(ValueError) as caught:
                    worker.translate_chapter(None,texts,'zh-CN','',threading.Event(),None,stream)
                self.assertEqual([False,True],attempts)
                error=caught.exception
                self.assertEqual(legacy,worker.worker_error_code(error,True))
                self.assertEqual(reason,worker.worker_error_code(error,True,True))
                self.assertEqual(legacy,worker.worker_error_code(error,True,'yes'))
                self.assertEqual(legacy if legacy=='CHAPTER_ALIGNMENT' else 'CHAPTER_MARKERS',
                                 worker.worker_error_code(error))
        for e in (ValueError('CHAPTER_NOTE'),RuntimeError('CHAPTER_SHIFT: private')):
            self.assertEqual('INFERENCE_FAILED',worker.worker_error_code(e,True,True))
        self.assertEqual('CHAPTER_ALIGNMENT',worker.worker_error_code(
            worker.ChapterRejection('CHAPTER_ROW_IDS/private'),True,True))

    def test_instruction_echo_is_damaged_even_if_the_masks_are_ordered(self):
        src=['I invited [V001] for tea.', 'We walked [V002]together[V003].', 'It is getting dark.']
        bad=['我请人喝茶。 翻译结果[V001]', '我们[V002]一起走。 翻譯結果[V003]', '天黑了—— 翻译结果']
        good=['我请[V001]来喝茶。','我们[V002]一起[V003]走。','天快黑了。']
        def rows(v):return '\n'.join('%03d|%s'%(i+1,x)for i,x in enumerate(v))
        self.assertEqual((bad,[0,1,2]),worker.chapter_rows(rows(bad),src,'zh-CN'))
        for s,v in zip(['Check the translation.','Read the subtitles.','What language is this?'],bad):
            self.assertFalse(worker.chapter_instruction_echo(s,v))
        self.assertTrue(worker.chapter_instruction_echo('Go home.','保留编号和占位符。简体中文翻译结果如下：回家。'))
        self.assertFalse(worker.chapter_instruction_echo('Go home.','回家吧。 翻译结果不准确。'))
        def retry(model,prompt,count,event,report):return rows(good if prompt.retry else bad)
        self.assertEqual(good,worker.translate_chapter(None,src,'zh-CN','',threading.Event(),None,retry))
        def broken(*args):return rows(bad)
        with self.assertRaisesRegex(ValueError,'CHAPTER_OUTPUT_REJECTED'):
            worker.translate_chapter(None,src,'zh-CN','',threading.Event(),None,broken)

    def test_headings_and_genuine_technical_lines(self):
        for heading in ('翻译结果：回家。','回家。翻译结果如下：','回家。 翻譯結果：',
                        '和[V001]翻译结果[V002]去了商店。','回家。此处留一个占位符。'):
            self.assertTrue(worker.chapter_instruction_echo('Go home.',heading))
        for src,value in (('Keep IDs and tokens.','保留编号和占位符。'),
                          ('Use a place-holder.','此处填入占位符。'),
                          ('A place holder goes here.','此处填入占位符。'),
                          ('Use a slot here.','此处使用占位符。'),
                          ('Study the translation.','翻译结果：回家。'),
                          ('Go home.','回家。翻译结果会在下方展示。')):
            self.assertFalse(worker.chapter_instruction_echo(src,value))

    def test_bounded_dialogue_starts_with_nonwhite_character(self):
        rows=['Oh?', 'Open the door.', 'He looked at the road again and seemed to be alone.','#']
        grammar=worker.chapter_grammar(rows,True,{3},True,dialogue=True)
        root=grammar.splitlines()[0]
        self.assertIn('"001|" lead t12?',root)
        self.assertIn('"\\n002|" plainonset',root)
        self.assertIn('"\\n003|" plainonset',root)
        self.assertIn('"\\n004|#"',root)
        for name in ['lead','plainonset']:
            rule=next(line for line in grammar.splitlines() if line.startswith(name+' ::='))
            for value in (r'\x20',r'\xa0',r'\u1680',r'\u3000'):
                self.assertIn(value,rule)
        self.assertNotIn('lead ::=',worker.chapter_grammar(rows,True,{3},False,dialogue=True))
        self.assertNotIn('lead ::=',worker.chapter_grammar(rows,True,{3},True))

    def test_asides_and_linked_slots_preserve_order_and_bounds(self):
        rows=['[V001](It was getting dark.)[V002]','(I saw [V003] and [V004] in the park.)',
              '[V005](GPS is still working.)[V006]', 'I told [V007] that [V008] went home.',
              'I hope [V009] does not tell [V010] about my trip.',
              "[V011] doesn't tell [V012] about the map."]
        grammar=worker.chapter_grammar(rows,True,None,True,dialogue=True)
        pieces=grammar.splitlines()[0].split(r'\n')
        self.assertIn('"[V001]" "(" han inner',pieces[0])
        self.assertIn('"[V003]" connector "[V004]" inner',pieces[1])
        self.assertIn('? ")"',pieces[1])
        self.assertNotIn('inner',pieces[2])
        self.assertNotIn('connector',pieces[3])
        self.assertIn('"[V009]" wish "[V010]"',pieces[4])
        self.assertIn('"[V011]" notell "[V012]"',pieces[5])
        self.assertNotIn('inner*',grammar)
        self.assertNotIn('head*',grammar)
        self.assertNotIn('别',next(x for x in grammar.splitlines() if x.startswith('notell ::=')))
        self.assertNotIn('notell ::=',worker.chapter_grammar(rows,True,None,False,dialogue=True))
        self.assertNotIn('notell ::=',worker.chapter_grammar(rows,True,None,True))
        slots=worker.ChapterSlots.create(rows)
        compact=slots.grammar(grammar)
        self.assertNotIn('[V00',compact)
        self.assertIn('"◆" connector "◇"',compact)
        self.assertIn(slots.reserved,next(x for x in compact.splitlines() if x.startswith('inner ::=')))

    def test_discovery_subject_remains_after_the_listener(self):
        rows=["I hope [V001] doesn't tell [V002] about what he caught me doing.",
              "[V003] does not tell [V004] about what she caught me doing.",
              "[V005] does not tell [V006] about what he caught on film."]
        grammar=worker.chapter_grammar(rows,False,None,True,dialogue=True)
        root=grammar.splitlines()[0].split(r'\n')
        self.assertIn('wish "[V002]" sawhe',root[0])
        self.assertIn('notell "[V004]" sawshe',root[1])
        self.assertNotIn('sawhe',root[2])
        self.assertIn('"他"',grammar)
        self.assertIn('"她"',grammar)
        self.assertNotIn('caught ::=',worker.chapter_grammar(rows,False,None,False,dialogue=True))

    def test_spliced_turns_retry_with_the_whole_chapter(self):
        source=['Did you get the map?', 'Come home soon.']
        bad='拿到了吗？——当然了！——不行！——好啊！'
        for value in (bad,'拿到⦊了！——好啊！','好的⦊，行⦉。'):
            self.assertTrue(worker.spliced_dialogue(source[0],value))
        for text,value in [('One -- two -- three!',bad),('Hi!',bad),
                ('Hi? Fine! Yes! Really?',bad),('Here ⦊ and there.', '这里⦊——那里。'),
                ('Did you get the map?', '拿到地图了吗？——我想想！——有了！')]:
            self.assertFalse(worker.spliced_dialogue(text,value))
        for succeeds in (True,False):
            attempts=[]
            def replay(b,prompt,count,event,report):
                self.assertEqual(2,count)
                attempts.append(prompt.retry)
                return '001|'+('拿到地图了吗？' if succeeds and prompt.retry else bad)+'\n002|早点回家。'
            if succeeds:
                self.assertEqual(['拿到地图了吗？','早点回家。'],worker.translate_chapter(
                    None,source,'zh-CN','',threading.Event(),None,replay))
            else:
                with self.assertRaises(worker.ChapterRejection) as caught:
                    worker.translate_chapter(None,source,'zh-CN','',threading.Event(),None,replay)
                self.assertEqual('CHAPTER_REPEAT',worker.worker_error_code(caught.exception,True,True))
            self.assertEqual([False,True],attempts)
        self.assertIn('⦊',worker.chapter_grammar(source,True,None,True,dialogue=True))
        self.assertNotIn('⦊',worker.chapter_grammar(['I like ⦊.'],True,None,True,dialogue=True))

    def test_compact_slot_imitations_never_replace_real_source_glyphs(self):
        for glyph in '◊◎◦\uf0b7':
            src=['The train stopped at the station.']
            self.assertIn(glyph,worker.chapter_grammar(src,True,None,True,dialogue=True))
            self.assertNotIn(glyph,worker.chapter_grammar(src+['Press '+glyph],True,None,True,dialogue=True))
            self.assertNotIn(glyph,worker.chapter_grammar(src,True,None,False,dialogue=True))
            self.assertNotIn(glyph,worker.chapter_grammar(src,True,None,True))

    def test_inserted_notes_in_grouped_text_and_dialogue(self):
        text='I finally fixed it.'
        bad='我终于修好了。（注：原文末尾出现重复字符）'
        self.assertTrue(worker.chapter_instruction_echo(text,bad))
        self.assertTrue(worker.chapter_instruction_echo(text,'我完成了。註：原文有誤。'))
        for t in ('Note: the original is incorrect.', 'Please read the transcript.', 'Look at the annotation.'):
            self.assertFalse(worker.chapter_instruction_echo(t,bad))
        self.assertFalse(worker.chapter_instruction_echo(text,'修好了。注：工具还给你。'))
        raw='001|'+bad+'\n002|返回'
        self.assertEqual([None,'返回'],worker.game_batch_rows(raw,[text,'Back'],
                [{'kind':'other'},{'kind':'ui'}],'zh-CN',True))
        self.assertEqual(([bad],[0]),worker.chapter_rows('001|'+bad,[text],'zh-CN'))

    def test_aside_and_pause_grammar_never_closes_beyond_the_slot(self):
        rows=['(We should leave now...)','We should try walking all the way back to the station.[V001] It is probably a lot easier than walking along the coast.',
              'Some people like the view. It is peaceful.[V002] It is probably a lot easier than walking along the coast.',
              '(Turn left (or right) now.)']
        grammar=worker.chapter_grammar(rows,True,None,True,dialogue=True)
        root=grammar.splitlines()[0].split(r'\n')
        self.assertIn('("(" inner',root[0])
        self.assertIn('"（" inner',root[0])
        self.assertIn('[。！？.?!] "[V001]"',root[1])
        self.assertNotIn('head',root[2])
        self.assertNotIn('inner',root[3])
        self.assertNotIn('head',worker.chapter_grammar(rows,True,None,False,dialogue=True))
        self.assertIn('head1 ::= head',worker.chapter_grammar(rows[1:2],True,None,True,dialogue=True))

    def test_expanded_retry_must_not_displace_a_nearly_full_chapter(self):
        class Model:
            compact_slots=True
            window_limit=49152
            chapter_window=49152
            def _http(self,path,payload):return {'tokens':range(19000)}
        calls=[]
        def stream(b,prompt,count,event,report):
            calls.append((prompt.retry,prompt.short_slots))
            self.assertLessEqual(worker.chapter_budget(b,prompt,count)[1],b.window_limit)
            raise ValueError('CHAPTER_ALIGNMENT')
        rows=['We went with [V%03d] together.'%i for i in range(1,221)]
        with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
            worker.translate_chapter(Model(),rows,'zh-CN','',threading.Event(),None,stream)
        self.assertEqual([(False,True),(True,True)],calls)

    def test_compact_chapter_reserves_capped_window_on_both_attempts(self):
        class Model:
            compact_slots=True
            window_limit=65536
            chapter_window=16384
            def _http(self,path,payload):
                self.path=path
                return {'tokens':range(31000)}
        b=Model()
        rows=['I see [V%03d] by the gate.'%i for i in range(1,230)]
        calls=[]
        def stream(model,prompt,count,event,report):
            self.assertEqual(len(rows),count)
            self.assertEqual(len(rows),prompt.count('◆'))
            self.assertTrue(prompt.short_slots)
            self.assertEqual((31000,65536),worker.chapter_budget(b,prompt,count))
            calls.append(prompt.retry)
            raise worker.ChapterTruncated(220)
        with self.assertRaisesRegex(ValueError,'OUTPUT_LIMIT'):
            worker.translate_chapter(b,rows,'zh-CN','',threading.Event(),None,stream)
        self.assertEqual([False,True],calls)
        for limit,count,short,ids,src in ((64000,229,True,[1],rows),(65536,229,False,[1],rows),
                (65536,229,True,None,rows),(65536,4000,True,[1],['English.']*4000),
                (65536,229,True,[1],['会面。']*229)):
            b.window_limit=limit
            prompt=worker.ChapterPrompt('source','grammar',None)
            prompt.short_slots=short
            prompt.ids=ids
            prompt.sources=src
            with self.assertRaisesRegex(ValueError,'CHAPTER_LIMIT'):
                worker.chapter_budget(b,prompt,count)

    def test_copied_parenthesis_requires_independent_lines_and_no_source_parenthesis(self):
        src=['Visit the %s.'%x for x in 'bank farm well river hill garden station village'.split()]
        bad=['去那里吧。)']*len(src)
        for t in [src[:-1],src[:1]*12]:
            v=[bad[0]]*len(t)
            worker.strip_copied_closers(t,v)
            self.assertEqual([bad[0]]*len(t),v)
        controls=['（小心！）','(小心。)','看这里。)','好了 :)','哎呀。)','拜托。)']
        values=bad+controls
        worker.strip_copied_closers(src+['Careful!','Careful!','(Look here.)','OK :)','#','[V003]'],values)
        self.assertEqual(['去那里吧。']*8+controls,values)

    def test_spelled_quantities_can_become_numbered_stats(self):
        source=['Choose your reward.', 'One hundred - health, two hundred - mana.']
        values=['请选择奖励。', '100-生命值，200-魔法值。']
        self.assertTrue(worker.invented_row_list(source[0],values[1]))
        self.assertFalse(worker.invented_row_list(source[1],values[1]))
        def stream(model,prompt,count,event,report):
            self.assertFalse(prompt.retry)
            return '001|'+values[0]+'\n002|'+values[1]
        self.assertEqual(values,worker.translate_chapter(None,source,'zh-CN','',threading.Event(),None,stream))

    def test_contractions_do_not_inflate_distinct_replies(self):
        source=['What is going on?', "What's going on?", 'What is happening?',
                'What’s happening?', 'What is going on here?']
        values=['这是怎么回事？']*len(source)
        def stream(model,prompt,count,event,report):
            self.assertFalse(prompt.retry)
            return '\n'.join('%03d|%s'%(i+1,v) for i,v in enumerate(values))
        self.assertEqual(values,worker.translate_chapter(None,source,'zh-CN','',threading.Event(),None,stream))
        self.assertTrue(worker.collapsed_output(source+['Get the horses ready!', 'Finish the letter.'],
                                                values+values[:2]))

    def test_permutation_evidence(self):
        source='We really should return to the camp before daybreak. '*4
        for answer in ['快走。201 去营地 820 去山下','看这里。９７０？我们回去，５９２……',
                       '有封信。488 下一行110去看看','有封信。201│❶走吧。','快走。201 去营地 580 去山下']:
            self.assertTrue(worker.invented_row_list(source,answer),answer)
            with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
                worker.chapter_rows('001|'+answer,[source],'zh-CN')
        for s,v in [('Room 201 is next to Room 820.','201 号房在 820 号房旁边。'),
                    ('We should walk two hundred miles.', '步行201公里或820英里。'),
                    ('Check the slots [V201] and [V820].', '查看[V201]和[V820]。'),
                    ('Find the car.', '找到车牌A201和B820。'),('Check again.', '核对 2018 和 8200。'),
                    ('Head back to the camp.', '回营地。201 是门牌。')]:
            self.assertFalse(worker.invented_row_list(s,v),v)

    def test_following_id_and_fixture(self):
        for answer in ('回去吧。242（走吧。）', '走吧２４２……再等等。','走吧。 242 等等。'):
            self.assertTrue(worker.leaked_next_id('Go home.',answer,242))
            self.assertFalse(worker.leaked_next_id('Go home.',answer,241))
        for src,out in [('Try a few miles.', '走242公里。'),('The code is 242.', '这里是242（密码）。'),
                        ('Pay in cash.', '支付$242。'),('Go now.', '在1242年。'),('Look here.', '查看[V242]！')]:
            self.assertFalse(worker.leaked_next_id(src,out,242))
        rows=['We will go back to the camp tonight.','Watch the stars.']*8
        attempts=[]
        def stream(model,prompt,count,event,report):
            attempts.append(list(prompt.ids))
            values=['我们今晚回营地。' if i%2==0 else '看星星。' for i in range(count)]
            values[1]='#'
            if not prompt.retry:
                values[0]+='%03d（再等等。）'%prompt.ids[1]
            return '\n'.join('%03d|%s'%(k,v) for k,v in zip(prompt.ids,values))
        out=worker.translate_chapter(None,rows,'zh-CN','',threading.Event(),None,stream,[1])
        self.assertEqual(2,len(attempts))
        self.assertEqual([16,16],list(map(len,attempts)))
        self.assertEqual(rows[1],out[1])
        self.assertEqual('我们今晚回营地。',out[0])

    def test_no_source_symbol_is_forbidden(self):
        grammar=worker.chapter_grammar(['First line [V123]','Second line'],chinese=True,dialogue=True)
        self.assertIn('│',grammar)
        self.assertIn('❶',grammar)
        grammar=worker.chapter_grammar(['Press ❶│❷ now.'],chinese=True,dialogue=True)
        self.assertNotIn('│',grammar)
        self.assertNotIn('❶',grammar)
        self.assertNotIn('❷',grammar)

    def test_collapsed_sentences_require_distinct_sources_and_repeat_evidence(self):
        words="return calling speak sailing brave ask demand request turn welcome send high answer leave garden cottage letter island moon flowers night rain stone blue".split()
        original=[' '.join(words[(i+j)%len(words)] for j in (0,4,9,13,15,20)) for i in range(len(words))]
        repeated='我会马上回来。'
        answers=[(repeated+repeated if i<10 else '')+'消息%d。'%i+repeated for i in range(len(words))]
        self.assertTrue(worker.collapsed_dialogue(original,answers))
        self.assertFalse(worker.collapsed_dialogue(original[:10],answers[:10]))
        self.assertFalse(worker.collapsed_dialogue([original[0]]*len(words),answers))
        self.assertFalse(worker.collapsed_dialogue(original,[repeated]*len(words)))
        self.assertFalse(worker.collapsed_dialogue([s+' Come back.' for s in original],answers))
        self.assertFalse(worker.collapsed_dialogue(original,[v.replace(repeated,'瓦尔特船长。') for v in answers]))

    def test_identical_chapter_repetitions_never_enter_the_returned_batch(self):
        words="return calling speak sailing brave ask demand request turn welcome send high answer leave garden cottage letter island moon flowers night rain stone blue".split()
        source=[' '.join(words[(i+j)%len(words)] for j in (0,4,9,13,15,20)) for i in range(len(words))]
        attempts=[]
        def stream(model,prompt,count,event,report):
            attempts.append(count)
            return '\n'.join('%03d|%s消息%d。我会马上回来。'%(i+1, '我会马上回来。'*2 if i<10 else '',i)
                             for i in range(count))
        with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
            worker.translate_chapter(None,source,'zh-CN','',threading.Event(),None,stream)
        self.assertEqual([len(source)]*2,attempts)

    def test_separate_rows_forming_one_displaced_sequence(self):
        ids=[620,242,861,483,105]
        texts=['Wait here.', 'Follow me.', 'Stay here.', 'Speak up.', 'Let us go home.']
        answer=['等等。483 往前走。','跟我来。105 下一行。','你留在这里。','大声点。','我们回家。']
        self.assertTrue(worker.leaked_anchor_run(texts,answer,ids))
        self.assertFalse(worker.leaked_anchor_run(texts,answer,None))
        self.assertFalse(worker.leaked_anchor_run(texts,['等一下。']+answer[1:],ids))
        self.assertFalse(worker.leaked_anchor_run(texts,['走了483公里。']+answer[1:],ids))
        self.assertTrue(worker.leaked_next_id('Follow me.', '跟我来。242',242))

    def test_missing_rpgmaker_sentences_are_not_three_digit_responses(self):
        for src,out in [('Please follow me today.','848'),('That road looks promising.','００４-'),
                        ('That road looks promising.','前面122再123再124再125。')]:
            self.assertTrue(worker.invented_row_list(src,out))
        for src,out in [('One hundred and two','102'),('Dial nine one one now.','911'),
                        ('Stage 1 is about to start.','281'),('OK','003')]:
            self.assertFalse(worker.invented_row_list(src,out))
        rows=['Please follow me today.','That road looks promising.', 'Ready?']
        self.assertTrue(worker.leaked_anchor_run(rows,['001/跟我来。','002这条路不错。','准备好了吗？'],None))
        self.assertFalse(worker.leaked_anchor_run(rows,['房间001/跟我来。','这条路不错。','准备好了吗？'],None))

    def test_wire_digits_belong_to_ids_and_slots_unless_text_may_include_numbers(self):
        rows=['We should return to the camp before dawn.','Wait [V002] right here.','At 08:15 pay $20.',
              'Give me three apples.','We will meet in April.','Turn to the second page.','Call the emergency number.']
        head=worker.chapter_grammar(rows,True,None,True,dialogue=True).splitlines()[0]
        self.assertIn('plain',head.split('"\\n002|"')[0])
        self.assertIn('"[V002]"',head)
        self.assertNotIn('plain',head.split('"\\n003|"')[1])
        self.assertNotIn('plain',worker.chapter_grammar(rows,False,None,True,dialogue=True))
        self.assertNotIn('plain',worker.chapter_grammar(rows,True,None,False,dialogue=True))
        self.assertNotIn('plain',worker.chapter_grammar(rows,True,None,True,dialogue=False))
        self.assertNotIn('camp',head)
