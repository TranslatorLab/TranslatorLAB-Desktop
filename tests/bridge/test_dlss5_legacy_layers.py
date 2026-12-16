"""Early Ren'Py 7.4 native layer metadata and render-scope contracts."""
from media_scope_fixture import media_fixture_source
import gc
import textwrap
import types
import unittest
import weakref
import test_dlss5_presentation as presentation

ROOT = presentation.ROOT


class LayerBoundaryTests(unittest.TestCase):
    def load(self, modern=False, supported=True):
        calls, scopes = [], []

        class MultiBox:
            def __init__(self, **kwargs):
                self.layer_name = None
                self.scene_list = None
                self.focus_name = kwargs.get('focus')
                self.children = []
                self.start_times, self.anim_times = [], []

            def add(self, item, st, at):
                self.children.append(item)
                self.start_times.append(st)
                self.anim_times.append(at)

            def render(self, width, height, st, at):
                calls.append((self, width, height, st, at))
                return self

        class SceneLists:
            pass

        if supported:
            SceneLists.make_layer = lambda self, name, properties: MultiBox(focus=name)
        if modern:
            SceneLists.transform_layer = lambda self, name, body, *args, **kwargs: body

        class Wrapper:
            def __init__(self, body, name):
                self.child, self.layer = body, name

            @staticmethod
            def render_native(box, name, original, *args):
                scopes.append((box, name))
                return original(box, *args)

        renpy = types.SimpleNamespace(version_tuple=(7, 4, 5, 1648), config=types.SimpleNamespace(),
            display=types.SimpleNamespace(core=types.SimpleNamespace(SceneLists=SceneLists,
                Interface=types.SimpleNamespace(draw_screen=lambda: None)), layout=types.SimpleNamespace(MultiBox=MultiBox)))
        ns = {'renpy': renpy}
        body = textwrap.dedent(media_fixture_source(ROOT/'dlss5_compat.rpy').split('init 998 python hide:\n')[1])
        exec(compile(body, 'compat', 'exec'), ns)
        return renpy._en_cn_dlss5_compat, SceneLists, MultiBox, Wrapper, calls, scopes

    def test_early_layer_and_move_transition_rebuilt_box_keep_native_state(self):
        compat, scene_type, box_type, wrapper, calls, scopes = self.load()
        self.assertEqual('7.4.5', compat.capability()['engineVersion'])
        make_layer = scene_type.make_layer
        compat.install_media_layers(wrapper)
        self.assertIs(make_layer, scene_type.make_layer)
        for name, transition in (('master', False), ('master', True), ('custom_layer', False)):
            box = box_type(focus=name)
            box.layer_name = None if transition else name
            box.scene_list = [object()]
            box.add(object(), 7.5, 4.2)
            fields = {key: value for key, value in vars(box).items()}
            self.assertIs(box, box.render(800, 600, 1.2, 3.4))
            self.assertEqual((box, name), scopes[-1])
            self.assertEqual((box, 800, 600, 1.2, 3.4), calls[-1])
            for key, value in fields.items():
                self.assertIs(value, getattr(box, key))
        root = box_type(focus='ordinary_button')
        root.render(10, 20, 0, 0)
        self.assertEqual(3, len(scopes))

    def test_modern_transform_boundary_remains_separate(self):
        compat, scene_type, box_type, wrapper, _, _ = self.load(modern=True)
        original_render = box_type.render
        compat.install_media_layers(wrapper)
        body = object()
        result = scene_type().transform_layer('master', body)
        self.assertIs(original_render, box_type.render)
        self.assertIs(body, result.untransformed_layer)
        self.assertEqual('master', result.layer_name)
        self.assertIs(body, result.children[0].child)

    def test_unknown_layer_api_is_rejected(self):
        compat, *_ = self.load(supported=False)
        with self.assertRaises(compat.Error):
            compat.capability()


class NativeLayerScopeTests(unittest.TestCase):
    def setUp(self):
        helper = presentation.PresentationTests()
        helper.setUp()
        self.ns, self.session, self.renpy = helper.ns, helper.session, helper.renpy
        self.ns['_f_session'] = self.session
        source = media_fixture_source(ROOT/'dlss5.rpy')
        block = source.split('    class _DlssNativeLayerScope(', 1)[1].split('    _f_session=None', 1)[0]
        exec(compile(textwrap.dedent('    class _DlssNativeLayerScope(' + block), 'layers', 'exec'), self.ns)
        self.render_native = self.ns['_DlssSceneLayer'].render_native
        self.session.drawing = True
        self.invalidated, self.redraws = [], []
        self.session.invalidate_branch = self.invalidated.append
        self.renpy.redraw = lambda owner, delay: self.redraws.append(owner)
        self.renpy.display.video = types.SimpleNamespace(fullscreen=False)

    def box(self):
        class Box:
            def __init__(self): self.child = object()
            def visit(self): return [self.child]
        return Box()

    def test_modes_pause_skip_and_nested_layers_restore_scope_even_on_error(self):
        session = self.session
        owner = self.box()
        observed = []
        def original(box, *args):
            observed.append((session.asset_composition, session.media_realtime, session.media_layer.layer))
            return 'native-render'
        self.assertEqual('native-render', self.render_native(owner, 'master', original, 800, 600, 0, 0))
        self.assertEqual((True, False, 'master'), observed[-1])
        self.render_native(owner, 'master', original, 800, 600, 0, 0)
        self.assertEqual(1, len(self.invalidated))
        session.desired_paused = True
        self.render_native(owner, 'master', original, 800, 600, 0, 0)
        self.assertFalse(observed[-1][0])
        session.desired_paused = False
        session.navigation_passthrough = True
        self.render_native(owner, 'master', original, 800, 600, 0, 0)
        self.assertFalse(observed[-1][0])
        session.navigation_passthrough = False
        nested = self.box()
        def with_nested(box, *args):
            self.render_native(nested, 'screens', original, *args)
            self.assertEqual('master', session.media_layer.layer)
            raise ValueError('native renderer error')
        with self.assertRaises(ValueError):
            self.render_native(owner, 'master', with_nested, 800, 600, 0, 0)
        self.assertEqual((True, True, 'screens'), observed[-1])
        self.assertFalse(session.asset_composition)
        self.assertFalse(session.media_realtime)
        self.assertIsNone(session.media_layer)

    def test_layer_cache_does_not_retain_native_displayables(self):
        owner = self.box()
        ref = weakref.ref(owner)
        self.render_native(owner, 'master', lambda *args: None, 10, 10, 0, 0)
        self.assertEqual(1, len(self.session.native_layer_scopes))
        del owner
        gc.collect()
        self.assertIsNone(ref())
        self.assertEqual(0, len(self.session.native_layer_scopes))


if __name__ == '__main__': unittest.main()
