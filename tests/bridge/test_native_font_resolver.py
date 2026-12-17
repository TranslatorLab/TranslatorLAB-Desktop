"""Function-level regression of the real generated native-font template.

The Ren'Py modules are isolated doubles. Actual engine rendering and glyph
pixels are verified separately; these tests exercise preparation and ownership.
"""

import gc
import pathlib
import re
import sys
import textwrap
import types
import unittest
import weakref
from unittest import mock


ROOT = pathlib.Path(__file__).resolve().parents[2]
TEMPLATE_SOURCE = ROOT / "src" / "EnCn.LiveTranslator.Core" / "RenPyLanguageSupport.cs"


def native_template_python():
    source = TEMPLATE_SOURCE.read_text(encoding="utf-8")
    template = source.split('private const string MenuTemplate = """', 1)[1]
    match = re.search(
        r"^        init -900 python in _lt_native_languages:\n(.*?)"
        r"(?=^        init 910 python in _lt_native_languages:)",
        template, re.MULTILINE | re.DOTALL,
    )
    if match is None:
        raise AssertionError("The real native-language init block was not found.")
    return textwrap.dedent(match.group(1))


class NativeFontResolverTests(unittest.TestCase):
    def setUp(self):
        aliases = {"heading": "system-heading-font", "heading-chain": "heading"}
        replacements = {("body.ttf", True, False): ("body-bold.ttf", False, False)}

        class FontGroup:
            def __init__(self):
                self.map = {}
                self.char_map = {}

            def add(self, font, start, end):
                # The real Ren'Py API rejects aliases here. Installing mappings
                # for all original font filenames must not silently break it.
                if font in aliases:
                    raise ValueError("FontGroup do not accept font aliases.")
                if start is None:
                    self.map.setdefault(None, font)
                else:
                    for code in range(start, end + 1):
                        self.map.setdefault(code, font)
                return self

            def remap(self, source, target):
                # Ren'Py 7.4+/8 apply these mappings before font selection.
                self.char_map.setdefault(ord(source) if isinstance(source, str) else source,
                                         ord(target) if isinstance(target, str) else target)
                return self

            def segment(self, text):
                text = "".join(chr(self.char_map.get(ord(character), ord(character))) for character in text)
                for character in text:
                    yield self.map.get(ord(character), self.map.get(None)), character

        class TextSegment:
            def __init__(self, source=None):
                if source is not None:
                    self.__dict__.update(source.__dict__)
                else:
                    self.font = "body.ttf"
                    self.size = 32
                    self.color = (255, 255, 255, 255)
                    self.cps = 7
                    self.default_font = False

            def subsegment(self, text):
                if not isinstance(self.font, FontGroup):
                    yield self, text
                    return
                for font, part in self.font.segment(text):
                    segment = TextSegment(self)
                    segment.font = font
                    yield segment, part

        self.FontGroup = FontGroup
        self.TextSegment = TextSegment
        self.preferences = types.SimpleNamespace(language=None)
        self.styles = {
            ("declared",): types.SimpleNamespace(properties=[
                {"font": "external-system-font", "size": 32},
                {"hover_font": "1@collections/faces.ttc", "color": "#fff"},
            ]),
        }
        self.files = ["body.ttf", "archived/fonts/heading.OTF", "collections/faces.ttc", "movie.webm", None]
        self.config = types.SimpleNamespace(
            font_name_map=aliases,
            font_replacement_map=replacements,
            always_shown_screens=[],
            interact_callbacks=[],
            change_language_callbacks=[],
            translate_clean_stores=["gui"],
            quit_callbacks=[],
        )
        exports = types.ModuleType("renpy.exports")
        exports.list_files = mock.Mock(side_effect=lambda common=False: list(self.files))
        exports.known_languages = lambda: ["schinese"]
        renpy = types.ModuleType("renpy")
        renpy.config = self.config
        renpy.game = types.SimpleNamespace(preferences=self.preferences)
        renpy.style = types.SimpleNamespace(styles=self.styles)
        renpy.exports = exports
        store = types.ModuleType("store")
        store.FontGroup = FontGroup
        text_module = types.ModuleType("renpy.text.text")
        text_module.TextSegment = TextSegment
        text_package = types.ModuleType("renpy.text")
        text_package.text = text_module
        renpy.text = text_package
        patcher = mock.patch.dict(sys.modules, {
            "renpy": renpy, "renpy.exports": exports, "store": store,
            "renpy.text": text_package, "renpy.text.text": text_module,
        })
        patcher.start()
        self.addCleanup(patcher.stop)
        self.namespace = {"__name__": "native_font_template_under_test"}
        exec(compile(native_template_python(), str(TEMPLATE_SOURCE), "exec"), self.namespace)
        self.namespace["managed_languages"].add("schinese")
        self.exports = exports
        self.renpy = renpy
        self.native_font = self.namespace["font"]

    def test_script_routing_requires_actual_glyph_and_reuses_cache(self):
        ns = self.namespace
        for text, face in (("हिन्दीमराठीবাংলাગુજરાતીதமிழ்తెలుగు", "Nirmala.ttc"),
                           ("ខ្មែរไทย", "LeelawUI.ttf"), ("မြန်မာဘာသာ", "mmrtext.ttf"),
                           ("བོད་ཡིག", "himalaya.ttf")):
            probe = mock.Mock(side_effect=lambda name, code: name == face)
            ns["installed_has_character"] = probe
            for ch in text:
                self.assertEqual(face, ns["character_font"](ord(ch)))
            count = probe.call_count
            for ch in text:
                self.assertEqual(face, ns["character_font"](ord(ch)))
            self.assertEqual(count, probe.call_count)

    def test_missing_script_face_continues_fallback_and_preserves_original_if_no_match(self):
        ns = self.namespace
        ns["installed_has_character"] = lambda name, code: name == "Nirmala.ttf"
        self.assertEqual("Nirmala.ttf", ns["character_font"](ord("क")))
        ns["installed_has_character"] = lambda name, code: False
        self.assertEqual(self.native_font, ns["character_font"](ord("ब")))
        self.assertIn(ord("ब"), ns["font_caches"]().missing)
        self.assertEqual((), ns["script_candidates"](ord("界")))

    def test_bundled_fonts_do_not_expose_at_in_game_path_to_face_index_parser(self):
        ns = self.namespace
        ns["_r"].config.gamedir = "C:/Games/@creator/game"
        ns["installed_cmap"] = lambda name: True
        group = ns["NativeFontGroup"]("original.ttf")
        for face in ("fonts/live_translator/NotoSansCJKsc-Regular.otf", "fonts/live_translator/NotoSans-Regular.ttf"):
            self.assertIn("@", ns["font_location"](face))
            self.assertEqual([(face, "a")], list(group.source_segments(face, "a")))
        ns["_font_dir"] = "C:/Windows/Fonts"
        self.assertEqual([("C:/Windows/Fonts/Nirmala.ttc", "क")],
                         list(group.source_segments("Nirmala.ttc", "क")))

    def install(self):
        self.namespace["prepare_font_inventory"]()
        self.namespace["install_font_resolver"]()

    def gui_loader(self):
        def load(name, *args, **kwargs):
            load.calls(name, *args, **kwargs)
            return name

        def loadable(name, *args, **kwargs):
            loadable.calls(name, *args, **kwargs)
            return name in {"gui.rpy", "gui/english/button.png", "gui/french/button.png",
                            "gui/schinese/own.png", "gui/english/own.png"}

        load.calls = mock.Mock()
        loadable.calls = mock.Mock()
        self.renpy.loader = types.SimpleNamespace(load=load, loadable=loadable)
        self.namespace["asset_languages"]["schinese"] = "english"
        self.namespace["install_gui_asset_fallback"]()
        return self.renpy.loader, load, loadable

    def test_gui_fallback_preserves_loader_arguments_and_native_assets(self):
        loader, load, loadable = self.gui_loader()
        self.assertEqual("gui/english/button.png", loader.load("gui/schinese/button.png"))
        self.assertTrue(loader.loadable("gui/schinese/button.png", directory=None, tl=True))
        self.assertEqual("gui/schinese/own.png", loader.load("gui/schinese/own.png"))
        self.assertEqual("gui/schinese/../button.png", loader.load("gui/schinese/../button.png"))
        loader.load("gui/schinese/button.png", False)
        load.calls.assert_called_with("gui/schinese/button.png", False)
        loader.loadable("gui/schinese/button.png", directory="gui")
        loadable.calls.assert_called_with("gui/schinese/button.png", directory="gui")
        loader.loadable("gui/schinese/button.png", tl=False)
        loadable.calls.assert_called_with("gui/schinese/button.png", tl=False)

    def test_gui_hooks_survive_store_reset_and_rebind_to_new_registrations(self):
        loader, original_load, original_loadable = self.gui_loader()
        old_load, old_loadable = loader.load, loader.loadable
        self.namespace["install_gui_asset_fallback"]()
        self.assertIs(old_load, loader.load)
        self.assertEqual(1, len(self.config.quit_callbacks))

        self.namespace.clear()
        self.assertTrue(loader.loadable("gui.rpy", directory=None, tl=True))
        self.assertFalse(loader.loadable("gui/schinese/button.png"))
        self.assertEqual("gui/schinese/button.png", loader.load("gui/schinese/button.png"))

        exec(compile(native_template_python(), str(TEMPLATE_SOURCE), "exec"), self.namespace)
        self.namespace["managed_languages"].add("schinese")
        self.namespace["asset_languages"]["schinese"] = "french"
        self.namespace["install_gui_asset_fallback"]()
        self.assertIs(loader.load._lt_native_gui_hook[1], original_load)
        self.assertIs(loader.loadable._lt_native_gui_hook[1], original_loadable)
        self.assertFalse(old_loadable("gui/schinese/button.png"))
        self.assertEqual("gui/french/button.png", loader.load("gui/schinese/button.png"))
        # Cleanup from an earlier generation cannot remove the current hooks.
        self.config.quit_callbacks[0]()
        self.assertTrue(loader.loadable("gui/schinese/button.png"))

    def test_quit_restores_only_hooks_still_owned_by_the_translator(self):
        loader, _, original_loadable = self.gui_loader()
        foreign_load = mock.Mock()
        loader.load = foreign_load
        self.config.quit_callbacks[0]()
        self.assertIs(foreign_load, loader.load)
        self.assertIs(original_loadable, loader.loadable)

    def test_latin_fallback_covers_extended_letters_and_keeps_cjk_and_private_icons(self):
        self.namespace["latin_font"] = "fonts/live_translator/NotoSans-Regular.ttf"
        group = self.namespace["language_font"]("icons-and-text.ttf", {})
        self.assertEqual([
            (self.namespace["latin_font"], "Ÿąćїивет"),
            (self.native_font, "中文"), ("icons-and-text.ttf", "\ue001"),
            (self.namespace["latin_font"], "e\u0301"),
        ], list(group.segment("Ÿąćїивет中文\ue001e\u0301")))

    def test_latin_fallback_does_not_change_the_original_language_path(self):
        self.namespace["latin_font"] = "fonts/live_translator/NotoSans-Regular.ttf"
        self.install()
        self.preferences.language = None
        segment = self.TextSegment()
        self.assertEqual([("body.ttf", "Hello Ÿ\ue001")],
            [(part.font, text) for part, text in segment.subsegment("Hello Ÿ\ue001")])

    def test_non_private_inputs_remapped_to_private_icons_keep_original_font_and_mapping(self):
        self.install()
        self.preferences.language = "schinese"
        original = (self.FontGroup().add("body.ttf", None, None)
                    .add("icons.ttf", 0xe001, 0xe002)
                    .add("supplementary-icons.ttf", 0xf0001, 0xf0001)
                    .remap("A", 0xe001).remap("B", 0xf0001))
        maps = (original.map.copy(), original.char_map.copy())
        segment = self.TextSegment()
        segment.font = original
        text = "A中文B\ue002"
        self.assertEqual([("icons.ttf", "\ue001"), (self.native_font, "中文"),
                          ("supplementary-icons.ttf", "\U000f0001"), ("icons.ttf", "\ue002")],
                         [(part.font, value) for part, value in segment.subsegment(text)])
        self.assertIs(segment.font, original)
        self.assertEqual(maps, (original.map, original.char_map))
        self.preferences.language = None
        self.assertEqual(list(original.segment(text)),
                         [(part.font, value) for part, value in segment.subsegment(text)])

    def test_non_private_remap_target_is_kept_without_replacing_unmapped_translation_text(self):
        self.preferences.language = "schinese"
        original = (self.FontGroup().add("body.ttf", None, None)
                    .add("math.ttf", 0x2212, 0x2212).remap("-", 0x2212))
        native = self.namespace["language_font"](original, {})
        self.assertEqual([("math.ttf", "−"), (self.native_font, "中文")],
                         list(native.segment("-中文")))

    def test_startup_inventory_prepares_archives_aliases_and_declared_external_fonts_once(self):
        original_aliases = self.config.font_name_map.copy()
        original_properties = [dict(values) for values in self.styles[("declared",)].properties]
        prepare = self.namespace["prepare_font_inventory"]
        prepare()
        self.assertEqual(
            ("archived/fonts/heading.OTF", "body.ttf", "collections/faces.ttc"),
            prepare.paths,
        )
        self.assertTrue({"body.ttf", "archived/fonts/heading.OTF", "collections/faces.ttc",
                         "system-heading-font", "external-system-font", "1@collections/faces.ttc"}
                        .issubset(prepare.groups))
        self.assertNotIn("movie.webm", prepare.groups)
        self.assertEqual(original_aliases, self.config.font_name_map)
        self.assertEqual(original_properties, self.styles[("declared",)].properties)
        prepare()
        self.exports.list_files.assert_called_once_with(common=True)

    def test_registry_cap_does_not_disable_a_new_font_after_overflow(self):
        self.install()
        prepare = self.namespace["prepare_font_inventory"]
        resolve = self.namespace["language_font"]
        for index in range(2200):
            resolve("runtime/font-%d.ttf" % index, prepare.groups)
        self.assertEqual(2048, len(prepare.groups))
        overflow = resolve("runtime/overflow.ttf", prepare.groups)
        self.assertEqual([(self.native_font, "中文"), ("runtime/overflow.ttf", "\ue001")],
                         list(overflow.segment("中文\ue001")))
        self.assertEqual(2048, len(prepare.groups))

    def test_dynamic_font_groups_are_released_after_segmentation_and_keep_private_glyphs(self):
        self.install()
        self.preferences.language = "schinese"
        initial_size = len(self.namespace["prepare_font_inventory"].groups)

        def transient_group():
            original = self.FontGroup().add("icons.otf", None, None)
            reference = weakref.ref(original)
            segment = self.TextSegment()
            segment.font = original
            rendered = list(segment.subsegment("中\ue001\U000f0001"))
            self.assertEqual([(self.native_font, "中"), ("icons.otf", "\ue001"),
                              ("icons.otf", "\U000f0001")],
                             [(part.font, text) for part, text in rendered])
            return reference

        references = [transient_group() for unused in range(100)]
        gc.collect()
        self.assertTrue(all(reference() is None for reference in references))
        self.assertEqual(initial_size, len(self.namespace["prepare_font_inventory"].groups))
        # The original file path remains legal for newly constructed game groups.
        self.assertEqual("body.ttf", self.FontGroup().add("body.ttf", None, None).map[None])

    def test_managed_language_copies_only_segment_and_switching_back_delegates_unchanged(self):
        self.install()
        name_map = self.config.font_name_map
        replacement_map = self.config.font_replacement_map
        maps_before = (name_map.copy(), replacement_map.copy())
        segment = self.TextSegment()
        original = vars(segment).copy()
        self.assertIs(segment, list(segment.subsegment("English"))[0][0])
        self.preferences.language = "schinese"
        result = list(segment.subsegment("中\ue001"))
        self.assertEqual([(self.native_font, "中"), ("body.ttf", "\ue001")],
                         [(part.font, text) for part, text in result])
        self.assertIsNot(segment, result[0][0])
        self.assertEqual({key: value for key, value in original.items() if key != "font"},
                         {key: value for key, value in vars(result[0][0]).items() if key != "font"})
        self.assertEqual(original, vars(segment))
        for language in (None, "another_translation"):
            self.preferences.language = language
            self.assertIs(segment, list(segment.subsegment("English"))[0][0])
        self.assertIs(name_map, self.config.font_name_map)
        self.assertIs(replacement_map, self.config.font_replacement_map)
        self.assertEqual(maps_before, (name_map, replacement_map))

    def test_repeated_install_and_native_group_alias_do_not_nest_resolvers(self):
        self.install()
        wrapper = self.TextSegment.subsegment
        self.namespace["install_font_resolver"]()
        self.assertIs(wrapper, self.TextSegment.subsegment)
        native = self.namespace["language_font"]("body.ttf", {})
        self.config.font_name_map["native-ready"] = native
        self.assertIs(native, self.namespace["language_font"]("native-ready", {}))
        self.preferences.language = "schinese"
        segment = self.TextSegment()
        segment.font = native
        with mock.patch.object(self.TextSegment, "__init__", side_effect=self.TextSegment.__init__) as copied:
            # No adaptation copy should be created for an already-native group;
            # use an empty string to avoid the engine's normal output copies.
            self.assertEqual([], list(segment.subsegment("")))
            copied.assert_not_called()

    def test_bundled_chinese_gets_choice_and_inline_fonts_without_claiming_language_ownership(self):
        self.install()
        self.namespace['font_languages'].add('cn')
        self.preferences.language = 'cn'
        segment = self.TextSegment()
        for original_font, text in (('linux-libertine-display-regular.ttf', '干扰'),
                                    ('gabriola.ttf', '继续走'), ('runtime/inline-font.ttf', '中文\ue001')):
            with self.subTest(font=original_font):
                segment.font = original_font
                result = list(segment.subsegment(text))
                self.assertEqual(self.native_font, result[0][0].font)
                self.assertEqual(text, ''.join(part for _, part in result))
                self.assertEqual(original_font, segment.font)
                if '\ue001' in text:
                    self.assertEqual(original_font, result[-1][0].font)
        self.assertNotIn('cn', self.namespace['managed_languages'])
        self.namespace['apply_style_fonts']()
        properties = self.styles[('declared',)]
        self.assertTrue(properties.font._lt_native_font)
        self.assertTrue(properties.hover_font._lt_native_font)
        for language in (None, 'english', 'another_translation'):
            self.preferences.language = language
            self.assertIs(segment, list(segment.subsegment('Original'))[0][0])

    def test_unconfirmed_native_language_is_not_implicitly_relabelled_or_restyled(self):
        self.install()
        self.preferences.language = 'cn'
        segment = self.TextSegment()
        self.assertIs(segment, list(segment.subsegment('中文'))[0][0])
        self.namespace['apply_style_fonts']()
        self.assertFalse(hasattr(self.styles[('declared',)], 'font'))

    def test_legacy_font_group_accepts_integer_interval_without_allocating_a_unicode_map(self):
        class LegacyFontGroup:
            def __init__(self):
                self.patterns = []

            def add(self, font, start, end):
                if not isinstance(start, int):
                    start = ord(start)
                if not isinstance(end, int):
                    end = ord(end)
                self.patterns.append((font, start, end))
                return self

        store = types.ModuleType("store")
        store.FontGroup = LegacyFontGroup
        namespace = {"__name__": "legacy_font_template_under_test"}
        with mock.patch.dict(sys.modules, {"store": store}):
            exec(compile(native_template_python(), str(TEMPLATE_SOURCE), "exec"), namespace)
            native = namespace["NativeFontGroup"]("icons.ttf")
            self.assertEqual([(self.native_font, 0, 0x10ffff)], native.patterns)
            self.assertEqual([(self.native_font, "中文"), ("icons.ttf", "\ue001")],
                             list(native.segment("中文\ue001")))


if __name__ == "__main__":
    unittest.main()
