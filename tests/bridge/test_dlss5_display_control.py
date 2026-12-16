"""Asynchronous scene bridge contracts; no GPU or user game is launched."""
from media_scope_fixture import media_fixture_source
import hashlib,json,textwrap,types,unittest
from pathlib import Path

SOURCE=Path(__file__).resolve().parents[2]
RAW=media_fixture_source(SOURCE/'bridge/renpy8/dlss5.rpy')
BODY=textwrap.dedent(RAW.split('init 999 python hide:\n',1)[1].split('    class _DlssSceneLayer(',1)[0])

class Render:
    def __init__(self,width=64,height=64):
        self.width,self.height=width,height
        self.children,self.dependencies,self.render_of=[],[],[]
        self.properties=None
    def blit(self,child,position,focus=False): self.children.append((child,position[0],position[1],focus,False))
    def depends_on(self,child,focus=False): self.dependencies.append((child,focus))
    def subsurface(self,rect):
        result=Render(rect[2],rect[3]);result.blit(self,(-rect[0],-rect[1]));return result

class Surface:
    def __init__(self,size,alpha=True): self.size,self.data=size,None
    def from_data(self,data): self.data=data

class GpuTexture:
    def __init__(self,number=17):
        self.number,self.loaded=number,True
        self.texture_width=self.texture_height=64

class Native:
    def __init__(self):
        self.context=42
        self.dimensions=(64,64)
        self.state=1
        self.sequence=0
        self.closed=False
        self.discarded=False
    def current_context(self): return self.context
    def status(self): return dict(state=self.state,workerPid=1001,fenceOutHandle=9001,internalFenceValue=1,adapterLuid=777)
    def submit(self,texture,sequence,flags=1): self.state,self.sequence=3,sequence;return 1
    def poll(self,texture): self.state=1;self.discarded=texture==0;return 1,self.sequence
    def close(self): self.closed=True

