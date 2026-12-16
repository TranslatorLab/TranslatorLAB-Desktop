"""Movie probes stay optional; source AST fixtures never import a game engine."""
from media_scope_fixture import media_fixture_source
import ast
import os
import textwrap
import types
import unittest
from pathlib import Path


SOURCE = Path(__file__).resolve().parents[2] / 'bridge/renpy8/dlss5_video.rpy'
DEFAULT_ENGINE = Path(os.environ.get("RENPY_ENGINE", "optional-engine"))


class Render:
    def __init__(self, width=1280, height=720, tag='native'):
        self.width, self.height, self.tag = width, height, tag

    def get_size(self):
        return self.width, self.height

    def blit(self, source, position):
        self.tag = source.tag


def install_bridge(renpy, session):
    namespace = {'renpy': renpy}
    body = textwrap.dedent(media_fixture_source(SOURCE).split(
        'init 997 python hide:\n', 1)[1])
    exec(compile(body, str(SOURCE), 'exec'), namespace)
    player = namespace['_DlssVideoBuffer'](session)
    player.install()
    return player


def make_session(**changes):
    state = dict(control_revision=0, stats={}, media_probe=False, drawing=True,
                 capturing=False, asset_composition=True, ui_passthrough=False)
    state.update(changes)
    return types.SimpleNamespace(**state)


class OptionalMovieProbeTests(unittest.TestCase):
    def build(self, lookup, native_render, **state):
        session = make_session(**state)
        movie_type = type('Movie', (), {'render': native_render})
        renpy = types.SimpleNamespace(
            audio=types.SimpleNamespace(music=types.SimpleNamespace(get_playing=lookup)),
            display=types.SimpleNamespace(video=types.SimpleNamespace(
                Movie=movie_type, get_movie_texture=None)))
        player = install_bridge(renpy, session)
        calls = []
        player.render = lambda channel, playing, original, owner: (
            calls.append((channel, playing, original)) or (original, (), False, False))
        return session, movie_type, player, calls

    def test_failed_pre_query_does_not_prevent_native_registration(self):
        registered = []
        probes = []
        queries = []

        def lookup(channel):
            queries.append(channel)
            if not registered:
                raise RuntimeError('channel is not registered yet')
            return 'clip.webm'

        def native(owner, width, height, st, at):
            probes.append(session.media_probe)
            registered.append(owner.channel)
            return Render(tag='native-frame')

        session, movie_type, player, calls = self.build(lookup, native)
        owner = types.SimpleNamespace(channel='custom')
        result = movie_type.render(owner, 1280, 720, 2, 3)
        self.assertEqual('native-frame', result.tag)
        self.assertEqual(['custom'], registered)
        self.assertEqual(['custom', 'custom'], queries)
        self.assertEqual([True], probes)
        self.assertFalse(session.media_probe)
        self.assertEqual('clip.webm', calls[0][1])

    def test_failed_post_query_returns_the_native_result(self):
        queries = []
        native_result = Render(tag='native-frame')

        def lookup(channel):
            queries.append(channel)
            if len(queries) == 2:
                raise RuntimeError('auxiliary audio query failed')
            return 'clip.webm'

        session, movie_type, player, calls = self.build(
            lookup, lambda *args: native_result)
        self.assertIs(native_result, movie_type.render(
            types.SimpleNamespace(channel='custom'), 1280, 720, 0, 0))
        self.assertFalse(session.media_probe)
        self.assertEqual([], calls)

    def test_both_failed_queries_leave_native_render_available(self):
        native_calls = []

        def lookup(channel):
            raise RuntimeError('auxiliary audio query failed')

        session, movie_type, player, calls = self.build(
            lookup, lambda *args: native_calls.append(args) or Render())
        result = movie_type.render(types.SimpleNamespace(channel='custom'), 1, 2, 3, 4)
        self.assertEqual('native', result.tag)
        self.assertEqual(1, len(native_calls))
        self.assertEqual([], calls)
        self.assertFalse(session.media_probe)

    def test_native_render_errors_propagate_and_restore_probe(self):
        failure = ValueError('native render failure')

        def native(*args):
            self.assertTrue(session.media_probe)
            raise failure

        session, movie_type, player, calls = self.build(lambda channel: 'clip.webm', native)
        with self.assertRaises(ValueError) as caught:
            movie_type.render(types.SimpleNamespace(channel='custom'), 1, 2, 3, 4)
        self.assertIs(failure, caught.exception)
        self.assertFalse(session.media_probe)
        self.assertEqual([], calls)

    def test_existing_probe_scope_is_preserved_and_bypasses_player(self):
        probes = []
        session, movie_type, player, calls = self.build(
            lambda channel: 'clip.webm',
            lambda *args: probes.append(session.media_probe) or Render(), media_probe=True)
        movie_type.render(types.SimpleNamespace(channel='custom'), 1, 2, 3, 4)
        self.assertEqual([True], probes)
        self.assertTrue(session.media_probe)
        self.assertEqual([], calls)

    def test_known_idle_channel_preserves_native_image_fallback_scope(self):
        probes = []
        session, movie_type, player, calls = self.build(
            lambda channel: None,
            lambda *args: probes.append(session.media_probe) or Render(tag='image-fallback'))
        result = movie_type.render(types.SimpleNamespace(channel='custom'), 1, 2, 3, 4)
        self.assertEqual('image-fallback', result.tag)
        self.assertEqual([False], probes)
        self.assertFalse(session.media_probe)
        self.assertEqual(1, len(calls))

    def test_playing_start_image_is_captured_raw_before_video_processing(self):
        image_enhancements = []

        def native(*args):
            if not session.media_probe:
                image_enhancements.append('start_image')
            return Render(tag='raw-start-image')

        session, movie_type, player, calls = self.build(lambda channel: 'clip.webm', native)
        result = movie_type.render(types.SimpleNamespace(channel='custom'), 1, 2, 3, 4)
        self.assertEqual('raw-start-image', result.tag)
        self.assertEqual([], image_enhancements)
        self.assertEqual(1, len(calls))
        self.assertIs(result, calls[0][2])
        self.assertFalse(session.media_probe)


