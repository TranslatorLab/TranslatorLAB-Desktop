"""Full media hide entry points, split namespaces and delayed callbacks.

No renderer, GPU, game, network or worker thread is started. Existing media
fixtures additionally exercise the unchanged rendering/scheduling bodies.
"""
import builtins
import os
import sys
import textwrap
import types
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2] / 'bridge/renpy8'


class RollbackDict(dict):
    pass


class RollbackList(list):
    pass


class RollbackSet(set):
    pass


class MediaPrivateScopeTests(unittest.TestCase):
    def setUp(self):
        class Image:
            def render(self, *args):
                return 'native-image'

        class Movie:
            def render(self, *args):
                return 'native-movie'

        self.renpy = types.SimpleNamespace(
            version_tuple=(6, 99, 12, 4, 2187), Displayable=object,
            game=types.SimpleNamespace(preferences=types.SimpleNamespace(language='english')),
            config=types.SimpleNamespace(skipping=False),
            audio=types.SimpleNamespace(
                music=types.SimpleNamespace(get_pos=lambda **kwargs: 1.25,
                                            get_playing=lambda **kwargs: None)),
            display=types.SimpleNamespace(
                core=types.SimpleNamespace(Interface=types.SimpleNamespace(draw_screen=lambda: None)),
                layout=types.SimpleNamespace(MultiBox=type('Box', (), {'render': lambda *args: None})),
                scenelists=types.SimpleNamespace(SceneLists=type('SceneLists', (), {
                    'transform_layer': lambda *args: None})),
                im=types.SimpleNamespace(Image=Image, ImageBase=Image),
                video=types.SimpleNamespace(Movie=Movie, get_movie_texture=None),
                imagelike=types.SimpleNamespace(Solid=lambda color: ('solid', color)),
                log=types.SimpleNamespace(write=lambda *args: None)))
        self.store = {
            '__name__': 'store', '__builtins__': builtins, 'renpy': self.renpy,
            '__renpy__dict__': RollbackDict, '__renpy__list__': RollbackList,
            '__renpy__set__': RollbackSet, 'dict': RollbackDict,
            'list': RollbackList, 'set': RollbackSet}
        # A game may already bind these names. Translator imports must never
        # resolve through or overwrite player script globals.
        self.store.update((name, object()) for name in (
            'os', 'time', 'threading', '_f_os', '_f_thread', '_v_math',
            '_dc_builtins', '_n_os', '_n_threading'))
        self.before = dict(self.store)
        self.scopes = {}

    def execute(self, filename):
        path = ROOT / filename
        text = path.read_text(encoding='utf-8-sig')
        marker = next(line for line in text.splitlines()
                      if line.startswith('init ') and line.endswith(' python hide:'))
        body = textwrap.dedent(text.split(marker + '\n', 1)[1])
        hidden = {}
        expected = '_en_cn_' + path.stem + '_initialize'
        old_profile = sys.getprofile()

        def observe(frame, event, value):
            if event == 'return' and frame.f_code.co_name == expected:
                self.scopes[path.stem] = dict(frame.f_locals)

        with patch.dict(os.environ, EN_CN_LT_DLSS5_PORT='0',
                        EN_CN_LT_DLSS5_TOKEN='', EN_CN_LT_DLSS5_PLAN=''):
            with patch.dict(sys.modules, pygame_sdl2=types.ModuleType('pygame_sdl2')):
                try:
                    sys.setprofile(observe)
                    exec(compile(body, str(path), 'exec'), self.store, hidden)
                finally:
                    sys.setprofile(old_profile)
        self.assertEqual(self.before, self.store)
        private = hidden['_en_cn_scope_globals']
        self.assertIsNot(private, self.store)
        self.assertEqual({'renpy', '__builtins__', '__name__', '__renpy__dict__',
                          '__renpy__list__', '__renpy__set__'}, set(private))
        self.assertIs(builtins.__dict__, private['__builtins__'])
        self.assertIs(dict, private['__renpy__dict__'])
        self.assertIs(list, private['__renpy__list__'])
        self.assertIs(set, private['__renpy__set__'])
        hidden.clear()  # Actual legacy hide locals are discarded after init.
        return self.scopes[path.stem]

    def test_python2_backport_does_not_supply_private_builtins(self):
        backport = types.ModuleType('builtins')
        backport.dict = RollbackDict
        backport.list = RollbackList
        backport.set = RollbackSet
        with patch.object(sys, 'version_info', (2, 7, 18)), \
                patch.dict(sys.modules, {'builtins': backport, '__builtin__': builtins}):
            self.execute('dlss5_notifications.rpy')
            compat = self.execute('dlss5_compat.rpy')
            self.execute('dlss5_video.rpy')
            scene = self.execute('dlss5.rpy')
        self.assertIs(builtins, compat['_dc_builtins'])
        self.assertIs(builtins, scene['_f_builtins'])

    def test_compatibility_class_body_and_delayed_methods_have_private_dependencies(self):
        scope = self.execute('dlss5_compat.rpy')
        compat = self.renpy._en_cn_dlss5_compat
        self.assertIs(scope['_DlssCompatibilityError'], compat.Error)
        self.assertTrue(compat.is_integer(2))
        self.assertFalse(compat.is_integer(True))
        self.assertTrue(compat.identity_equal('hello', 'hello'))
        self.assertEqual(b'abc', compat.binary(bytearray(b'abc')))
        with self.assertRaises(compat.Error) as caught:
            compat.capability()
        self.assertEqual('renpy_version_unsupported', caught.exception.reason)
        for version in ((7, 3, 5), (7, 4, 5), (8, 5, 0)):
            compat.version = version
            self.assertEqual('.'.join(map(str, version)), compat.capability()['engineVersion'])
        self.assertIsNot(compat.is_integer.__func__.__globals__, self.store)
        self.assertEqual(self.before, self.store)

    def test_scene_session_retains_private_locks_modules_and_plain_containers(self):
        self.execute('dlss5_compat.rpy')
        scope = self.execute('dlss5.rpy')
        state = scope['_DlssSceneSession'](1, 'controlled-token', 'unused-plan')
        self.assertGreater(state.now(), 0)
        self.assertEqual('auto', state.requested_transport)
        self.assertIs(dict, type(state.stats))
        self.assertIs(list, type(state.outbox))
        self.assertIs(set, type(state.previous_assets) if hasattr(state, 'previous_assets') else type(state.active_assets))
        self.assertTrue(state.signal.wait(0) is False)
        state.lock.acquire()
        state.lock.release()
        self.assertFalse(state.started)
        self.assertIsNot(getattr(state.now, '__func__', state.now).__globals__, self.store)
        self.assertEqual(self.before, self.store)
        self.assertEqual('english', self.renpy.game.preferences.language)

    def test_notifications_imports_survive_discarded_hide_namespace(self):
        self.execute('dlss5_notifications.rpy')
        session = types.SimpleNamespace(now=lambda: 1.0, redraw_needed=False)
        notice = self.renpy._en_cn_dlss5_notifications(session)
        self.assertEqual('zh-Hans', notice.language)
        self.assertFalse(notice.failed)
        notice.failure_lock.acquire()
        notice.failure_lock.release()
        notice.started_at, notice.deadline = 1.0, 6.0
        self.assertEqual((0.0, 6.0, 1.0), notice._motion(2.0, 400))
        self.assertIsNot(notice._motion.__func__.__globals__, self.store)
        self.assertEqual(self.before, self.store)

    def test_notice_font_when_renpy_does_not_load_system_fonts(self):
        self.execute('dlss5_notifications.rpy')
        session = types.SimpleNamespace(now=lambda: 1.0, redraw_needed=False)
        with patch.dict(os.environ, EN_CN_LT_FONT="msyh.ttc"):
            for dev, allowed in ((True, False), (True, True), (False, False)):
                self.renpy.config.developer = dev
                self.renpy.config.allow_sysfonts = allowed
                notice = self.renpy._en_cn_dlss5_notifications(session)
                expected = "fonts/live_translator/NotoSansCJKsc-Regular.otf" if dev and not allowed else "msyh.ttc"
                self.assertEqual(expected, notice.font)
        with patch.dict(os.environ, EN_CN_LT_FONT="fonts/test/custom.ttf"):
            self.renpy.config.developer = True
            self.assertEqual("fonts/test/custom.ttf", self.renpy._en_cn_dlss5_notifications(session).font)

    def test_video_factory_and_delayed_native_hook_keep_original_renderer(self):
        self.execute('dlss5_video.rpy')
        session = types.SimpleNamespace(control_revision=0, stats={}, media_probe=False,
                                        drawing=False, capturing=False,
                                        asset_composition=False, ui_passthrough=False)
        player = self.renpy._en_cn_dlss5_video(session)
        self.assertEqual(1.25, player._position('movie'))
        player.install()
        self.assertEqual('native-movie', self.renpy.display.video.Movie().render(1, 1, 0, 0))
        self.assertIsNot(player._position.__func__.__globals__, self.store)
        self.assertIsNot(self.renpy.display.video.Movie.render.__globals__, self.store)
        self.assertEqual(self.before, self.store)


if __name__ == '__main__':
    unittest.main()