class DisplayControlTests(unittest.TestCase):
    def setUp(self):
        self.time=10.0
        self.renpy=types.SimpleNamespace(Render=Render,Displayable=object,config=types.SimpleNamespace(skipping=False),
            game=types.SimpleNamespace(interface=types.SimpleNamespace(ongoing_transition=False)),
            display=types.SimpleNamespace(render=types.SimpleNamespace(per_frame=False,invalidate=lambda value:None),
                draw=types.SimpleNamespace(load_texture=lambda surface:surface),pgrender=types.SimpleNamespace(surface=Surface)))
        namespace={'renpy':self.renpy}
        compat=textwrap.dedent(media_fixture_source(SOURCE/'bridge/renpy8/dlss5_compat.rpy').split('init 998 python hide:\n',1)[1])
        exec(compile(compat,'production-compat','exec'),namespace)
        exec(compile(BODY,'scene-contract','exec'),namespace)
        namespace['_DlssSceneLayer']=type('Layer',(),{})
        self.namespace=namespace
        self.state=namespace['_DlssSceneSession'](1,'x'*32,'unused')
        self.state.renderer,self.state.started,self.state.connected='gl2',True,True
        self.state.now=lambda:self.time
        self.raw=b'\x10\x20\x30\xff'*4096
        self.captures=0
        def capture(original):
            self.captures+=1
            return self.raw,64,64
        self.state.capture=capture

    def render(self,key='scene-a',static=True,signature='image-render',original=None):
        return self.state.render_scene(original or Render(),key,static,signature)

    def complete(self,job=None):
        request,source,meta=job or self.state.pending
        self.state.pending=None
        self.state.inflight=None
        self.state.completed=(dict(request,feature18Verified=True,processedFrames=1,processMs=20),b'\x80'*len(source),meta)
        return request

    def gpu(self):
        self.state.transport='gpu'
        self.state.native_descriptor={'workerPid':1001}
        self.state.native=Native()
        self.renpy.display.draw.texture_loader=object()
        self.state.gpu_loader=self.renpy.display.draw.texture_loader
        self.gpu_renders=0
        def texture(original):
            self.gpu_renders+=1
            return GpuTexture(17+self.gpu_renders)
        self.state.gpu_texture=texture
        return self.state.native

    def gpu_complete(self):
        self.state.native.state=4
        self.state.gpu_pump()
        request,unused,meta=self.state.pending
        self.state.pending=None
        self.state.completed=(dict(request,transport='gpu',feature18Verified=True,processedFrames=1),meta['texture'],meta)
        return request

    def test_gpu_never_reads_cpu_pixels_and_static_reuses_verified_texture(self):
        self.gpu()
        self.render()
        self.assertEqual(self.captures,0)
        self.assertEqual(self.state.stats['gpuSubmits'],1)
        self.gpu_complete()
        for unused in range(20):
            self.time+=.2
            output,mark=self.render()
            self.assertEqual(mark['transport'],'gpu')
            self.assertNotIn('sourceHash',mark)
        self.assertEqual(self.captures,0)
        self.assertEqual(self.gpu_renders,2)
        self.assertEqual(self.state.stats['gpuSubmits'],1)
        self.assertEqual(self.state.cache_bytes,64*64*4)

    def test_gpu_result_never_displays_before_host_verification(self):
        native=self.gpu()
        self.render()
        native.state=4
        self.state.gpu_pump()
        self.time+=.2
        output,mark=self.render()
        self.assertIsNone(mark)
        self.assertIsNotNone(self.state.pending)
        self.assertEqual(self.state.cache_bytes,0)
        self.assertEqual(self.state.stats['gpuSubmits'],1)

    def test_gpu_pause_discards_native_late_result_without_texture_allocation(self):
        native=self.gpu()
        self.render()
        self.state.update_control({'controlRevision':1,'displayPaused':True})
        native.state=4
        self.state.gpu_pump()
        self.assertTrue(native.discarded)
        self.assertEqual(self.gpu_renders,1)
        self.assertIsNone(self.state.pending)
        self.assertEqual(self.state.stats['gpuDiscarded'],1)

    def test_gpu_busy_never_allocates_additional_frame_textures(self):
        self.gpu()
        self.render(static=False,signature=None)
        for unused in range(50):
            self.time+=.2
            self.render(static=False,signature=None)
        self.assertEqual(self.gpu_renders,1)
        self.assertEqual(self.state.stats['gpuSubmits'],1)

    def test_gpu_source_texture_is_retained_until_poll_prevents_name_reuse(self):
        self.gpu()
        self.render()
        meta=self.state.gpu_job[1]
        self.assertIsInstance(meta['sourceTexture'],GpuTexture)
        self.gpu_complete()
        self.assertNotIn('sourceTexture',meta)

    def test_gpu_copy_failure_keeps_bounded_native_diagnostic(self):
        native=self.gpu()
        self.render()
        native.state=4
        base_status=native.status
        native.status=lambda:dict(base_status(),error='destination alias')
        native.poll=lambda unused:(-1,native.sequence)
        self.state.gpu_pump()
        self.assertIsNone(self.state.error)
        self.assertTrue(self.state.gpu_recovering)
        message=self.state.gpu_recovery_detail
        self.assertEqual(message['diagnosticStage'],'gpu_copy')
        self.assertIn('destination alias',message['diagnosticDetail'])
        self.assertEqual(message['gpuNativeError'],'destination alias')
        self.assertLessEqual(len(message['diagnosticDetail']),1024)

    def test_gpu_presented_ack_uses_gpu_identity_and_real_draw(self):
        self.gpu()
        self.render();request=self.gpu_complete();unused,mark=self.render()
        self.assertEqual(self.state.outbox,[])
        self.state.frame_marks=[mark]
        self.state.did_draw()
        ack=self.state.outbox[-1]
        self.assertEqual(ack['type'],'gpu_present')
        self.assertEqual(ack['sourceToken'],request['sourceToken'])
        self.assertEqual(ack['fenceHandle'],9001)
        self.assertNotIn('sourceHash',ack)

    def test_gpu_reconfigure_closes_old_native_before_asking_helper(self):
        native=self.gpu()
        self.render()
        self.state.gpu_close(reconfigure=True)
        self.assertFalse(native.closed)
        self.assertIsNone(self.state.gpu_command)
        self.state.gpu_can_close=True # Wire thread finished its prior heartbeat.
        self.state.gpu_pump()
        self.assertTrue(native.closed)
        self.assertEqual(self.state.gpu_command['type'],'gpu_reconfigure')
        self.assertIsNone(self.state.native_descriptor)
        self.assertIsNone(self.state.gpu_job)

    def test_gpu_failure_releases_native_without_waiting_for_dead_wire_retirement(self):
        native=self.gpu()
        self.render()
        self.state.gpu_close(reconfigure=True)
        self.state.error='frame_protocol_failed'
        self.assertFalse(self.state.gpu_can_close)
        self.state.gpu_pump()
        self.assertTrue(native.closed)
        self.assertFalse(self.state.gpu_reconfiguring)
        self.assertIsNone(self.state.gpu_retirement)
        self.assertIsNone(self.state.gpu_command)
        self.assertIsNone(self.state.gpu_job)

    def test_gpu_response_identity_requires_typed_fence_and_token(self):
        self.gpu();self.render();request=self.gpu_complete()
        self.assertTrue(self.state.matches(request,dict(request)))
        self.assertFalse(self.state.matches(request,dict(request,fenceValue=1.0)))
        self.assertFalse(self.state.matches(request,dict(request,sourceToken='other')))

    def test_first_frame_marks_pending_for_atomic_presentation(self):
        original=Render()
        output,mark=self.render(original=original)
        self.assertIsNot(output,original)
        self.assertTrue(self.state.frame_waiting)
        self.assertTrue(any(isinstance(owner,self.namespace['_DlssPending']) for owner in output.render_of))
        self.assertIsNone(mark)
        self.assertIsNotNone(self.state.pending)
        self.assertEqual(self.state.stats['submitted'],1)

    def test_static_waiting_never_recaptures_or_resubmits(self):
        self.render()
        for unused in range(20):
            self.time+=.2
            self.render()
        self.assertEqual(self.captures,1)
        self.assertEqual(self.state.stats['submitted'],1)

    def test_late_static_result_adopts_automatically_and_no_more_readback(self):
        self.render()
        self.time+=7
        answer=self.complete()
        output,mark=self.render()
        self.assertIsNotNone(mark)
        self.assertEqual(mark['sequence'],answer['sequence'])
        for unused in range(100):
            self.time+=.1
            output,mark=self.render()
            self.assertIsNotNone(mark)
        self.assertEqual(self.captures,1)
        self.assertEqual(self.state.stats['submitted'],1)
        self.assertEqual(self.state.stats['captureBypassStatic'],101)

    def test_static_root_rebuild_uses_source_identity_not_temporary_render_identity(self):
        Image=type('Image',(),{'__module__':'renpy.display.im','visit':lambda self:[]})
        first,second=Image(),Image()
        first.filename=second.filename='art.png'
        old,new=Render(),Render()
        self.assertEqual(self.state.static_signature(old,first),self.state.static_signature(new,second))
        second.filename='next.png'
        self.assertNotEqual(self.state.static_signature(old,first),self.state.static_signature(new,second))

    def test_static_signature_change_cannot_show_prior_pixels(self):
        self.render();self.complete();self.render()
        self.raw=b'\x90'*len(self.raw)
        original=Render()
        output,mark=self.render(signature='changed',original=original)
        self.assertIsNot(output,original)
        self.assertTrue(self.state.frame_waiting)
        self.assertIsNone(mark)

    def test_old_scene_response_does_not_cover_new_scene(self):
        self.render();old=self.state.pending
        self.time+=.2;self.raw=b'\x33'*len(self.raw)
        self.render(key='scene-b')
        self.complete(old)
        output,mark=self.render(key='scene-b')
        self.assertIsNone(mark)

    def test_context_rejects_stale_result(self):
        self.render();old=self.state.pending
        self.state.reset_context()
        self.complete(old)
        self.render()
        self.assertEqual(self.state.stats['droppedStale'],1)
        self.assertEqual(self.state.cache_bytes,0)

    def test_busy_worker_admits_no_extra_capture_then_submits_current_pixels(self):
        self.render(static=False,signature=None)
        first=self.state.pending
        self.state.inflight=first[2]['identity'];self.state.pending=None
        for value in range(1,9):
            self.time+=.2;self.raw=bytes([value])*len(self.raw)
            self.render(static=False,signature=None)
        self.assertEqual(self.captures,1)
        self.assertEqual(self.state.stats['replacedPending'],0)
        self.assertIsNone(self.state.pending)
        self.assertEqual(self.state.inflight,first[2]['identity'])
        self.complete(first)
        self.time+=.2
        self.render(static=False,signature=None)
        self.assertEqual(self.captures,2)
        self.assertEqual(self.state.pending[1],self.raw)

    def test_revisited_static_request_reuses_its_inflight_capture(self):
        self.render(key='a')
        self.time+=.2;self.raw=b'\x11'*len(self.raw)
        self.render(key='b')
        self.time+=.2;self.raw=b'\x10\x20\x30\xff'*4096
        self.render(key='a')
        self.assertEqual(self.state.pending[2]['target'],'a')
        self.assertEqual(self.captures,1)
        self.complete()
        unused,mark=self.render(key='a')
        self.assertIsNotNone(mark)
        self.assertEqual(self.captures,1)

    def test_dynamic_result_remains_visible_between_sampling_ticks(self):
        self.render(static=False,signature=None);self.complete()
        self.time+=.08
        unused,mark=self.render(static=False,signature=None)
        self.assertIsNotNone(mark)
        self.time+=.15;self.raw=b'\x45'*len(self.raw)
        unused,mark=self.render(static=False,signature=None)
        self.assertIsNotNone(mark)
        self.assertIsNotNone(self.state.pending)

    def test_exact_looping_frame_refreshes_age_without_new_nr(self):
        self.render(static=False,signature=None);self.complete();self.render(static=False,signature=None)
        self.time+=3
        unused,mark=self.render(static=False,signature=None)
        self.assertIsNotNone(mark)
        self.assertEqual(self.state.stats['submitted'],1)
        self.assertLess(mark['ageMs'],1)

    def test_excessively_old_dynamic_result_is_discarded(self):
        self.render(static=False,signature=None);self.complete();self.time+=3
        unused,mark=self.render(static=False,signature=None)
        self.assertIsNone(mark)
        self.assertEqual(self.state.stats['droppedStale'],1)

    def test_pause_preserves_cached_result_and_resume_mode_is_not_pause(self):
        self.render();self.complete();unused,mark=self.render()
        self.state.update_control({'controlRevision':1,'displayPaused':True})
        unused,paused=self.render()
        self.assertIsNone(paused)
        self.assertTrue(self.state.cache)
        self.state.frame_marks=[];self.state.did_draw()
        self.assertTrue(self.state.outbox[-1]['displayPaused'])
        self.state.update_control({'controlRevision':2,'displayPaused':False})
        unused,mark=self.render()
        self.assertIsNotNone(mark)
        self.assertEqual(self.captures,1)
        self.state.frame_marks=[mark];self.state.did_draw()
        self.assertFalse(self.state.outbox[-1]['displayPaused'])

    def test_resume_does_not_acknowledge_enhancement_until_visible(self):
        self.state.update_control({'controlRevision':2,'displayPaused':False})
        self.state.frame_marks=[];self.state.did_draw()
        self.assertEqual([],self.state.outbox)
        self.assertEqual(0,self.state.applied_revision)
        self.render();self.complete();unused,mark=self.render()
        self.state.frame_marks=[mark];self.state.did_draw()
        self.assertTrue(self.state.outbox[-1]['enhancedVisible'])
        self.assertEqual(2,self.state.applied_revision)

    def test_draw_control_race_never_acknowledges_a_mode_not_drawn(self):
        self.render();self.complete();unused,mark=self.render()
        self.state.drawing=True
        self.state.frame_control=(0,False)
        self.state.frame_marks=[mark]
        self.state.update_control({'controlRevision':1,'displayPaused':True})
        self.state.did_draw()
        self.assertEqual(self.state.last_present['mode'],'enhanced')
        self.assertEqual(self.state.last_present['controlRevision'],0)
        self.assertFalse(self.state.outbox)
        self.assertEqual(self.state.applied_revision,0)

    def test_control_cache_invalidation_happens_before_render_and_only_when_needed(self):
        calls=[]
        layer=types.SimpleNamespace()
        self.state.layer_refs=[lambda:layer]
        self.renpy.display.render=types.SimpleNamespace(per_frame=False,invalidate=lambda value:calls.append((value,self.renpy.display.render.per_frame)))
        self.state.begin_frame()
        self.state.begin_frame()
        self.assertEqual(calls,[(layer,True)])
        self.state.update_control({'controlRevision':1,'displayPaused':True})
        self.state.begin_frame()
        self.assertEqual(len(calls),2)
        self.assertFalse(self.renpy.display.render.per_frame)
        self.assertEqual(self.state.frame_control,(1,True))

    def test_control_thread_never_mutates_target_dictionary(self):
        self.render()
        target=self.state.targets['scene-a']
        epoch=target['epoch']
        self.state.update_control({'controlRevision':1,'displayPaused':True})
        self.assertEqual(target['epoch'],epoch)
        self.state.sync_control_targets()
        self.assertGreater(target['epoch'],epoch)

    def test_transition_wait_holds_committed_scene_until_replacement_is_ready(self):
        previous=Render();self.state.commit_root(previous)
        self.renpy.game.interface.ongoing_transition=True
        pending,mark=self.render()
        self.assertIs(previous,self.state.commit_root(pending))
        self.complete()
        self.state.frame_waiting=False
        ready,mark=self.render()
        self.assertIsNotNone(mark)
        ready=self.state.register_render_marks(ready,[mark])
        self.assertIs(ready,self.state.commit_root(ready))
        self.assertFalse(self.state.presentation_waiting)

    def test_cached_output_keeps_focus_dependency_without_drawing_raw_source(self):
        original=Render()
        self.render(original=original);self.complete()
        output,mark=self.render(original=original)
        self.assertEqual(output.dependencies,[(original,True)])
        self.assertEqual(len(output.children),1)
        self.assertIsNot(output.children[0][0],original)

    def test_cache_is_bounded(self):
        self.state.cache_limit=4
        for value in range(140):
            self.time+=.2;self.raw=bytes([value])*len(self.raw)
            self.render(key=str(value));self.complete();self.render(key=str(value))
        self.assertLessEqual(len(self.state.cache),4)
        self.assertLessEqual(len(self.state.targets),128)
        self.assertLessEqual(self.state.cache_bytes,self.state.cache_budget)

    def test_controls_are_typed_and_last_revision_wins(self):
        self.assertFalse(self.state.update_control({'controlRevision':True,'displayPaused':False}))
        self.assertFalse(self.state.update_control({'controlRevision':3,'displayPaused':1}))
        self.assertTrue(self.state.update_control({'controlRevision':0,'displayPaused':True}))
        self.assertTrue(self.state.update_control({'controlRevision':7,'displayPaused':False}))
        self.assertFalse(self.state.update_control({'controlRevision':6,'displayPaused':True}))

    def test_failure_and_stop_release_or_disable_enhancement(self):
        self.render();self.complete();self.render()
        self.state.fail('frame_capture_failed')
        original=Render()
        output,mark=self.render(original=original)
        self.assertIs(output,original)
        self.assertIsNone(mark)
        self.state.stop()
        self.assertFalse(self.state.cache)
        self.assertEqual(self.state.cache_bytes,0)

    def test_movies_are_never_classified_static(self):
        Movie=type('Movie',(),{'__module__':'renpy.display.video','visit':lambda self:[]})
        supported,static=self.state.inspect_scene(Movie())
        self.assertTrue(supported)
        self.assertFalse(static)

    def test_real_atl_class_is_dynamic_until_done(self):
        Image=type('Image',(),{'__module__':'renpy.display.im','visit':lambda self:[]})
        ATL=type('ATLTransform',(),{'__module__':'renpy.display.transform','visit':lambda self:[Image()],
            'atl':object(),'done':False,'state':types.SimpleNamespace()})
        item=ATL()
        self.assertEqual(self.state.inspect_scene(item),(True,False))
        item.done=True
        self.assertEqual(self.state.inspect_scene(item),(True,True))

    def test_unknown_mixed_ui_scene_is_native(self):
        Text=type('Text',(),{'__module__':'renpy.text.text','visit':lambda self:[]})
        self.assertEqual(self.state.inspect_scene(Text()),(False,False))

if __name__=='__main__':unittest.main()
