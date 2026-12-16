import json
import types
import unittest

import test_route_prediction as route_helpers


class MediaPredictionTests(unittest.TestCase):
    def fixture(self):
        helper = route_helpers.RoutePredictionTests()
        bridge, labels = helper.make_bridge()
        namespace = bridge._media_named_displayable.__globals__
        engine = namespace['renpy']
        classes = {}
        for name in ('Image', 'ImageReference', 'Movie', 'Transform', 'ATLTransform'):
            classes[name] = type(name, (object,), {})
        registry = {}
        engine.display = types.SimpleNamespace(
            im=types.SimpleNamespace(Image=classes['Image']),
            image=types.SimpleNamespace(ImageReference=classes['ImageReference'], images=registry),
            video=types.SimpleNamespace(Movie=classes['Movie']),
            motion=types.SimpleNamespace(Transform=classes['Transform'], ATLTransform=classes['ATLTransform']))
        visible = []
        engine.game.context = lambda: types.SimpleNamespace(scene_lists=types.SimpleNamespace(layers={'master': visible}))
        engine.python = types.SimpleNamespace(py_eval=lambda *a: self.fail('Must not evaluate expressions'))

        def displayable(kind, **fields):
            value = classes[kind]()
            value.__dict__.update(fields)
            return value

        return bridge, helper.node, registry, visible, displayable

    def test_same_bounded_traversal_reports_current_alias_image_and_static_movie(self):
        bridge, node, registry, visible, obj = self.fixture()
        image = obj('Image', filename='images/room.png')
        alias = obj('ImageReference', name=('room',), target=None)
        registry[('room',)] = image
        registry[('alias',)] = alias
        registry[('clip',)] = obj('Movie', _original_play='video/intro.webm', _play='video/intro.webm')
        visible.append(types.SimpleNamespace(displayable=obj('Transform', child=image)))
        visible.append(types.SimpleNamespace(displayable=obj('ImageReference', name=image, target=None)))
        current = node('Say', 'Current')
        show = node('Show', line=2, imspec=(('alias',), None, None, ['never_eval()'], 'master', None, None))
        following = node('Say', 'Next', line=3)
        movie = node('Scene', line=4, imspec=(('clip',), None, None, [], 'master', None, None))
        current.next = show
        show.next = following
        following.next = movie
        media = []
        entries, _, _ = bridge._collect_route_prediction(current, media_out=media)
        self.assertEqual(['Next'], [entry['text'] for entry in entries])
        self.assertEqual([0, 1, 2], [entry['position'] for entry in media])
        self.assertEqual(['image', 'image', 'video'], [entry['kind'] for entry in media])
        self.assertEqual('video:video/intro.webm', media[2]['assetKey'])
        self.assertTrue(bridge._report_route_prediction(current, 'capture', 'dialogue', 'Current', '', 'node'))
        message = bridge.outbound.get_nowait()
        self.assertEqual(1, message['version'])
        self.assertEqual(media, message['media'])

    def test_dynamic_expression_custom_subclass_and_unsafe_alias_cycle_are_skipped(self):
        bridge, node, registry, _, obj = self.fixture()
        image = obj('Image', filename='../outside.png')
        registry[('bad',)] = image
        registry[('cycle',)] = obj('ImageReference', name=('cycle',), target=None)
        registry[('good',)] = obj('Image', filename='images/good.png')
        current = node('Say', 'Current')
        statements = [
            node('Show', line=2, imspec=(('good',), 'side_effect()', None, [], 'master', None, None)),
            node('Show', line=3, imspec=(('bad',), None, None, [], 'master', None, None)),
            node('Show', line=4, imspec=(('cycle',), None, None, [], 'master', None, None)),
            node('Show', line=5, imspec=(('good',), None, None, [], 'screens', None, None)),
        ]
        current.next = statements[0]
        for first, second in zip(statements, statements[1:]):
            first.next = second
        media = []
        bridge._collect_route_prediction(current, media_out=media)
        self.assertEqual([], media)

        class Custom(type(registry[('good',)])):
            def __getattribute__(self, name):
                raise AssertionError('Custom displayable fields must not be inspected')
        self.assertIsNone(bridge._media_displayable(Custom()))

    def test_movie_callback_masks_svg_and_interpolation_do_not_claim_safe_static_media(self):
        bridge, _, _, _, obj = self.fixture()
        for value in (
            obj('Movie', _play='video/a.webm', play_callback=lambda: 'video/b.webm'),
            obj('Movie', _play='video/a.webm', mask='video/mask.webm'),
            obj('Movie', _play='video/a.webm', side_mask=True),
            obj('Movie', _play=['video/a.webm', 'video/b.webm']),
            obj('Image', filename='images/a.svg'),
            obj('Image', filename='images/[dynamic].png'),
        ):
            self.assertIsNone(bridge._media_displayable(value))

    def test_media_position_and_byte_bounds_do_not_expand_text_window(self):
        bridge, node, registry, _, obj = self.fixture()
        registry[('scene',)] = obj('Image', filename='images/scene.png')
        current = node('Say', 'Current')
        tail = current
        for index in range(40):
            show = node('Show', line=index * 2 + 2, imspec=(('scene',), None, None, [], 'master', None, None))
            say = node('Say', 'Line ' + str(index), line=index * 2 + 3)
            tail.next = show
            show.next = say
            tail = say
        media = []
        entries, _, _ = bridge._collect_route_prediction(current, media_out=media)
        self.assertEqual(33, len(entries))
        self.assertEqual(30, len(media))
        self.assertEqual(list(range(1, 31)), [item['position'] for item in media])
        self.assertTrue(bridge._report_route_prediction(current, 'first', 'dialogue', 'Current', '', 'node'))
        first = bridge.outbound.get_nowait()
        self.assertLessEqual(len(json.dumps(first, ensure_ascii=False).encode('utf-8')), 48 * 1024)
        self.assertTrue(bridge._report_route_prediction(current, 'revisit', 'dialogue', 'Current', '', 'node'))
        self.assertEqual(first['media'], bridge.outbound.get_nowait()['media'])


if __name__ == '__main__':
    unittest.main()
