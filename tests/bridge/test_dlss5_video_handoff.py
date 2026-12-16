"""Real bridge scheduling with a delayed worker; never starts a user game."""
from media_scope_fixture import media_fixture_source
import textwrap, types, unittest
from pathlib import Path

SOURCE=Path(__file__).resolve().parents[2]/'bridge/renpy8/dlss5_video.rpy'
class Render:
    def __init__(self,width=1280,height=720,tag='empty'):
        self.width,self.height,self.tag=width,height,tag
    def depends_on(self,*args,**kwargs): pass

class VideoHandoffTests(unittest.TestCase):
    def setUp(self):
        self.time=1.0; self.position=0.0; self.epoch='a'; self.playing='a.webm'; self.job=None
        self.channel=types.SimpleNamespace(queue=[],loop=['a.webm'],wait_stop=False,get_pos=lambda:self.position)
        self.renpy=types.SimpleNamespace(Render=Render,redraw=lambda *a:None,
            audio=types.SimpleNamespace(audio=types.SimpleNamespace(get_channel=lambda c:self.channel),
                music=types.SimpleNamespace(get_playing=lambda **kwargs:self.playing,
                    get_pos=lambda **kwargs:self.position)))
        self.session=types.SimpleNamespace(control_revision=0,stats={},now=lambda:self.time,targets={},
            external_lease=None,retry_external=None,error=None,stopped=False,desired_paused=False,gpu_recovering=False,
            navigation_passthrough=False,active_assets=set(),connected=True,transport='gpu',interval=.05,max_result_age=2,
            channel_epoch=lambda c:self.epoch,idle_slot=lambda:self.job is None,
            asset_canvas=lambda frame:(frame,(frame.width,frame.height)),
            render_entry=lambda entry,w,h:Render(w,h,entry['tag']),register_render_marks=lambda picture,marks:picture)
        self.session.submit_external_render=self.submit
        ns={'renpy':self.renpy}
        exec(compile(textwrap.dedent(media_fixture_source(SOURCE).split('init 997 python hide:\n')[1]),str(SOURCE),'exec'),ns)
        self.player=ns['_DlssVideoBuffer'](self.session)
        self.player.tracks_decoded=True
        self.owner=types.SimpleNamespace(group=None)

    def submit(self,frame,key,metadata,callback):
        self.job=(metadata,callback)
        return True

    def frame(self,channel='movie',new=True,tag='source',size=(1280,720)):
        if new:
            revision=self.player.revisions.get(channel,0)+1
            self.player.revisions[channel]=revision
            self.player.decoded[channel]=(revision,self.playing,self.epoch,True)
        return self.player.render(channel,self.playing,Render(*size,tag=tag),self.owner)[0]

    def complete(self,tag='enhanced'):
        metadata,callback=self.job; self.job=None
        callback({'tag':tag,'cost':1280*720*4,'answer':{'width':1280,'height':720}},None)
        return metadata

    def ready(self):
        self.frame(); self.time+=.06; self.complete(); self.position=.2
        return self.frame(new=False)

    def test_cold_start_uses_native_frame_instead_of_inventing_blank(self):
        self.assertEqual(self.frame().tag,'source')

    def test_playback_clock_uses_public_seconds_for_both_engine_units(self):
        for internal_scale in (1000.0, 1.0):
            with self.subTest(internal_scale=internal_scale):
                self.player.reset()
                self.channel.get_pos=lambda:self.position*internal_scale
                self.renpy.audio.music.get_pos=lambda **kw:self.channel.get_pos()/internal_scale
                ids=[]
                for index in range(5):
                    self.time+=.1
                    self.position=.1*(index+1)
                    self.frame()
                    metadata=self.complete()
                    ids.append(metadata['temporalKey'])
                    self.assertAlmostEqual(self.position,metadata['sampleTime'])
                    self.assertEqual(index==0,metadata['temporalReset'])
                self.assertEqual(1,len(set(ids)))

    def test_unavailable_or_invalid_public_clock_is_not_a_seek(self):
        for value in (None,-1,float('nan'),float('inf')):
            self.renpy.audio.music.get_pos=lambda **kw:value
            self.assertIsNone(self.player._position('movie'))

    def test_polling_between_native_video_ticks_does_not_consume_future_frames(self):
        ready=[False]
        self.channel.video_ready=lambda:ready[0]
        calls=[]
        texture=object()
        native=types.SimpleNamespace(Movie=type('Movie',(),{'render':lambda *a:None}),
            texture={'movie':texture},get_movie_texture=lambda *a,**kw:(calls.append(a) or (texture,True)))
        self.renpy.display=types.SimpleNamespace(video=native)
        self.player.install()
        for unused in range(20):
            self.assertEqual((texture,False),native.get_movie_texture('movie'))
        self.assertFalse(calls)
        self.assertNotIn('movie',self.player.revisions)
        ready[0]=True
        self.assertEqual((texture,True),native.get_movie_texture('movie'))
        self.assertEqual(1,len(calls))
        self.assertEqual(1,self.player.revisions['movie'])

    def test_same_clip_wrap_retains_completed_frame_until_new_result(self):
        self.ready(); self.position=1.9; self.time+=.05; self.frame(new=False)
        self.position=0.0; self.time+=.05
        self.assertEqual(self.frame().tag,'enhanced')
        self.assertTrue(self.job[0]['temporalReset'])
        self.complete('loop-first')
        self.assertEqual(self.frame(new=False).tag,'loop-first')

    def test_queued_segment_switch_retains_pixels_but_retires_job_identity(self):
        self.ready(); self.time+=.05; self.frame()
        late=self.job; self.job=None; self.playing='b.webm'; self.position=0
        self.assertEqual(self.frame().tag,'enhanced')
        late[1]({'tag':'stale','cost':1,'answer':{}},None)
        self.assertEqual(self.frame(new=False).tag,'enhanced')
        self.complete('segment-b')
        self.assertEqual(self.frame(new=False).tag,'segment-b')

    def test_decoder_gap_cannot_renew_hold_forever_and_stop_is_immediate(self):
        self.ready(); self.playing=None; self.time+=.05
        self.assertEqual(self.frame(new=False,size=(0,0)).tag,'enhanced')
        self.time+=.31
        self.assertEqual(self.frame(new=False,size=(0,0)).tag,'source')
        self.playing='a.webm'; self.time+=1; self.ready()
        self.playing=None; self.channel.loop=[]; self.channel.queue=[]
        self.assertEqual(self.frame(new=False).tag,'source')
        self.assertFalse(self.player.states)

    def test_no_new_decoded_frame_after_wrap_is_not_submitted_as_loop_head(self):
        self.ready(); self.time+=.1; self.position=2; self.frame(new=False)
        self.position=0; self.time+=.05
        self.assertEqual(self.frame(new=False).tag,'enhanced')
        self.assertIsNone(self.job)
        self.frame(new=True); self.assertIsNotNone(self.job)

    def test_start_image_without_decoded_video_is_not_enhanced_as_video(self):
        self.frame(new=False,tag='start-image')
        self.assertIsNone(self.job)

    def test_resolution_change_does_not_stretch_previous_clip(self):
        self.ready(); self.playing='b.webm'; self.time+=.05
        self.assertEqual(self.frame(size=(640,360)).tag,'source')

    def test_explicit_group_can_handoff_channels_but_unrelated_movie_cannot(self):
        self.owner.group='sequence'; self.ready(); self.playing='b.webm'; self.time+=.05
        self.assertEqual(self.frame(channel='other').tag,'enhanced')
        self.owner.group='unrelated'
        self.assertEqual(self.frame(channel='third').tag,'source')

    def test_pause_and_skip_release_all_held_frames(self):
        self.ready(); self.session.navigation_passthrough=True
        self.assertEqual(self.frame().tag,'source'); self.assertFalse(self.player.states)

    def test_real_black_decoded_frame_is_preserved(self):
        self.ready(); self.time+=.1; self.frame(tag='real-black')
        self.complete('real-black')
        self.assertEqual(self.frame(new=False).tag,'real-black')

    def test_slow_new_segment_falls_back_without_inventing_blank(self):
        self.ready(); self.playing='b.webm'; self.time+=.05; self.frame()
        self.time+=.31
        self.assertEqual(self.frame(new=False).tag,'source')
        self.assertIn('movie',self.player.bypass)

    def test_old_playback_result_does_not_admit_old_first_frame(self):
        self.ready(); self.playing='b.webm'; self.time+=.05
        self.assertEqual(self.frame(new=False).tag,'enhanced'); self.assertIsNone(self.job)

if __name__=='__main__': unittest.main()
