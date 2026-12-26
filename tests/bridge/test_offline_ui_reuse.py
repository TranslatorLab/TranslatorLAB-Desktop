"""Exercise the production screen hook with a partial offline cache."""
import os
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from test_bridge_static import force_cache_poll, load_bridge_class, write_cache


class Text:
    def __init__(self, value):
        self.text = [value]
        self.text_parameter = ["[current_title]"]
        self._location = ("game/notice.rpy", 47)

    def set_text(self, text, scope=None, substitute=False, update=True):
        self.text = self.text_parameter = [text]
        return True


class OfflineUiReuseTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.cache = Path(folder.name) / "translations.json"
        self.prefs = SimpleNamespace(language="english")
        self.raw = "O que vemos"
        self.english = "What we see"
        self.table = {self.raw: self.english}
        self.history = []
        self.history_shown = False

    def bridge(self, mode, entries):
        keys = {"\x1e".join((mode, "zh-CN", kind, "renpy-native-v1:ZW5nbGlzaA==:", text)): value
                for kind, text, value in entries}
        write_cache(self.cache, keys, revision=1)
        ns, cls = load_bridge_class()
        ns["renpy"] = SimpleNamespace(
            predicting=lambda: False, game=SimpleNamespace(preferences=self.prefs),
            store=SimpleNamespace(_history_list=self.history),
            get_screen=lambda name: True if name == "history" and self.history_shown else None,
            translation=SimpleNamespace(
                translate_string=lambda text, language: self.table.get(text, text) if language == "english" else text))
        with patch.dict(os.environ, {
                "EN_CN_LT_CACHE_PATH": str(self.cache), "EN_CN_LT_DISCOVERY_MODE": "directory",
                "EN_CN_LT_PORT": "38123", "EN_CN_LT_TARGET_LANGUAGE": "zh-CN",
                "EN_CN_LT_TRANSLATION_MODE": "offline",
                "EN_CN_LT_SOURCE_RENPY_LANGUAGE": "english", "EN_CN_LT_SOURCE_LANGUAGE": mode,
                "EN_CN_LT_AUTO_SOURCE": "en" if mode == "auto" else "",
        }, clear=True):
            b = cls()
        b.enabled = True
        b.ui_text_original_set_text = Text.set_text
        return b

    def test_interpolated_latin_base_label_uses_cached_english_key(self):
        for mode in ("en", "auto"):
            with self.subTest(mode=mode):
                b = self.bridge(mode, [("ui", self.english, "我们所见")])
                widget = Text(self.raw)
                with patch.object(b, "_report_capture") as capture, patch.object(b, "_request") as request:
                    b._observe_ui_widget(widget)
                self.assertEqual(["我们所见"], widget.text)
                self.assertEqual(["[current_title]"], widget.text_parameter)
                self.assertEqual(("ui", self.english), capture.call_args.args[:2])
                request.assert_not_called()

    def test_explicit_english_requires_active_layer_preserved_controls_and_one_lookup(self):
        b = self.bridge("en", [])
        self.table[self.english] = "Another heading"
        self.assertEqual(self.english, b._source_layer_menu_text(self.raw))
        for value in ("See [name]", "{i}Look{/i}", "查看", ""):
            self.table[self.raw] = value
            self.assertEqual(self.raw, b._source_layer_visible_text(self.raw))
        self.table[self.raw] = self.english
        for language in (None, "portuguese", "en"):
            self.prefs.language = language
            self.assertEqual(self.raw, b._source_layer_visible_text(self.raw))
        self.prefs.language = b.source_renpy_language = "custom"
        engine = b._observe_ui_widget.__globals__["renpy"]
        with patch.object(engine.translation, "translate_string", return_value="Different") as translate:
            self.assertEqual(self.raw, b._source_layer_visible_text(self.raw))
            translate.assert_not_called()

    def test_preformatted_page_caption_uses_offline_numeric_field_without_requeue(self):
        for lang in ("en", "auto"):
            b = self.bridge(lang, [("ui", "Page {}", "第 {} 页"), ("ui", "Page 3", "第三页")])
            self.assertEqual("第三页", b._cached_ui("Page 3"))
            self.assertEqual("第 002 页", b._cached_ui("Page 002"))
            self.assertIsNone(b._cached_ui("Page two"))
            widget = Text("Page 24")
            with patch.object(b, "_report_capture") as capture, patch.object(b, "_request") as request:
                b._observe_ui_widget(widget)
            self.assertEqual(["第 24 页"], widget.text)
            capture.assert_not_called()
            request.assert_not_called()

    def test_anonymous_numeric_field_cannot_infer_extra_slots_or_markup(self):
        b = self.bridge("auto", [])
        for src, translated in (("{}", "第 {} 页"), ("Page {}", "页"), ("Page {}", "页{0}"),
                                ("Page {}", "第 {} 页{}"), ("Page {}", "[name] 页{}"),
                                ("Page {b}{}{/b}", "页{}"), ("Page {} {}", "页{} {}")):
            self.assertIsNone(b._compile_ui_numeric_template(src, translated))

    def test_history_hit_does_not_schedule_ui_or_move_story_and_follows_edits(self):
        self.history_shown = True
        self.history.append(SimpleNamespace(what=self.english))
        b = self.bridge("en", [("dialogue", self.english, "我们所见")])
        widget = Text(self.english)
        with patch.object(b, "_record_runtime_progress") as progress, \
                patch.object(b, "_report_capture") as capture, patch.object(b, "_request") as request:
            b._observe_ui_widget(widget)
            self.assertEqual(["我们所见"], widget.text)
            b.ui_bindings[id(widget)]["next_capture_at"] = 0
            b._heartbeat_visible_untranslated()
            write_cache(self.cache, {b._cache_key("dialogue", self.english): "我们看到的东西"}, revision=2)
            self.assertTrue(force_cache_poll(b))
            b._apply_ui_cache_reload()
            self.assertEqual(["我们看到的东西"], widget.text)
            progress.assert_not_called()
            capture.assert_not_called()
            request.assert_not_called()

    def test_history_preserves_ui_precedence_and_never_borrows_menu_or_unrelated_prose(self):
        self.history.append(SimpleNamespace(what=self.english))
        for shown, kind, has_ui in ((False, "dialogue", False), (True, "menu", False),
                                     (True, "dialogue", True)):
            with self.subTest(shown=shown, kind=kind, has_ui=has_ui):
                self.history_shown = shown
                entries = [(kind, self.english, "某段文字")]
                if has_ui:
                    entries.append(("ui", self.english, "界面文字"))
                b = self.bridge("en", entries)
                widget = Text(self.english)
                with patch.object(b, "_report_capture") as capture, patch.object(b, "_request") as request:
                    b._observe_ui_widget(widget)
                self.assertEqual(("ui", self.english), capture.call_args.args[:2])
                self.assertEqual(["界面文字" if has_ui else self.english], widget.text)
                self.assertEqual(not has_ui, request.called)
