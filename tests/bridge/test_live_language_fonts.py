"""Live translation fonts follow the translator while native source choices remain intact."""
import types
import unittest
import weakref

import test_native_font_resolver as native_helpers


class LiveFontSession:
    def __init__(self, enabled=True, font="msyh.ttc"):
        self.enabled = enabled
        self.font = font


class LiveLanguageFontTests(unittest.TestCase):
    def setUp(self):
        self.fixture = native_helpers.NativeFontResolverTests(methodName="runTest")
        self.fixture.setUp()
        self.addCleanup(self.fixture.doCleanups)
        self.fixture.install()

    def bind(self, bridge):
        self.fixture.namespace["native_font_enabled"].live_bridge = weakref.ref(bridge) if bridge else lambda: None

    def test_live_translation_keeps_target_glyphs_and_original_private_icons_in_every_source_layer(self):
        bridge = LiveFontSession()
        self.bind(bridge)
        original = self.fixture.FontGroup().add("icons.ttf", None, None)
        segment = self.fixture.TextSegment()
        segment.font = original
        for language in (None, "english", "russian", "japanese", "chinese", "custom_translation"):
            with self.subTest(language=language):
                self.fixture.preferences.language = language
                result = [(part.font, text) for part, text in segment.subsegment("中文\ue001")]
                self.assertEqual([(self.fixture.native_font, "中文"), ("icons.ttf", "\ue001")], result)
                self.assertIs(segment.font, original)
                self.assertEqual(language, self.fixture.preferences.language)
                self.assertNotIn(language, self.fixture.namespace["managed_languages"])

    def test_original_source_font_restores_when_no_live_font_session_is_available(self):
        segment = self.fixture.TextSegment()
        segment.font = "body.ttf"
        self.fixture.preferences.language = "english"
        for bridge in (None, LiveFontSession(enabled=False), LiveFontSession(font="")):
            with self.subTest(bridge=bridge):
                self.bind(bridge)
                result = [(part.font, text) for part, text in segment.subsegment("Original")]
                self.assertEqual([("body.ttf", "Original")], result)
                self.assertEqual("english", self.fixture.preferences.language)

    def test_standalone_managed_language_support_survives_disabled_live_session(self):
        bridge = LiveFontSession(enabled=False, font="")
        self.bind(bridge)
        self.fixture.preferences.language = "schinese"
        segment = self.fixture.TextSegment()
        segment.font = "body.ttf"
        self.assertEqual([(self.fixture.native_font, "中文")],
                         [(part.font, text) for part, text in segment.subsegment("中文")])

    def test_live_source_language_callbacks_leave_original_style_fonts_untouched(self):
        bridge = LiveFontSession()
        self.bind(bridge)
        styled = self.fixture.styles[("declared",)]
        styled.font = "external-system-font"
        styled.hover_font = "1@collections/faces.ttc"
        for language in (None, "english", "russian", "japanese"):
            self.fixture.preferences.language = language
            self.fixture.namespace["apply_style_fonts"]()
            self.assertEqual("external-system-font", styled.font)
            self.assertEqual("1@collections/faces.ttc", styled.hover_font)
        bridge.enabled = False
        segment = self.fixture.TextSegment()
        segment.font = styled.font
        self.assertEqual([("external-system-font", "Original")],
                         [(part.font, text) for part, text in segment.subsegment("Original")])

    def test_font_reference_does_not_keep_a_retired_hidden_bridge_alive(self):
        bridge = LiveFontSession()
        self.bind(bridge)
        self.fixture.preferences.language = "english"
        self.assertTrue(self.fixture.namespace["native_font_enabled"]())
        del bridge
        self.assertFalse(self.fixture.namespace["native_font_enabled"]())
        self.assertFalse(hasattr(self.fixture.namespace["_s"], "_en_cn_live_translator_bridge"))


if __name__ == "__main__":
    unittest.main()
