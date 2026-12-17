"""Fast-forward exit must seed a complete native frame before atomic waiting."""
from media_scope_fixture import media_fixture_source
import unittest
import textwrap
import types
import test_dlss5_legacy_layers as layers
import test_dlss5_presentation as presentation
import test_dlss5_video_handoff as video


class SkipResumeTests(unittest.TestCase):
    def setUp(self):
        fixture = layers.NativeLayerScopeTests()
        fixture.setUp()
        self.ns, self.session, self.renpy = fixture.ns, fixture.session, fixture.renpy
        self.mode = self.ns['_DlssSceneLayer'].composition_mode
        self.session.menu_context = lambda: False

    def skip(self, enabled):
        self.renpy.config.skipping = enabled
        self.session.sync_navigation()

    def native(self):
        root = presentation.Render()
        root.blit(object(), (0, 0), focus=True)
        return root

    def pending(self):
        root = presentation.Render()
        root.render_of.append(self.ns['_DlssPending'](['stop-scene.png']))
        return root

    def test_first_visible_frame_after_skip_is_native_not_an_empty_placeholder(self):
        self.skip(True)
        self.session.commit_root(self.native())
        self.skip(False)
        # This is the mode used BEFORE images/video render into the first root.
        self.assertEqual('raw', self.mode()[0])
        self.assertTrue(getattr(self.session, 'navigation_resume_pending', False))
        native = self.native()
        self.assertIs(native, self.session.commit_root(native))
        self.assertIs(native, self.session.committed_root)
        self.assertTrue(native.children)
        self.assertFalse(self.session.navigation_resume_pending)
        self.assertFalse(self.session.presentation_waiting)
        self.assertTrue(self.session.redraw_needed)
        self.assertEqual('assets', self.mode()[0])
        self.assertIs(native, self.session.commit_root(self.pending()))
        self.assertTrue(self.session.presentation_waiting)
        self.assertTrue(self.session.committed_root.children)

    def test_ready_stop_scene_replaces_complete_seed_atomically(self):
        self.skip(True); self.skip(False)
        seed = self.native(); self.session.commit_root(seed)
        self.session.commit_root(self.pending())
        self.session.frame_waiting = False
        replacement = self.native()
        self.assertIs(replacement, self.session.commit_root(replacement))
        self.assertIs(replacement, self.session.committed_root)
        self.assertFalse(self.session.presentation_waiting)
        self.assertIsNone(self.session.scene_wait_started)

    def test_focus_only_render_does_not_consume_resume_seed(self):
        self.skip(True); self.skip(False)
        self.session.drawing = False
        self.session.commit_root(self.native())
        self.assertTrue(getattr(self.session, 'navigation_resume_pending', False))
        self.session.drawing = True
        seed = self.native()
        self.session.commit_root(seed)
        self.assertFalse(self.session.navigation_resume_pending)
        self.assertIs(seed, self.session.committed_root)

    def test_repeated_skip_cancels_old_work_and_seeds_only_latest_stop(self):
        self.skip(True); self.skip(False)
        self.session.pending, self.session.completed = object(), object()
        generation = self.session.context_generation
        self.skip(True)
        self.assertFalse(getattr(self.session, 'navigation_resume_pending', False))
        self.assertIsNone(self.session.pending)
        self.assertIsNone(self.session.completed)
        self.assertGreater(self.session.context_generation, generation)
        self.skip(False)
        self.assertTrue(getattr(self.session, 'navigation_resume_pending', False))
        seed = self.native(); self.session.commit_root(seed)
        self.assertIs(seed, self.session.committed_root)
        self.assertEqual(1, self.session.stats['navigationResumeFrames'])

    def test_native_seed_does_not_claim_enhancement_or_block_inputs(self):
        self.skip(True); self.skip(False)
        self.session.frame_marks = [{'assetPath': 'obsolete.png'}]
        self.session.frame_waiting = True
        root = self.native(); self.session.commit_root(root)
        self.assertEqual([], self.session.frame_marks)
        self.assertFalse(self.session.frame_waiting)
        self.assertFalse(self.session.presentation_waiting)
        self.session.presentation_waiting = True
        self.session.commit_root(self.pending())
        self.assertTrue(self.session.presentation_waiting)

    def test_context_loss_discards_seed_and_flag_before_native_collection(self):
        self.skip(True); self.skip(False)
        self.session.reset_context(discard_textures=True)
        self.assertFalse(getattr(self.session, 'navigation_resume_pending', False))
        self.assertIsNone(self.session.committed_root)
        self.assertEqual('assets', self.mode()[0])

    def test_seed_respects_choice_and_pause_without_waiting(self):
        for paused, menu in ((True, False), (False, True)):
            with self.subTest(paused=paused, menu=menu):
                self.skip(True); self.skip(False)
                self.session.desired_paused = paused
                self.session.menu_realtime = menu
                self.session.commit_root(self.native())
                self.assertFalse(self.session.navigation_resume_pending)
                self.assertFalse(self.session.presentation_waiting)
                self.session.desired_paused = self.session.menu_realtime = False

    def test_image_hook_preserves_current_pixels_and_observes_current_asset(self):
        source = media_fixture_source(presentation.ROOT/'dlss5.rpy')
        hook = '            def _f_image_render(' + source.split('            def _f_image_render(', 1)[1].split(
            '            renpy.display.im.Image.render=', 1)[0]
        original = self.native()
        image = object()
        self.ns['_f_image_original'] = lambda *args: original
        exec(compile(textwrap.dedent(hook), 'production image hook', 'exec'), self.ns)
        self.session.image_identity = lambda owner: 'actual-stop.png'
        self.session.media_image = lambda *args: True
        self.session.media_layer = types.SimpleNamespace(layer='master')
        reads = []
        self.session.asset_entry = lambda path: reads.append(path)
        self.skip(True); self.skip(False)
        result = self.ns['_f_image_render'](image, 1280, 720, 0, 0)
        self.assertIs(original, result.children[0][0])
        self.assertFalse(reads)  # Even warm caches cannot mix lighting into this seed.
        self.session.commit_root(result)
        self.assertIn('actual-stop.png', self.session.active_assets)
        self.assertIn(('master', 'actual-stop.png'), self.session.media_seen)
        self.assertFalse(self.session.frame_marks)
        self.session.asset_composition = True
        self.renpy.redraw = lambda *args: None
        self.session.frame_waiting = False
        waiting = self.ns['_f_image_render'](image, 1280, 720, 0, 0)
        self.assertIs(original,waiting.children[0][0])
        self.assertIs(result, self.session.commit_root(waiting))
        enhanced = self.native()
        self.session.asset_entry = lambda path: {'answer': {'sequence': 1}}
        self.session.render_entry = lambda *args: enhanced
        self.session.frame_waiting = False
        ready = self.ns['_f_image_render'](image, 1280, 720, 0, 0)
        self.assertIn(original, ready.dependencies)
        self.assertIs(ready, self.session.commit_root(ready))
        self.assertEqual('actual-stop.png', self.session.frame_marks[0]['assetPath'])


