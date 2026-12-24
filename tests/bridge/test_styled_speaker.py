import os
import types
import unittest
from unittest import mock
from test_bridge_static import load_bridge_class


class StyledSpeakerTests(unittest.TestCase):
    def setUp(self):
        namespace, cls = load_bridge_class()
        with mock.patch.dict(os.environ, {}, clear=True):
            self.bridge = cls()

        class Widget:
            def __init__(self):
                self.text = ["{color=#f90}{i}Alice{/i}{/color}"]
                self.text_parameter = list(self.text)

            def set_text(self, text, *args):
                self.text = [text]
                return True

        self.widget = Widget()
        namespace["renpy"] = types.SimpleNamespace(
            get_widget=lambda screen, key: self.widget if (screen, key) == ("say", "who") else None,
            get_screen=lambda screen: None)
        b = self.bridge
        b.directory_mode = True
        b.current_dialogue = {"speaker_display": "Alice", "source": "We can go now."}
        b.ui_text_original_set_text = Widget.set_text
        b._system_menu_active = lambda: False
        b._native_language_active = lambda: True
        b._observe_screen_menu_widget = lambda widget: False
        b._report_native_language_state = lambda: None
        b._apply_font = lambda widget: None
        b._report_translation_applied = mock.Mock()
        b._record_runtime_source = mock.Mock()
        b._record_runtime_progress = mock.Mock()
        b._report_capture = mock.Mock()
        b._request = mock.Mock()
        b._eligible_ui_text = lambda text: bool(text)

    def test_name_request_and_late_reload_use_plain_key_and_keep_all_wrappers(self):
        b = self.bridge
        b.cache[b._cache_key("ui", "Alice")] = "界面文字"
        b._observe_ui_widget(self.widget)
        self.assertEqual(("name", "Alice"), b._request.call_args[0][:2])
        self.assertEqual(("name", "Alice"), b._record_runtime_progress.call_args[0][:2])
        self.assertEqual(("name", "Alice"), b._report_capture.call_args[0][:2])
        b.cache[b._cache_key("name", "Alice")] = "爱丽丝"
        b._apply_ui_cache_reload()
        self.assertEqual(["{color=#f90}{i}爱丽丝{/i}{/color}"], self.widget.text)
        self.assertEqual(["{color=#f90}{i}Alice{/i}{/color}"], self.widget.text_parameter)
        b.cache[b._cache_key("name", "Alice")] = "艾莉丝"
        b._apply_ui_cache_reload()
        self.assertEqual(["{color=#f90}{i}艾莉丝{/i}{/color}"], self.widget.text)

    def test_exact_styled_name_wins_over_plain_and_alias_cannot_insert_tags(self):
        b = self.bridge
        original = self.widget.text[0]
        b.cache[b._cache_key("name", original)] = "{color=#f90}{i}艾莉丝{/i}{/color}"
        b.cache[b._cache_key("name", "Alice")] = "爱丽丝"
        b._observe_ui_widget(self.widget)
        b._request.assert_not_called()
        self.assertEqual(["{color=#f90}{i}艾莉丝{/i}{/color}"], self.widget.text)
        self.assertEqual(original, b.ui_bindings[id(self.widget)]["source"])
        self.assertFalse(b._apply_ui_binding(b.ui_bindings[id(self.widget)], "{a=jump:x}单击{/a}"))

    def test_custom_screen_needs_current_speaker_and_safe_style_only(self):
        b = self.bridge
        self.assertIsNone(b._speaker_source(object(), "{i}Options{/i}"))
        self.assertEqual(("Alice", "{i}", "{/i}"), b._speaker_source(object(), "{i}Alice{/i}"))
        for source in ("{i}[who]{/i}", "{color=[color]}Alice{/color}", "{i}A{b}lice{/b}{/i}",
                       "{alpha=0}Alice{/alpha}", "{a=jump:route}Alice{/a}", "Alice{w}", "{i}Alice"):
            self.assertIsNone(b._speaker_source(self.widget, source))
        b.current_dialogue = None
        self.assertIsNone(b._speaker_source(self.widget, "{i}Alice{/i}"))

    def test_static_speaker_icons_and_outer_style_share_the_plain_cache_key(self):
        b = self.bridge
        del b._eligible_ui_text  # exercise the real filter, including an image path
        for name, value in (("John", "约翰"), ("Rachel", "瑞秋"), ("Sera Thinking", "塞拉的心声")):
            b.cache[b._cache_key("name", name)] = value
        b.cache_by_text = b._build_cache_by_text(b.cache)
        for source, name, expected in (
                ("John {image=th}", "John", "约翰 {image=th}"),
                ("John  {image=sh} ", "John", "约翰  {image=sh} "),
                ("{i}John{/i} {image=ah}", "John", "{i}约翰{/i} {image=ah}"),
                ("{i}John {image=zh}{/i}", "John", "{i}约翰 {image=zh}{/i}"),
                ("Rachel {image=images/emojiredheart.png}", "Rachel", "瑞秋 {image=images/emojiredheart.png}"),
                ("{i}Sera Thinking{/i}", "Sera Thinking", "{i}塞拉的心声{/i}")):
            with self.subTest(source=source):
                b._invalidate_ui_binding(self.widget)
                self.widget.text = self.widget.text_parameter = [source]
                b.current_dialogue["speaker_display"] = source
                b._observe_ui_widget(self.widget)
                self.assertEqual([expected], self.widget.text)
                self.assertEqual([source], self.widget.text_parameter)
                self.assertEqual(("name", name), b._report_capture.call_args[0][:2])
                self.assertEqual(name, b.ui_bindings[id(self.widget)]["source"])
        b._request.assert_not_called()

    def test_icon_miss_requests_only_the_plain_speaker_then_restores_the_suffix(self):
        b = self.bridge
        source = "John {image=th}"
        self.widget.text = self.widget.text_parameter = [source]
        b.cache[b._cache_key("ui", "John")] = "界面文字"
        b._observe_ui_widget(self.widget)
        self.assertEqual(("name", "John"), b._request.call_args[0][:2])
        b._store_cached("name", "JOHN", "约翰")
        b._apply_ui_cache_reload()
        self.assertEqual(["约翰 {image=th}"], self.widget.text)
        self.assertEqual([source], self.widget.text_parameter)
        b.cache[b._cache_key("name", source)] = "强尼 {image=th}"
        self.assertEqual((source, "", ""), b._speaker_source(self.widget, source))

    def test_icon_alias_requires_a_static_suffix_and_a_confirmed_speaker(self):
        b = self.bridge
        self.assertIsNone(b._speaker_source(object(), "John {image=th}"))
        for text in ("John {image=[icon]}", "John {image=../x.png}", "John {image=C:/x.png}",
                     "John {image=https://example.org/x.png}", "John {image=th} Smith",
                     "John{w} {image=th}", "John {image=th}{image=hh}", "{image=th}",
                     "{a=jump:place}John{/a} {image=th}"):
            self.assertIsNone(b._speaker_source(self.widget, text), text)

    def test_italic_aside_keeps_the_closing_mark_outside_the_style(self):
        b = self.bridge
        del b._eligible_ui_text
        original = "{i}MC (Thinking{/i})"
        label = "MC (Thinking)"
        self.widget.text = self.widget.text_parameter = [original]
        b.cache[b._cache_key("name", label)] = "主角（思考）"
        b._observe_ui_widget(self.widget)
        self.assertEqual(["{i}主角（思考{/i}）"], self.widget.text)
        self.assertEqual(("name", label), b._report_capture.call_args[0][:2])
        for value, expected in (("主角 (思考)", "{i}主角 (思考{/i})"), ("主角心声", "{i}主角心声{/i}")):
            b.cache[b._cache_key("name", label)] = value
            b._apply_ui_cache_reload()
            self.assertEqual([expected], self.widget.text)
        self.assertEqual([original], self.widget.text_parameter)
        b._request.assert_not_called()
        for text in ("{i}MC Thinking{/i})", "{i}MC ((Thinking{/i})", "{i}MC ({w}Thinking{/i})"):
            self.assertIsNone(b._speaker_source(self.widget, text), text)

    def test_expanded_speaker_effect_uses_only_the_displayed_name_and_keeps_all_tags(self):
        b = self.bridge
        del b._eligible_ui_text
        parameter = ("{glitch=2.0}{color=#6f5781}{font=[gui.name_text_font]}"
                     "{size=[gui.name_text_size]}[mcname!t]'s wishes{/glitch}")
        prefix = "{glitch=2.0}{color=#6f5781}{font=Font.ttf}{size=24}"
        self.widget.text_parameter = [parameter]
        label = "Jasper's wishes"
        expanded = prefix + label + "{/glitch}"
        self.widget.text = [expanded]
        b.cache[b._cache_key("name", label)] = "贾斯珀的心愿"
        b._observe_ui_widget(self.widget)
        b._request.assert_not_called()
        self.assertEqual([prefix + "贾斯珀的心愿{/glitch}"], self.widget.text)
        self.assertEqual([parameter], self.widget.text_parameter)
        self.assertEqual(("name", label), b._report_capture.call_args[0][:2])
        self.assertIsNone(b._speaker_source(object(), expanded))
        for text in (parameter, expanded.replace("Jasper", "[mcname!t]"),
                     expanded.replace("Font.ttf", "[gui.name_text_font]"),
                     expanded.replace("Font.ttf", "../fonts/font.ttf"),
                     expanded.replace("size=24", "size=[gui.name_text_size]"),
                     expanded.replace("2.0", "random()"), expanded.replace("Jasper", "Jasper{w}"),
                     expanded.replace("Jasper", "{b}Jasper{/b}"), expanded + " and more"):
            self.assertIsNone(b._speaker_source(self.widget, text), text)

    def test_unique_case_alias_follows_live_edits_but_never_crosses_roles(self):
        b = self.bridge
        b.cache[b._cache_key("name", "ALICE")] = "爱丽丝"
        b.cache_by_text = b._build_cache_by_text(b.cache)
        b._observe_ui_widget(self.widget)
        b._request.assert_not_called()
        self.assertEqual(["{color=#f90}{i}爱丽丝{/i}{/color}"], self.widget.text)
        for kind in ("dialogue", "ui", "menu"):
            self.assertIsNone(b._cached(kind, "Alice"))
        b._store_cached("name", "Alice", "艾莉丝")
        self.assertIsNone(b._cached("name", "aLiCe"))
        self.assertEqual("艾莉丝", b._cached("name", "Alice"))
        self.assertEqual("爱丽丝", b._cached("name", "ALICE"))
        b._store_cached("name", "ALICE", "艾莉丝")
        self.assertEqual("艾莉丝", b._cached("name", "aLiCe"))

    def test_case_alias_stays_in_native_layer_and_rejects_unsafe_spellings(self):
        b = self.bridge
        b._native_source_layer = lambda: "english"
        b._store_cached("name", "JOHN", "约翰")
        b._store_cached("name", "STRASSE", "街道")
        b._store_cached("name", "ALICE", "{i}爱丽丝{/i}")
        self.assertEqual("约翰", b._cached("name", "John", "scene"))
        self.assertIsNone(b._cached("name", "Straße"))
        self.assertIsNone(b._cached("name", "Alice"))
        b._native_source_layer = lambda: "alternate"
        self.assertIsNone(b._cached("name", "John"))
        b._store_cached("name", "JOHN", "强尼")
        b.cache_by_text = b._build_cache_by_text(b.cache)
        self.assertEqual("强尼", b._cached("name", "John"))
        b._native_source_layer = lambda: "english"
        b.cache_by_text = b._build_cache_by_text(b.cache)
        self.assertEqual("约翰", b._cached("name", "John"))

    def test_prefix_only_color_preserves_spacing_and_uses_one_complete_speaker_key(self):
        b = self.bridge
        label = "Mr. Lane + Nolan/Elise"
        prefix = "  {color=#Ab12cd}  "
        self.widget.text = [prefix + label + " "]
        b.current_dialogue["speaker_display"] = prefix + label
        self.assertEqual((label, prefix, " "), b._speaker_source(object(), self.widget.text[0]))
        b.cache[b._cache_key("name", "Nolan")] = "诺兰"
        b.cache[b._cache_key("ui", label)] = "界面文字"
        b._observe_ui_widget(self.widget)
        self.assertEqual(("name", label), b._request.call_args[0][:2])
        self.assertEqual(1, b._request.call_count)
        b.cache[b._cache_key("name", label)] = "莱恩先生与诺兰、艾莉丝"
        b._apply_ui_cache_reload()
        self.assertEqual([prefix + "莱恩先生与诺兰、艾莉丝 "], self.widget.text)

    def test_single_inline_color_is_part_of_the_key_but_one_outer_color_is_a_wrapper(self):
        b = self.bridge
        label = "Gill & {color=d9a976}Nora{/color}"
        self.assertEqual((label, "", ""), b._speaker_source(self.widget, label))
        self.assertIsNone(b._speaker_source(object(), label))
        self.assertEqual(("Nora", "{color=d9a976}", "{/color}"),
                         b._speaker_source(self.widget, "{color=d9a976}Nora{/color}"))
        title = "吉尔和{color=d9a976}诺拉{/color}"
        b.cache[b._cache_key("name", label)] = title
        self.widget.text = [label]
        b._observe_ui_widget(self.widget)
        self.assertEqual([title], self.widget.text)

    def test_inline_color_runs_use_one_exact_name_only_on_the_actual_say_widget(self):
        b = self.bridge
        label = "Jill {color=#de1234}&{/color} {color=2244ee}Joy{/color}"
        title = "吉尔{color=#de1234}和{/color}{color=2244ee}乔伊{/color}"
        self.widget.text = [label]
        b.current_dialogue["speaker_display"] = label
        b.cache[b._cache_key("name", "Jill & Joy")] = "合称"
        b.cache[b._cache_key("ui", label)] = "界面文字"
        self.assertIsNone(b._speaker_source(object(), label))
        for invalid in (label + "[extra]", label + "{w}", label + "%s",
                        label[:-1], label.replace("2244ee", "invalid")):
            self.assertIsNone(b._speaker_source(self.widget, invalid))
        b._observe_ui_widget(self.widget)
        self.assertEqual(("name", label), b._request.call_args[0][:2])
        binding = b.ui_bindings[id(self.widget)]
        for invalid in (title.replace("2244ee", "ff00ff"), title + "[extra]", title + "{w}"):
            self.assertFalse(b._apply_ui_binding(binding, invalid))
        self.assertEqual([label], self.widget.text)
        b.cache[b._cache_key("name", label)] = title
        b._apply_ui_cache_reload()
        self.assertEqual([title], self.widget.text)
        b.menu_depth = 1
        self.assertIsNone(b._speaker_source(self.widget, label))
        self.assertFalse(b._apply_ui_binding(binding, title.replace("吉", "姬")))

    def test_prefix_only_color_requires_a_literal_name_and_an_identified_speaker(self):
        b = self.bridge
        self.assertEqual(("Man", "{color=#ff8800}", ""), b._speaker_source(self.widget, "{color=#ff8800}Man"))
        self.assertIsNone(b._speaker_source(object(), "{color=#ff8800}Man"))
        for source in ("{color=#xxx123}Man", "{color=#123}Man", "{color=#ff8800}???",
                       "{color=#ff8800}Man [name]", "{color=#ff8800}Man %(name)s",
                       "{color=#ff8800}Man{w}", "{color=#ff8800}Man\nWoman",
                       "{color=#ff8800}{b}Man{/b}", "{color=#ff8800}Man{color=#ff9900}Woman"):
            self.assertIsNone(b._speaker_source(self.widget, source))