def source_function(path, name, namespace, class_name=None):
    """Compile only one unmodified function AST, with isolated fake dependencies."""
    module = ast.parse(path.read_text(encoding='utf-8-sig'))
    scope = module.body
    if class_name is not None:
        scope = next(node.body for node in scope
                     if isinstance(node, ast.ClassDef) and node.name == class_name)
    function = next(node for node in scope
                    if isinstance(node, ast.FunctionDef) and node.name == name)
    isolated = ast.Module(body=[function], type_ignores=[])
    exec(compile(ast.fix_missing_locations(isolated), str(path), 'exec'), namespace)
    return namespace[name]


class NativeLazyMovieChannelTests(unittest.TestCase):
    """Real 8.5.2 Movie/audio function bodies, no native decode, files or process."""

    @classmethod
    def setUpClass(cls):
        cls.engine = Path(os.environ.get('RENPY_TEST_ENGINE_ROOT', str(DEFAULT_ENGINE)))
        if not all((cls.engine / path).is_file() for path in (
                'display/video.py', 'audio/audio.py', 'audio/music.py')):
            raise unittest.SkipTest('optional local RenPy source AST fixture is unavailable')

    def scenario(self, bridge, debug_sound, start_image=False):
        calls, channels, image_probes = [], {}, []
        playing = 'clip.webm' if start_image else None

        def register_channel(name, *args, **kwargs):
            calls.append('register:' + name)
            channels[name] = types.SimpleNamespace(get_playing=lambda: playing)

        renpy = types.SimpleNamespace(
            config=types.SimpleNamespace(debug_sound=debug_sound, movie_mixer='sfx', auto_channels={}),
            game=types.SimpleNamespace(preferences=types.SimpleNamespace(video_image_fallback=False)),
            audio=types.SimpleNamespace(audio=types.SimpleNamespace()),
            display=types.SimpleNamespace(render=types.SimpleNamespace(
                Render=Render, redraw=lambda *args: None)))
        channel_namespace = dict(renpy=renpy, channels=channels, register_channel=register_channel)
        native_get_channel = source_function(
            self.engine / 'audio/audio.py', 'get_channel', channel_namespace)

        def get_channel(name):
            calls.append('get:' + name)
            return native_get_channel(name)

        renpy.audio.audio.get_channel = get_channel
        get_playing = source_function(self.engine / 'audio/music.py', 'get_playing', {'renpy': renpy})
        renpy.audio.music = types.SimpleNamespace(
            get_playing=get_playing, channel_defined=lambda name: name in channels,
            register_channel=register_channel)
        movie_namespace = dict(renpy=renpy, allocated_channels=set(), channel_movie={},
                               reset_channels=set(), group_texture={},
                               get_movie_texture=lambda *args: (None, False))
        methods = {name: source_function(self.engine / 'display/video.py', name,
                                        movie_namespace, 'Movie')
                   for name in ('ensure_channel', 'ensure_channels', 'render')}
        movie_type = type('Movie', (), methods)
        movie = movie_type()
        movie.channel, movie.dynamic_channel, movie.mask_channel = 'custom_movie_channel', False, None
        movie.mask, movie._play, movie.group, movie.image = None, 'clip.webm', None, None
        movie.start_image = object() if start_image else None
        movie.side_mask, movie.playing_oversample, movie.size = False, 1, None
        movie.style = types.SimpleNamespace(mipmap=None)
        renpy.display.video = types.SimpleNamespace(Movie=movie_type, texture={}, get_movie_texture=None)
        session = make_session()

        def render_image(*args):
            image_probes.append(session.media_probe)
            return Render(tag='raw-start-image' if session.media_probe else 'enhanced-image')

        renpy.display.render.render = render_image
        video_calls = []
        if bridge:
            player = install_bridge(renpy, session)
            player.render = lambda channel, clip, original, owner: (
                video_calls.append(original) or (original, (), False, False))
        result = movie_type.render(movie, 1280, 720, 2, 3)
        self.assertEqual(['custom_movie_channel'], list(channels))
        self.assertEqual(1, calls.count('register:custom_movie_channel'))
        self.assertFalse(session.media_probe)
        return result, calls, image_probes, video_calls

    def test_native_custom_channel_debug_sound_off(self):
        result, calls, probes, video_calls = self.scenario(False, False)
        self.assertEqual((0, 0), result.get_size())
        self.assertEqual('register:custom_movie_channel', calls[0])
        self.assertEqual([], video_calls)

    def test_bridge_custom_channel_debug_sound_off(self):
        result, calls, probes, video_calls = self.scenario(True, False)
        self.assertEqual((0, 0), result.get_size())
        self.assertLess(calls.index('get:custom_movie_channel'), calls.index('register:custom_movie_channel'))
        self.assertEqual(1, len(video_calls))

    def test_native_custom_channel_debug_sound_on(self):
        result, calls, probes, video_calls = self.scenario(False, True)
        self.assertEqual((0, 0), result.get_size())
        self.assertEqual('register:custom_movie_channel', calls[0])
        self.assertEqual([], video_calls)

    def test_bridge_custom_channel_debug_sound_on(self):
        result, calls, probes, video_calls = self.scenario(True, True)
        self.assertEqual((0, 0), result.get_size())
        self.assertLess(calls.index('get:custom_movie_channel'), calls.index('register:custom_movie_channel'))
        self.assertEqual(1, len(video_calls))

    def test_native_start_image_after_lazy_registration_uses_raw_scope(self):
        result, calls, probes, video_calls = self.scenario(True, True, start_image=True)
        self.assertEqual([True], probes)
        self.assertEqual('raw-start-image', result.tag)
        self.assertEqual(1, len(video_calls))
        self.assertIs(result, video_calls[0])


if __name__ == '__main__':
    unittest.main()