class VideoSkipResumeTests(unittest.TestCase):
    def setUp(self):
        self.fixture = video.VideoHandoffTests()
        self.fixture.setUp()

    def test_video_first_stop_frame_is_native_and_then_resumes_enhancement(self):
        fixture = self.fixture
        self.assertEqual('enhanced', fixture.ready().tag)
        fixture.session.navigation_resume_pending = True
        fixture.player.begin_frame()
        self.assertFalse(fixture.player.states)
        self.assertEqual('current-stop', fixture.frame(tag='current-stop').tag)
        self.assertIsNone(fixture.job)
        fixture.session.navigation_resume_pending = False
        fixture.time += .1
        self.assertEqual('current-stop', fixture.frame(tag='current-stop').tag)
        self.assertIsNotNone(fixture.job)
        fixture.complete('new-stop-enhanced')
        self.assertEqual('new-stop-enhanced', fixture.frame(new=False).tag)

    def test_fullscreen_seed_and_late_video_result_cannot_show_pre_skip_frame(self):
        fixture = self.fixture
        fixture.ready(); fixture.time += .1; fixture.frame()
        late = fixture.job
        fixture.job = None
        fixture.session.navigation_resume_pending = True
        current = video.Render(tag='fullscreen-stop')
        result, marks, waiting, handled = fixture.player.render('movie', fixture.playing, current, fullscreen=True)
        self.assertIs(current, result)
        self.assertEqual([], marks)
        self.assertFalse(waiting)
        self.assertTrue(handled)
        late[1]({'tag': 'obsolete', 'cost': 1, 'answer': {}}, None)
        self.assertFalse(fixture.player.states)
        self.assertIs(current, fixture.player.render('movie', fixture.playing, current, fullscreen=True)[0])


if __name__ == '__main__':
    unittest.main()
