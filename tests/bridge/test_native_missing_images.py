"""A known missing variant may use only the same scene's existing artwork."""
import types
import unittest
from unittest import mock
from test_multilingual_capture import make_renpy


class CastleVariantTests(unittest.TestCase):
    def setUp(self):
        self.bridge = make_renpy('en', 'zh-CN')
        self.ns = self.bridge._install_game_resource_compatibility.__globals__
        self.engine = self.ns['renpy']
        self.engine.config = types.SimpleNamespace(gamedir='verified-game')
        self.files = set('images/zam_%d_%s.webp' % (index, time)
                         for index in range(1, 7) for time in ('day', 'evening'))
        self.engine.loader = types.SimpleNamespace(loadable=self.files.__contains__)
        self.engine.display = types.SimpleNamespace(im=types.SimpleNamespace(Image=lambda name: ('image', name)))
        self.daytime = 'night'
        self.custom = None
        def original(name, scope=None, prefix=None, search=None):
            if self.custom is not None: return self.custom
            if not isinstance(name, str): return None
            resolved = name.replace('[daytime]', (scope or {}).get('daytime', self.daytime))
            if resolved in self.files: return ('native', resolved)
            if search is not None: search.append(resolved)
            return None
        self.original = original
        self.engine.easy = types.SimpleNamespace(dynamic_image=original)

    def install(self, verified=True):
        fingerprints = [
            '43bbe4cb8cf4bf4afa63da3e40b570606966430c109129abcd12836532effa42',
            '0059301598de1ad774a0e6997331c1c6cf82194813b17789a1611cfbfe461701',
        ]
        if not verified: fingerprints[0] = 'changed'
        with mock.patch.dict(self.ns, open=mock.mock_open(read_data=b'fixture')):
            with mock.patch.object(self.ns['hashlib'], 'sha256', side_effect=[
                    types.SimpleNamespace(hexdigest=lambda digest=digest: digest) for digest in fingerprints]):
                self.bridge._install_game_resource_compatibility()

    def test_all_six_castles_resolve_missing_night_and_morning_without_changing_time(self):
        self.install()
        for daytime, fallback in (('night', 'evening'), ('morning', 'day')):
            self.daytime = daytime
            for index in range(1, 7):
                result = self.engine.easy.dynamic_image('images/zam_%d_[daytime].webp' % index)
                self.assertEqual(('image', 'images/zam_%d_%s.webp' % (index, fallback)), result)
                self.assertEqual(daytime, self.daytime)

    def test_original_real_asset_or_callback_always_wins_and_fallback_is_not_sticky(self):
        self.install()
        resolve = self.engine.easy.dynamic_image
        name = 'images/zam_1_[daytime].webp'
        self.assertEqual(('image', 'images/zam_1_evening.webp'), resolve(name))
        self.files.add('images/zam_1_night.webp')
        self.assertEqual(('native', 'images/zam_1_night.webp'), resolve(name))
        self.daytime = 'day'
        self.assertEqual(('native', 'images/zam_1_day.webp'), resolve(name))
        self.custom = object()
        self.assertIs(self.custom, resolve(name))

    def test_unknown_resource_version_or_template_is_not_repaired(self):
        self.install(verified=False)
        self.assertIs(self.original, self.engine.easy.dynamic_image)
        self.install()
        for name in ('images/zam_99_[daytime].webp', 'images/other_[daytime].webp',
                     'images/zam_1_night.webp', ['images/zam_1_[daytime].webp']):
            self.assertIsNone(self.engine.easy.dynamic_image(name))

    def test_scope_override_and_missing_replacement_preserve_original_failure(self):
        self.install()
        resolve = self.engine.easy.dynamic_image
        name = 'images/zam_2_[daytime].webp'
        self.assertEqual(('image', 'images/zam_2_day.webp'), resolve(name, {'daytime': 'morning'}))
        self.files.remove('images/zam_2_evening.webp')
        self.assertIsNone(resolve(name))

    def test_search_history_and_diagnostic_are_bounded_per_known_alias(self):
        self.install()
        resolve = self.engine.easy.dynamic_image
        history = ['previous-miss']
        for _ in range(100): resolve('images/zam_1_[daytime].webp', search=history)
        self.assertEqual('previous-miss', history[0])
        self.assertEqual(1, self.bridge.outbound.qsize())
        self.assertIn('暂用同场景已有图片', self.bridge.outbound.get_nowait()['text'])


if __name__ == '__main__': unittest.main()
