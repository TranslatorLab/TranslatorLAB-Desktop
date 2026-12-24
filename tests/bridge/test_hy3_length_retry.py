"""Whole-chapter length recovery, using fixed tokenizer sizes and a fake backend."""
import importlib.util
from pathlib import Path
import threading
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location('length_worker',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
w = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


def backend(window=49152, limit=65536, prompt=10000, answer=9000):
    def tokenize(path, body):
        assert path=='/tokenize'
        return {'tokens':range(answer if body['content'].startswith('001|') else prompt)}
    return SimpleNamespace(usage='game',device='cpu',chapter_window=window,
                           window_limit=limit,child=Mock(),_http=tokenize,_start=Mock())


def sample(size,refs,markers):
    rows=['Open locker %d%s.'%(i,' [V%03d]'%(i+1) if i<markers else '') for i in range(size)]
    return dict(texts=rows,known=[i*size//refs for i in range(refs)])


def reply(prompt):
    return '\n'.join('%03d|%s'%(key,'#' if src=='#' else
        '打开第%d个储物柜。%s'%(i,''.join(w._CHAPTER_TAG.findall(src))))
        for i,(key,src) in enumerate(zip(prompt.ids,prompt.sources)))


class LengthRecoveryTests(unittest.TestCase):
    def test_yarn_never_silently_reduces_an_admitted_slot_to_16k(self):
        for slot in (4096,8192,16384,20480,32768,49152,65536):
            args=w.hy3_context_flags(slot)
            opts=dict(zip(args[::2],args[1::2]))
            origin=int(opts['--yarn-orig-ctx'])
            self.assertGreaterEqual(origin*int(opts['--rope-scale']),slot)
            self.assertEqual(origin/int(opts['--yarn-beta-fast']),256)
            self.assertEqual(origin/int(opts['--yarn-beta-slow']),8192)

    def test_actual_16k_server_cannot_claim_a_49k_slot(self):
        for bad in (None,True,'49152',16384):
            with self.assertRaisesRegex(RuntimeError,'KV_CONFIGURATION_REJECTED'):
                w.check_hy3_slot({'default_generation_settings':{'n_ctx':bad}},49152)
        w.check_hy3_slot({'default_generation_settings':{'n_ctx':49152}},49152)

    def run_group(self,model,job,send):
        request=dict(id='g',type='translate',prompt_profile='game-offline-v1',
                     source_language='en',target_language='zh-CN',chapters=[job])
        run=w.GameGroup(model,'hy-mt3',request,threading.Event())
        records=[]
        with patch.object(w,'chapter_http',side_effect=send),patch.object(w,'emit',records.append):
            run.run()
        self.assertEqual((0,0,0),(run.active,run.reserved,run.tokenizers))
        self.assertEqual(['chapter','complete'],[item['type'] for item in records])
        return records[0]

    def test_large_final_pass_after_alignment_or_content_failure_uses_existing_headroom(self):
        for profile in [(480,57,370),(484,49,200)]:
            for first in ('alignment','damaged'):
                with self.subTest(profile=profile,first=first):
                    model=backend()
                    job=sample(*profile)
                    size,refs,markers=profile
                    limits=[]
                    def send(model,prompt,count,event,report,available,*_):
                        limits.append(available)
                        self.assertEqual(size,count)
                        self.assertEqual(size,len(prompt.splitlines())-1)
                        self.assertEqual(refs,prompt.sources.count('#'))
                        self.assertEqual(markers,prompt.count('[V'))
                        if len(limits)==1:
                            if first=='alignment':raise ValueError('CHAPTER_ALIGNMENT')
                            return reply(prompt).replace('[V002]','',1)
                        if available<16700:raise w.ChapterTruncated(420)
                        return reply(prompt)
                    result=self.run_group(model,job,send)
                    self.assertEqual([14400,18000],limits)
                    self.assertEqual(size,len(result['texts']))
                    self.assertEqual(job['texts'][0],result['texts'][0])
                    self.assertIn('[V002]',result['texts'][1])
                    model._start.assert_not_called()

    def test_rejected_or_truncated_retry_does_not_start_a_third_generation(self):
        model=backend(window=24576,limit=24576)
        limits=[]
        def send(model,prompt,count,event,report,available,*_):
            limits.append(available)
            if len(limits)==1:raise ValueError('CHAPTER_ALIGNMENT')
            raise w.ChapterTruncated(410)
        result=self.run_group(model,sample(480,57,370),send)
        self.assertEqual([14400,14448],limits)
        self.assertEqual('OUTPUT_LIMIT',result['error'])
        self.assertNotIn('texts',result)
        model._start.assert_not_called()

    def test_references_and_short_prefix_cannot_underestimate_heavy_tail(self):
        sources=['#']*200+['Hi.']*100+['A much longer note [V001] '+'word '*20]*100
        line_only=w.retry_budget(9000,21800,400,(12000,300),49152)
        weighted=w.retry_budget(9000,21800,400,(12000,300),49152,sources)
        self.assertEqual(28328,line_only)
        self.assertEqual(33128,weighted)
        self.assertEqual(32768,w.retry_budget(9000,21800,400,(12000,300),32768,sources))
        self.assertEqual(65536,w.retry_budget(24000,60000,400,(35000,150),131072,sources))
        self.assertEqual(1424,w.retry_budget(272,912,2,(512,0),16384,['A','B']))
        self.assertEqual(line_only,w.retry_budget(9000,21800,400,(12000,300),49152,['One']*400))

    def test_serial_length_retry_grows_once_and_preserves_all_rows(self):
        model=backend(16384,65536,4000,3800)
        limits=[]
        def send(model,prompt,count,event,report,available):
            limits.append(available)
            self.assertEqual(2,count)
            if len(limits)==1:raise w.ChapterTruncated(1)
            return '001|第一行\n002|第二行'
        with patch.object(w,'CHILDREN',[model.child]),patch.object(w,'chapter_http',side_effect=send):
            self.assertEqual(['第一行','第二行'],w.translate_chapter(
                model,['First','Second'],'zh-CN','',threading.Event(),None))
        self.assertEqual([12256,28640],limits)
        self.assertEqual(32768,model.chapter_window)
        model._start.assert_called_once()

    def test_failed_64k_resize_restores_48k_admission(self):
        model=backend()
        model._start.side_effect=[RuntimeError('allocation'),None]
        with patch.object(w,'CHILDREN',[model.child]):
            with self.assertRaisesRegex(ValueError,'CHAPTER_LIMIT'):
                w.ensure_chapter_window(model,50000)
            self.assertEqual((49152,49152),(model.chapter_window,model.window_limit))
            w.ensure_chapter_window(model,46000)
            with self.assertRaisesRegex(ValueError,'CHAPTER_LIMIT'):
                w.ensure_chapter_window(model,50000)
        self.assertEqual(2,model._start.call_count)

    def test_resize_respects_device_ceiling_and_uses_intermediate_step(self):
        for limit in (49152,65536):
            model=backend(32768,limit)
            with patch.object(w,'CHILDREN',[model.child]):
                w.ensure_chapter_window(model,41000)
                self.assertEqual(49152,model.chapter_window)
                model._start.assert_called_once()

    def test_interruption_and_cancellation_do_not_trigger_growth(self):
        for cancel in (False,True):
            model=backend(16384,65536,4000,3800)
            event=threading.Event()
            def send(*args):
                if cancel:
                    event.set()
                    raise w.ChapterTruncated(1)
                raise ValueError('INFERENCE_FAILED')
            with patch.object(w,'chapter_http',side_effect=send) as call:
                with self.assertRaises(w.TranslationCancelled if cancel else ValueError):
                    w.translate_chapter(model,['First','Second'],'zh-CN','',event,None)
                call.assert_called_once()
            model._start.assert_not_called()
