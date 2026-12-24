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
