"""Cache invalidation must never retire a parent under native render()."""
import gc
import types
import unittest
import weakref
import test_dlss5_legacy_layers as layers


class Box:
    def visit(self): return []


class RenderLifetimeTests(unittest.TestCase):
    def setUp(self):
        helper = layers.NativeLayerScopeTests()
        helper.setUp()
        self.ns, self.session, self.renpy = helper.ns, helper.session, helper.renpy
        self.render_native = helper.render_native
        self.invalidated = []
        self.session.invalidate_branch = types.MethodType(
            self.ns['_DlssSceneSession'].invalidate_branch, self.session)
        self.renpy.display.render.invalidate = self.invalidated.append

    def box(self): return Box()

    def test_current_frame_invalidation_waits_for_next_root_and_keeps_depth(self):
        leaf, root = self.box(), self.box()
        root.visit = lambda: [leaf]
        leaf.visit = lambda: []
        observed = []
        def render(owner):
            observed.append(self.session.render_depth)
            self.session.invalidate_branch(leaf)
            self.session.invalidate_displayable(leaf)
            self.assertEqual([], self.invalidated)
            return 'pixels'
        self.assertEqual('pixels', self.session.render_root(render, root))
        self.assertEqual([1], observed)
        self.assertEqual(0, self.session.render_depth)
        self.assertTrue(self.session.deferred_invalidations[leaf])
        self.session.render_root(lambda owner: None, root)
        self.assertEqual([leaf], self.invalidated)
        self.assertFalse(self.session.deferred_invalidations)

    def test_nested_native_calls_and_exceptions_restore_invalidation_boundary(self):
        root = self.box(); root.visit = lambda: []
        def child(owner):
            self.assertEqual(2, self.session.render_depth)
            raise ValueError('original render failure')
        with self.assertRaisesRegex(ValueError, 'original render failure'):
            self.session.render_root(lambda owner: self.session.render_root(child, root), root)
        self.assertEqual(0, self.session.render_depth)
        self.session.invalidate_displayable(root)
        self.assertEqual([root], self.invalidated)

    def test_transition_shared_child_prepared_before_either_layer_renders(self):
        child = self.box(); child.visit = lambda: []
        first, second = self.box(), self.box()
        for layer in (first, second):
            layer.layer_name = 'master'
            layer.visit = lambda: [child]
        root = self.box(); root.visit = lambda: [first, second]
        self.renpy.display.layout = types.SimpleNamespace(MultiBox=type(first))
        self.renpy._en_cn_dlss5_compat._legacy_media_layers = True
        def render(owner):
            self.assertIn(child, self.invalidated)
            before = len(self.invalidated)
            for layer in (first, second):
                self.render_native(layer, 'master', lambda *args: 'pixels', 64, 64, 0, 0)
            self.assertEqual(before, len(self.invalidated))
        self.session.render_root(render, root)
        self.assertFalse(self.session.deferred_invalidations)

    def test_worker_completion_is_not_published_in_middle_of_native_render(self):
        root = self.box(); root.visit = lambda: []
        result = object()
        self.session.completed = result
        self.session.render_root(lambda owner: self.session.consume_result(), root)
        self.assertIs(result, self.session.completed)

    def test_image_and_failure_invalidations_are_deferred_without_retaining_owners(self):
        image = self.box()
        self.session.track_image('scene.webp', image)
        self.session.layer_refs.append(weakref.ref(image))
        self.session.render_depth = 1
        self.session.invalidate_image('scene.webp')
        self.session.invalidate_layers()
        self.assertFalse(self.invalidated)
        self.assertEqual(1, len(self.session.deferred_invalidations))
        ref = weakref.ref(image)
        del image
        gc.collect()
        self.assertIsNone(ref())
        self.assertFalse(self.session.deferred_invalidations)

    def test_deferred_invalidation_is_bounded_and_overflow_requests_full_preparation(self):
        self.session.render_depth = 1
        owners = [self.box() for _ in range(2050)]
        for owner in owners: self.session.invalidate_displayable(owner)
        self.assertEqual(2048, len(self.session.deferred_invalidations))
        self.assertTrue(self.session.deferred_full_invalidation)
        self.assertTrue(self.session.redraw_needed)


if __name__ == '__main__': unittest.main()
