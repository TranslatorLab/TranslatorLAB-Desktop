"""Presentation failure and input contracts using the production bridge bodies."""
from media_scope_fixture import media_fixture_source
import textwrap
import types
import unittest
import json
from pathlib import Path
from unittest.mock import mock_open, patch

ROOT = Path(__file__).resolve().parents[2] / 'bridge/renpy8'

class Render:
    def __init__(self, width=1280, height=720):
        self.width, self.height = width, height
        self.render_of, self.children, self.dependencies = [], [], []
        self.killed = False
        self.cache_killed = False
    def kill_cache(self):
        # Ren'Py 7.3 retains children/pixels after dropping owner metadata.
        self.cache_killed = True
        self.render_of = None
    def blit(self, child, pos, focus=False): self.children.append((child, *pos))
    def depends_on(self, child, focus=False): self.dependencies.append(child)

class PresentationTests(unittest.TestCase):
    def setUp(self):
        self.clock, self.choice = 1.0, None
        self.waiting = []
        self.renpy = types.SimpleNamespace(Render=Render, Displayable=object,
            context=lambda: types.SimpleNamespace(_menu=False, _main_menu=False),
            get_screen=lambda name: self.choice, config=types.SimpleNamespace(skipping=False),
            display=types.SimpleNamespace(render=types.SimpleNamespace(per_frame=False, invalidate=lambda d:None),
                controller=types.SimpleNamespace(event=lambda ev:ev),
                behavior=types.SimpleNamespace(map_event=lambda ev,name:ev==name,
                    map_keyup=lambda ev,name:ev=='keyup_'+name)))
        ns={'renpy':self.renpy}
        body=textwrap.dedent(media_fixture_source(ROOT/'dlss5_compat.rpy').split('init 998 python hide:\n')[1])
        exec(compile(body,'compat','exec'),ns)
        self.compat=self.renpy._en_cn_dlss5_compat
        self.compat.set_presentation_waiting=lambda value:self.waiting.append(value)
        body=textwrap.dedent(media_fixture_source(ROOT/'dlss5.rpy').split('init 999 python hide:\n')[1].split('    class _DlssSceneLayer(')[0])
        exec(compile(body,'scene','exec'),ns)
        ns['_DlssSceneLayer']=type('Layer',(),{})
        self.ns=ns
        self.session=ns['_DlssSceneSession'](1,'x'*32,'unused')
        self.session.now=lambda:self.clock
        self.session.connected=True

    def pending(self):
        result=Render();result.render_of.append(self.ns['_DlssPending'](['art.png']))
        return result

    def read_plan(self, value, bom=False):
        class CoreUtf8Only(bytes):
            def decode(self, encoding='utf-8', errors='strict'):
                if encoding.replace('_','-').lower()=='utf-8-sig':
                    raise LookupError('unknown encoding: utf-8-sig')
                return super().decode(encoding, errors)
        raw=json.dumps(value).encode('utf-8')
        if bom: raw=b'\xef\xbb\xbf'+raw
        stream=mock_open()
        stream.return_value.read.return_value=CoreUtf8Only(raw)
        with patch.dict(self.ns, open=stream): return self.session.read_control()

    def plan(self, revision=0, paused=False):
        return dict(protocolVersion=2,revision=revision,generation=1,anchorId='next-line',paused=False,
            controlRevision=revision,displayPaused=paused,
            media=[dict(kind='image',path='images/next.jpg',position=1)])

    def test_minimal_engine_codec_loads_route_and_pause_resume_controls(self):
        predicted=[]
        self.renpy.start_predict=lambda *paths:predicted.extend(paths)
        self.renpy.stop_predict=lambda *paths:None
        self.assertTrue(self.read_plan(self.plan()))
        self.session.sync_plan()
        self.assertEqual(['images/next.jpg'],self.session.route_images)
        self.assertEqual(['images/next.jpg'],predicted)
        for revision,paused in ((1,True),(2,False)):
            self.assertTrue(self.read_plan(self.plan(revision,paused)))
            self.assertEqual(revision,self.session.control_revision)
            self.assertEqual(paused,self.session.desired_paused)
        self.assertTrue(self.session.control_seen)
        self.assertIsNone(self.session.control_read_error)

    def test_optional_utf8_bom_and_old_display_revision(self):
        self.assertTrue(self.read_plan(self.plan(2,True),bom=True))
        self.assertTrue(self.read_plan(self.plan(1,False)))
        self.assertEqual(2,self.session.control_revision)
        self.assertTrue(self.session.desired_paused)
        self.assertEqual(2,self.session.plan_identity[1])

    def test_bad_plan_is_diagnosed_without_erasing_state_and_can_recover(self):
        events=[]
        self.renpy.log=events.append
        self.assertTrue(self.read_plan(self.plan(1,True)))
        for unused in range(3): self.assertFalse(self.read_plan(dict(protocolVersion=2)))
        self.assertEqual(1,len(events))
        self.assertEqual(3,self.session.stats['controlReadFailures'])
        self.assertTrue(self.session.desired_paused)
        self.assertIsNotNone(self.session.control_read_error)
        self.assertTrue(self.read_plan(self.plan(2,False)))
        self.assertFalse(self.session.desired_paused)
        self.assertIsNone(self.session.control_read_error)

    def test_native_one_shot_timer_and_hover_survive_scene_wait(self):
        self.session.presentation_waiting=True
        self.compat.install_input_gate(self.session)
        for event in ('TIMEEVENT','MOUSEMOTION','WINDOWEVENT','keyup_skip','skip','game_menu','quit'):
            self.assertEqual(event,self.renpy.display.controller.event(event))
        self.assertIsNone(self.renpy.display.controller.event('dismiss'))
        self.assertIsNone(self.renpy.display.controller.event('button_select'))

    def test_standard_story_choice_is_interactive_without_menu_context_flag(self):
        self.choice=object()
        self.assertTrue(self.session.menu_context())
        self.session.menu_realtime=True
        self.session.presentation_waiting=True
        self.compat.install_input_gate(self.session)
        self.assertEqual('button_select',self.renpy.display.controller.event('button_select'))
        root=self.pending()
        self.assertIs(root,self.session.commit_root(root))
        self.assertFalse(self.session.presentation_waiting)

    def test_cold_choice_background_promotes_together_once_without_changing_buttons(self):
        self.choice=object()
        session=self.session
        session.sync_navigation()
        keys=[('master','bus.png'),('master','passenger.png'),('screens','button.png')]
        session.media_choices=dict.fromkeys(keys,False)
        session.media_seen=set(keys)
        session.active_assets={path for layer,path in keys}
        ready={'bus.png','button.png'}
        session.asset_entry=lambda path: object() if path in ready else None
        invalidated=[]
        session.invalidate_image=invalidated.append
        session.promote_story_art()
        self.assertEqual([],invalidated)
        self.assertFalse(session.presentation_waiting)
        ready.add('passenger.png')
        session.promote_story_art()
        session.promote_story_art()
        self.assertCountEqual(['bus.png','passenger.png'],invalidated)
        self.assertEqual([True,True,False],[session.media_choices[key] for key in keys])
        self.assertFalse(session.presentation_waiting)
        self.assertFalse(session.frame_marks)  # only a real draw can produce evidence

    def test_choice_overflow_and_disabled_art_do_not_block_the_admitted_batch(self):
        self.choice=object()
        session=self.session
        session.sync_navigation()
        capacity=session.asset_capacity()
        paths=['scene-%02d.png'%n for n in range(capacity+1)]
        root=Render()
        root.render_of.append(self.ns['_DlssObserved'](paths,'master'))
        session.media_choices={('master',path):False for path in paths}
        ready=set()
        session.asset_entry=lambda path: object() if path in ready else None
        changes=[]
        session.invalidate_image=changes.append
        self.assertIs(root,session.commit_root(root))
        self.assertEqual(set(paths[:capacity]),session.active_assets)
        session.assets[paths[0]]={'disabled':True}
        for path in paths[1:capacity-1]:
            ready.add(path)
            session.promote_story_art()
            self.assertEqual([],changes)
        ready.add(paths[capacity-1])
        for _ in range(20): session.promote_story_art()
        self.assertCountEqual(paths[1:capacity],changes)
        self.assertFalse(session.media_choices[('master',paths[0])])
        self.assertFalse(session.media_choices[('master',paths[-1])])
        self.assertFalse(session.presentation_waiting)
        self.assertFalse(session.frame_marks)

    def test_old_choice_ready_at_route_change_cannot_replace_new_scene(self):
        self.choice=object()
        session=self.session
        session.sync_navigation()
        previous=Render()
        previous.render_of.append(self.ns['_DlssObserved'](['old.png'],'master'))
        session.media_choices={('master','old.png'):False}
        session.commit_root(previous)
        session.asset_entry=lambda path: object() if path=='old.png' else None
        session.promote_story_art()
        session.active_assets=set()
        session.media_seen=set()
        current=Render()
        current.render_of.append(self.ns['_DlssObserved'](['new.png'],'master'))
        session.media_choices[('master','new.png')]=False
        self.assertIs(current,session.commit_root(current))
        session.promote_story_art()
        self.assertEqual({('master','new.png'):False},session.media_choices)
        self.assertFalse(session.frame_marks)
        self.assertIs(current,session.committed_root)

    def test_menu_slide_offscreen_choice_and_paused_frame_keep_their_appearance(self):
        self.choice=object()
        session=self.session
        session.menu_realtime=True
        session.asset_entry=lambda path: object()
        session.invalidate_image=lambda path: self.fail('unexpected change')
        key=('master','slide.png')
        session.media_choices={key:False}
        session.active_assets={'slide.png'}
        session.promote_story_art()  # no longer visible
        session.media_seen={key}
        for attr in ('desired_paused','navigation_passthrough','navigation_resume_pending','gpu_recovering','stopped'):
            setattr(session,attr,True)
            session.promote_story_art()
            setattr(session,attr,False)
        for context in (dict(_main_menu=True),dict(_menu=True)):
            self.renpy.context=lambda:types.SimpleNamespace(**context)
            session.promote_story_art()
        self.assertFalse(session.media_choices[key])

    def test_successful_scene_replaces_held_scene_and_resets_deadline(self):
        first=Render();self.session.commit_root(first)
        self.assertIs(first,self.session.commit_root(self.pending()))
        self.clock+=1
        self.session.frame_waiting=False
        second=Render();self.assertIs(second,self.session.commit_root(second))
        self.assertIsNone(self.session.scene_wait_started)

    def assert_recovers(self):
        self.assertIsNone(self.session.error)
        self.assertFalse(self.session.presentation_waiting)
        self.assertFalse(self.waiting[-1])
        self.assertFalse(self.session.outbox)
        self.session.frame_waiting=False
        self.session.active_assets.clear()
        ready=Render()
        proof=dict(assetPath="next.png",sequence=17)
        ready.render_of.append(self.ns["_DlssProof"]([proof]))
        self.assertIs(ready,self.session.commit_root(ready))
        self.assertEqual([proof],self.session.committed_marks)
        self.assertFalse(self.session.native_pending)
        self.session.active_assets.clear()
        self.assertIs(ready,self.session.commit_root(self.pending()))
        self.assertTrue(self.session.presentation_waiting)

    def test_late_result_releases_input_once_and_next_scene_can_enhance(self):
        first=Render()
        self.session.commit_root(first)
        self.assertIs(first,self.session.commit_root(self.pending()))
        self.clock+=self.session.max_scene_wait+.01
        for unused in range(20):
            current=self.pending()
            self.assertIs(current,self.session.commit_root(current))
            self.assertFalse(self.session.presentation_waiting)
            self.clock+=1
        self.assertEqual(1,self.session.stats['sceneTimeouts'])
        self.assert_recovers()

    def test_engine_discarded_root_is_never_reused_as_a_blank_frame(self):
        first=Render();self.session.commit_root(first);first.killed=True
        current=self.pending()
        self.assertIs(current,self.session.commit_root(current))
        self.assertEqual(1,self.session.stats['retiredRoots'])
        self.assert_recovers()

    def test_cold_pending_frame_has_real_pixels_without_false_proof(self):
        original=Render()
        current=self.session.mark_waiting(original,['art.png'])
        self.assertIs(original,current.children[0][0])
        self.assertFalse(original.render_of)
        self.assertIs(current,self.session.commit_root(current))
        self.assertFalse(self.session.frame_marks)
        self.assert_recovers()

    def test_cached_overflow_stays_bounded_and_later_admits_extra_art(self):
        self.session.cache_limit=1
        self.session.commit_root(Render())
        self.session.asset_entry=lambda path: {} if path=='z.png' else None
        current=self.session.mark_waiting(Render(),['a.png','z.png'])
        for unused in range(5):
            self.session.active_assets.clear()
            self.session.frame_waiting=False
            self.assertIs(current,self.session.commit_root(current))
            self.assertEqual({'z.png'},self.session.active_assets)
            self.assertFalse(self.session.presentation_waiting)
        self.assertEqual(5,self.session.stats['overflowFrames'])
        self.session.active_assets.clear()
        next_root=self.session.mark_waiting(Render(),['a.png'])
        self.assertIs(next_root,self.session.commit_root(next_root))
        self.assertEqual({'a.png'},self.session.active_assets)
        self.assert_recovers()

    def test_bad_image_does_not_abort_preparation_of_next_image(self):
        self.renpy.config.screen_width,self.renpy.config.screen_height=1280,720
        self.session.transport='cpu'
        self.session.asset_canvas=lambda original:(original,(1280,720))
        calls=[]
        self.session.capture_cpu_scene=lambda canvas,target,key,*args:calls.append(key) or True
        for path in ('a.png','b.png','c.png'):
            self.session.asset_record(path,path)
            self.session.active_assets.add(path)
        def prepare(image,*args):
            if image=='a.png': raise ValueError('invalid art')
            return Render(20000,1000) if image=='b.png' else Render()
        self.ns['_f_image_original']=prepare
        self.session.prefetch_step()
        self.assertEqual([('asset','c.png')],calls)
        self.assertEqual(2,self.session.stats['skippedImages'])
        self.assertIsNone(self.session.error)
        self.assertFalse(self.session.capturing)

    def test_native_memory_reset_retires_held_frame_before_engine_collection(self):
        first=Render();self.session.commit_root(first)
        old_generation=self.session.context_generation
        observed=[]
        self.renpy.display.render.free_memory=lambda:observed.append(self.session.committed_root)
        self.compat.install_render_reset(self.session)
        self.renpy.display.render.free_memory()
        self.assertEqual([None],observed)
        self.assertGreater(self.session.context_generation,old_generation)
        self.assertIsNone(self.session.error)

    def test_cache_retired_root_and_child_still_expose_live_descendant_marks(self):
        root, retired, art = Render(), Render(), Render()
        mark = dict(assetPath='art.png', mediaLayer='master')
        art = self.session.register_render_marks(art, [mark])
        root.blit(retired, (0, 0)); retired.blit(art, (0, 0))
        retired.blit(types.SimpleNamespace(render_of=None, children=None), (0, 0))
        root.kill_cache(); retired.kill_cache()
        self.session.collect_marks(root)
        self.assertEqual([mark], self.session.frame_marks)
        self.assertIn('art.png', self.session.active_assets)
        self.assertIn(('master', 'art.png'), self.session.media_seen)
        self.assertIsNone(root.render_of)
        self.assertIsNone(retired.render_of)

    def test_cache_retired_root_does_not_reuse_an_outdated_mark_snapshot(self):
        root = self.session.register_render_marks(Render(), [dict(assetPath='old.png')])
        self.session.collect_marks(root)
        root.kill_cache()
        self.session.frame_waiting = False
        root.blit(self.pending(), (0, 0))
        self.session.collect_marks(root)
        self.assertEqual([], self.session.frame_marks)
        self.assertTrue(self.session.frame_waiting)

    def test_marker_write_wraps_retired_render_without_resurrecting_cache(self):
        for waiting in (False, True):
            with self.subTest(waiting=waiting):
                retired = Render(); retired.kill_cache()
                result = (self.session.mark_waiting(retired, ['art.png']) if waiting else
                    self.session.register_render_marks(retired, [dict(assetPath='art.png')]))
                self.assertIsNot(result, retired)
                self.assertIs(result.children[0][0], retired)
                self.assertIsNone(retired.render_of)
                self.assertTrue(retired.cache_killed)
                self.assertFalse(result.cache_killed)
                self.session.collect_marks(result)
                self.assertIn('art.png', self.session.active_assets)

    def test_retired_nodes_in_native_menu_and_paused_mode_do_not_crash(self):
        for paused in (False, True):
            self.session.desired_paused = paused
            self.session.menu_realtime = True
            self.session.frame_waiting = False
            root = Render(); root.kill_cache()
            root.blit(types.SimpleNamespace(render_of=None), (0, 0))
            self.assertIs(root, self.session.commit_root(root))
            self.assertIsNone(self.session.error)
            self.assertFalse(self.session.presentation_waiting)

if __name__=='__main__': unittest.main()
