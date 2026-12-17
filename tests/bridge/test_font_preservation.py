"""Production Ren'Py font boundaries, with selected-face cmap checks on Windows."""
import copy
import pathlib
import queue
import shutil
import tempfile
import types
import unittest
from unittest import mock

import test_bridge_static as bridge_helpers
import test_native_font_resolver as native_helpers


class FontPreservationTests(unittest.TestCase):
    def setUp(self):
        self.native = native_helpers.NativeFontResolverTests(methodName="runTest")
        self.native.setUp()
        self.addCleanup(self.native.doCleanups)
        self.native.preferences.language = "schinese"
        namespace, bridge_type = bridge_helpers.load_bridge_class()
        namespace["renpy"] = types.SimpleNamespace(
            game=types.SimpleNamespace(preferences=self.native.preferences),
            store=types.SimpleNamespace(_lt_native_languages=types.SimpleNamespace(**self.native.namespace)))
        self.bridge = bridge_type.__new__(bridge_type)
        self.bridge.font = "msyh.ttc"
        self.bridge.native_language = "schinese"
        self.bridge.outbound = queue.Queue()
        self.bridge_namespace = namespace

    def widget(self, font):
        class Style:
            def __init__(self, font):
                self.font = font
                self.prefix = "hover_"
                self.size = 27
                self.color = "#ff0000"
            def copy(self):
                return copy.copy(self)
            def set_prefix(self, value):
                self.prefix = value
        return types.SimpleNamespace(style=Style(font))

    def test_no_exported_language_installs_live_hook_before_first_widget(self):
        store = self.bridge_namespace["renpy"].store
        store._lt_live_fonts = store._lt_native_languages
        del store._lt_native_languages
        self.native.preferences.language = None
        self.bridge.enabled = True
        self.bridge._register_live_font_bridge()
        self.assertTrue(self.bridge._live_fonts_ready)
        self.assertTrue(store._lt_live_fonts.native_font_enabled())
        hook = self.native.TextSegment.subsegment
        self.bridge._register_live_font_bridge()
        self.assertIs(hook, self.native.TextSegment.subsegment)
        segment = self.native.TextSegment()
        segment.font = "game.ttf"
        self.assertEqual([(self.native.native_font, "中文"), ("game.ttf", "\ue001")],
                         [(part.font, text) for part, text in segment.subsegment("中文\ue001")])
        self.bridge.enabled = False
        self.assertFalse(store._lt_live_fonts.native_font_enabled())

    def test_translated_text_keeps_original_markup_and_private_icons(self):
        for text in ("返回\ue001", "{b}返回\ue001{/b}", "{font=icons.ttf}\ue001{/font} Tiếng Việt"):
            self.assertEqual(text, self.bridge._display_text(text))

    def test_refresh_keeps_original_font_group_and_style_properties(self):
        original = self.native.FontGroup().add("icons.ttf", None, None)
        widget = self.widget(original)
        old = widget.style
        self.bridge._apply_font(widget)
        self.assertIs(widget.style, old)
        segment = self.native.TextSegment()
        segment.font = widget.style.font
        self.assertEqual([(self.native.native_font, "中文"), ("icons.ttf", "\ue001")],
                         [(part.font, text) for part, text in segment.subsegment("中文\ue001")])
        self.assertIs(old.font, original)
        self.assertEqual((old.prefix, old.size, old.color),
                         (widget.style.prefix, widget.style.size, widget.style.color))
        self.native.preferences.language = None
        # Reusing the same widget and TextSegment after returning to the source
        # language must delegate to the original FontGroup without adaptation.
        self.assertEqual([("icons.ttf", "E"), ("icons.ttf", "n")],
                         [(part.font, text) for part, text in segment.subsegment("En")])

    def test_already_native_and_original_language_keep_style_identity(self):
        ready = self.native.namespace["language_font"]("body.ttf", {})
        widget = self.widget(ready)
        old = widget.style
        self.bridge._apply_font(widget)
        self.assertIs(old, widget.style)
        self.native.preferences.language = None
        widget = self.widget("body.ttf")
        old = widget.style
        self.bridge._apply_font(widget)
        self.assertIs(old, widget.style)

    def test_missing_resolver_preserves_original_font_and_reports_once(self):
        self.bridge_namespace["renpy"].store._lt_native_languages = None
        widget = self.widget("icons.ttf")
        old = widget.style
        for unused in range(4):
            self.bridge._apply_font(widget)
        self.assertIs(old, widget.style)
        self.assertEqual(1, self.bridge.outbound.qsize())
        self.assertIn("original_preserved", self.bridge.outbound.get_nowait()["text"])

    def test_vietnamese_emoji_selectors_and_pua_are_distinct_routes(self):
        ns = self.native.namespace
        ns["latin_font"] = "latin-fixture.ttf"
        ns["emoji_font"] = "emoji-fixture.ttf"
        ns["symbol_font"] = "symbol-fixture.ttf"
        group = ns["language_font"]("icons.ttf", {})
        self.assertEqual([
            ("latin-fixture.ttf", "Tiếng Việt "), ("symbol-fixture.ttf", "⬅️"),
            ("emoji-fixture.ttf", "😀\u200d🙂"), ("icons.ttf", "\ue001\U000f0001"),
        ], list(group.segment("Tiếng Việt ⬅️😀\u200d🙂\ue001\U000f0001")))

    def test_narrow_python_surrogates_keep_supplementary_private_icons(self):
        ns = self.native.namespace
        ns["emoji_font"] = "emoji-fixture.ttf"
        group = ns["language_font"]("icons.ttf", {})
        self.assertEqual([("emoji-fixture.ttf", "\ud83d\ude00"),
                          ("icons.ttf", "\udb80\udc01")],
                         list(group.segment("\ud83d\ude00\udb80\udc01")))

    @unittest.skipUnless(pathlib.Path("C:/Windows/Fonts/segoeui.ttf").exists(), "Windows fonts required")
    def test_actual_windows_cmaps_match_selected_production_faces_for_twenty_targets(self):
        try:
            from fontTools.ttLib import TTFont
        except ImportError:
            self.skipTest("fontTools is required for independent cmap validation")
        ns = self.native.namespace
        ns.update(latin_font="segoeui.ttf", symbol_font="seguisym.ttf", emoji_font="seguiemj.ttf")
        samples = {
            "zh-CN": "中文字体汉语测试", "zh-TW": "繁體中文臺灣國語測試", "en": "English text",
            "ja": "日本語かなカナ文字", "ru": "Привет русский язык", "ko": "한국어 한글 테스트",
            "de": "Grüße Straße", "fr": "École cœur français", "es": "Español ¿Qué?", "it": "Città più",
            "pt": "Coração ação", "pl": "Zażółć gęślą jaźń", "cs": "Příliš žluťoučký kůň",
            "nl": "Geëerd België", "tr": "İstanbul ışık şğçöü", "vi": "Tiếng Việt Đặng Nguyễn ắộễ",
            "ms": "Bahasa Melayu", "id": "Bahasa Indonesia", "tl": "Wikang Filipino", "uk": "Українська їєґі",
        }
        faces = {}
        def real_cmap(path):
            path = pathlib.Path(path)
            if path not in faces:
                with TTFont(path, fontNumber=0, lazy=True) as face:
                    faces[path] = {point for point, glyph in face.getBestCmap().items() if face.getGlyphID(glyph) != 0}
            return faces[path]
        for target, sample in samples.items():
            ns["font"] = {"ja": "YuGothR.ttc", "ko": "malgun.ttf"}.get(target,
                             "msyh.ttc" if target.startswith("zh") else "segoeui.ttf")
            ns["font_caches"]().routes.clear()
            text = sample + " a\u0301e\u0302o\u031b\u0323 ⬅️↔…✓😀🙂💬\ue001"
            parts = list(ns["NativeFontGroup"]("icons.ttf").segment(text))
            self.assertEqual(text, "".join(part for name, part in parts))
            for name, part in parts:
                if name == "icons.ttf":
                    self.assertEqual("\ue001", part)
                    continue
                points = real_cmap(name)
                for character in part:
                    code = ord(character)
                    if character.isspace() or 0xfe00 <= code <= 0xfe0f:
                        continue
                    with self.subTest(target=target, font=name, code="U+%04X" % code):
                        self.assertIn(code, points)
                        self.assertTrue(ns["installed_has_character"](pathlib.Path(name).name, code))
        cache = ns["font_caches"]()
        self.assertLessEqual(len(cache.cmaps), 32)
        self.assertLessEqual(cache.bytes, 4 * 1024 * 1024)
        self.assertLessEqual(len(cache.routes), 2048)

    @unittest.skipUnless(pathlib.Path("C:/Windows/Fonts/segoeui.ttf").exists(), "Windows fonts required")
    def test_missing_preferred_glyph_falls_back_and_all_caches_are_bounded(self):
        ns = self.native.namespace
        ns.update(font="segoeui.ttf", latin_font="segoeui.ttf", symbol_font="seguisym.ttf", emoji_font="seguiemj.ttf")
        selected = ns["character_font"](ord("中"))
        self.assertNotEqual("segoeui.ttf", selected)
        self.assertTrue(ns["installed_has_character"](selected, ord("中")))
        # The noncharacter must not become a false-positive glyph or grow the
        # diagnostic set unboundedly when a screen creates new uncommon text.
        logger = mock.Mock()
        ns["_r"].log = logger
        for code in range(0x10000, 0x11000):
            ns["character_font"](code)
        cache = ns["font_caches"]()
        self.assertLessEqual(len(cache.routes), 2048)
        self.assertLessEqual(len(cache.missing), 128)
        self.assertLessEqual(logger.call_count, 128)
        self.assertFalse(ns["installed_has_character"]("segoeui.ttf", 0x10ffff))

    @unittest.skipUnless(pathlib.Path("C:/Windows/Fonts/arial.ttf").exists(), "Windows fonts required")
    def test_format_four_and_twelve_membership_matches_independent_fonttools(self):
        try:
            from fontTools.ttLib import TTFont
        except ImportError:
            self.skipTest("fontTools is required for independent cmap validation")
        ns = self.native.namespace
        formats = set()
        for name in ("arial.ttf", "tahoma.ttf", "segoeui.ttf", "msyh.ttc", "seguisym.ttf", "seguiemj.ttf"):
            path = pathlib.Path("C:/Windows/Fonts") / name
            if not path.exists():
                continue
            with TTFont(path, fontNumber=0, lazy=True) as face:
                covered = {point for point, glyph in face.getBestCmap().items() if face.getGlyphID(glyph) != 0}
            formats.add(ns["installed_cmap"](name)[0])
            probes = covered | {0x378, 0xffff, 0x10ffff, 0x1f600, 0x4e2d, 0x1ebf}
            for code in probes:
                actual = ns["installed_has_character"](name, code)
                if actual != (code in covered):
                    self.fail("%s U+%04X cmap=%s actual=%s" % (name, code, code in covered, actual))
        self.assertEqual({4, 12}, formats)

    @unittest.skipUnless(pathlib.Path("C:/Windows/Fonts/segoeui.ttf").exists(), "Windows fonts required")
    def test_missing_windows_cjk_falls_back_to_verified_deployed_font(self):
        work = native_helpers.ROOT.parent / "work" / "font-fallback-tests"
        work.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as directory:
            root = pathlib.Path(directory)
            system = root / "system"
            deployed = root / "game" / "fonts" / "live_translator"
            system.mkdir()
            deployed.mkdir(parents=True)
            shutil.copyfile("C:/Windows/Fonts/segoeui.ttf", system / "segoeui.ttf")
            shutil.copyfile(native_helpers.ROOT / "third_party" / "NativeTranslationFont" / "NotoSansCJKsc-Regular.otf",
                            deployed / "NotoSansCJKsc-Regular.otf")
            ns = self.native.namespace
            ns.update(_font_dir=str(system), font="segoeui.ttf", latin_font="segoeui.ttf",
                      symbol_font=None, emoji_font=None)
            ns["_r"].config.gamedir = str(root / "game")
            selected = ns["character_font"](ord("中"))
            self.assertEqual("fonts/live_translator/NotoSansCJKsc-Regular.otf", selected)
            self.assertTrue(ns["installed_has_character"](selected, ord("中")))
            group = ns["NativeFontGroup"]("icons.ttf")
            self.assertEqual([("fonts/live_translator/NotoSansCJKsc-Regular.otf", "中"),
                              ("icons.ttf", "\ue001")], list(group.segment("中\ue001")))


if __name__ == "__main__":
    unittest.main()
