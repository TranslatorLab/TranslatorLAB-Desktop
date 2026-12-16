"""Native Language actions change source layers without stopping translation."""
import base64
import gc
import os
import pathlib
import tempfile
import types
import unittest
from unittest import mock

from test_bridge_static import load_bridge_class


class NativeLanguageSelectionTests(unittest.TestCase):
    def make_bridge(self):
        namespace, bridge_type = load_bridge_class()
        with mock.patch.dict(os.environ, {
            "EN_CN_LT_PORT": "38123",
            "EN_CN_LT_DISCOVERY_MODE": "directory",
            "EN_CN_LT_NATIVE_LANGUAGE": "live_translator_schinese",
        }, clear=True):
            bridge = bridge_type()
        preferences = types.SimpleNamespace(language=None)
        namespace["renpy"] = types.SimpleNamespace(game=types.SimpleNamespace(preferences=preferences))
        return bridge, preferences

    @staticmethod
    def messages(bridge):
        result = []
        while not bridge.outbound.empty():
            result.append(bridge.outbound.get_nowait())
        return result

    def test_all_native_languages_keep_say_and_menu_wrappers_enabled(self):
        bridge, preferences = self.make_bridge()
        calls = []
        original = lambda *args, **kwargs: calls.append((args, kwargs)) or "original result"
        for language in (None, "russian", "english", "japanese", "live_translator_schinese"):
            preferences.language = language
            result = bridge._make_say_wrapper(original)("Narrator", "Original text.", show_function=object())
            self.assertEqual("original result", result)
            self.assertEqual("Original text.", calls[-1][0][1])
            menu = [("Go forward", object())]
            self.assertIs(menu, bridge._prepare_menu(menu))
            self.assertTrue(bridge.menu_waiting)
            self.assertTrue(bridge._native_language_active())
            self.assertEqual(language, preferences.language)

    def test_late_binding_retires_on_language_change_before_resolving_widget(self):
        bridge, preferences = self.make_bridge()
        bridge._report_native_language_state()
        old = {"language_revision": bridge.language_revision, "widget": object()}
        preferences.language = "english"
        self.assertEqual((False, "stale_language"), bridge._apply_dialogue(old, "翻译"))
        self.assertFalse(bridge._apply_ui_binding(old, "翻译"))
        self.assertTrue(bridge._native_language_active())

    def test_disabled_session_does_not_capture_translate_or_apply_after_native_switch(self):
        bridge, preferences = self.make_bridge()
        bridge._report_native_language_state()
        self.messages(bridge)
        bridge.enabled = False
        preferences.language = "english"
        bridge._dialogue_plan = lambda *args: self.fail("disabled say discovered a source")
        original = lambda *args, **kwargs: "native result"
        self.assertEqual("native result", bridge._make_say_wrapper(original)(None, "Source."))
        menu = [("Continue", object())]
        self.assertIs(menu, bridge._prepare_menu(menu))
        self.assertEqual((False, "disabled"), bridge._apply_dialogue({"widget": object()}, "翻译"))
        self.assertFalse(bridge._apply_ui_binding({"widget": object()}, "翻译"))
        bridge._observe_ui_widget(object())
        bridge._submit_stable_text = lambda: self.fail("disabled session submitted")
        bridge.pump()
        bridge._apply_message(dict(type="translation", id="cache", kind="dialogue",
                                   text="Source.", translation="翻译"))
        self.assertTrue(bridge.outbound.empty())
        self.assertIsNone(bridge._cached("dialogue", "Source."))

    def test_missing_periodic_callbacks_disables_already_installed_wrappers(self):
        bridge, _ = self.make_bridge()
        engine = bridge._report_native_language_state.__globals__["renpy"]
        engine.config = types.SimpleNamespace()
        installed = []
        bridge._configure_native_chinese = lambda: None
        bridge._install_hooks = lambda: installed.append(True)
        bridge.start()
        self.assertEqual([True], installed)
        self.assertFalse(bridge.enabled)
        self.assertFalse(bridge._native_language_active())
        self.assertIsNone(bridge.thread)

    def test_switch_pump_retires_old_owners_and_keeps_capture_and_submission(self):
        bridge, preferences = self.make_bridge()
        bridge._report_native_language_state()
        bridge._install_hooks = lambda: None
        bridge._reload_cache_if_changed = lambda: False
        calls = []
        bridge._submit_stable_text = lambda: calls.append("submit")
        bridge._heartbeat_visible_untranslated = lambda: calls.append("capture")
        bridge.current_dialogue = {"source": "Old source."}
        bridge.menu_waiting = {"old": {}}
        bridge.menu_sources = {1: {}}
        bridge.ui_bindings = {1: {"source": "old"}}
        bridge._route_continuation = {"cursor": "old"}
        preferences.language = "english"
        bridge.pump()
        self.assertIsNone(bridge.current_dialogue)
        self.assertFalse(bridge.menu_waiting)
        self.assertFalse(bridge.menu_sources)
        self.assertFalse(bridge.ui_bindings)
        self.assertIsNone(bridge._route_continuation)
        self.assertEqual(["submit", "capture"], calls)

    def test_language_state_has_ordered_revisions_and_reconnect_same_identity(self):
        bridge, preferences = self.make_bridge()
        for language in ("russian", "english", "japanese", "live_translator_schinese", None):
            preferences.language = language
            bridge._report_native_language_state()
            bridge._report_native_language_state()
        events = self.messages(bridge)
        self.assertEqual(5, len(events))
        self.assertEqual(list(range(1, 6)), [event["language_revision"] for event in events])
        self.assertTrue(all(event["version"] == 2 and event["active"] for event in events))
        self.assertTrue(all("text" not in event for event in events))
        self.assertEqual(1, len({event["language_session_id"] for event in events}))
        bridge._report_native_language_state(force=True)
        self.assertEqual(events[-1], bridge.outbound.get_nowait())
        self.assertEqual("live_translator_schinese", events[-1]["expected_language"])

    def test_no_native_package_uses_configured_target_and_missing_preferences_waits(self):
        bridge, _ = self.make_bridge()
        bridge.native_language = ""
        bridge._report_native_language_state()
        event = bridge.outbound.get_nowait()
        self.assertEqual("zh-CN", event["expected_language"])
        self.assertTrue(event["active"])
        del bridge._report_native_language_state.__globals__["renpy"].game.preferences
        bridge._report_native_language_state(force=True)
        self.assertTrue(bridge.outbound.empty())
        self.assertTrue(bridge._native_language_active())

    def test_cache_language_pair_stays_fixed_and_old_request_cannot_publish(self):
        bridge, preferences = self.make_bridge()
        bridge.directory_mode = False
        bridge._report_native_language_state()
        key = bridge._cache_key("dialogue", "Old source.", "same-node")
        request = bridge._request("dialogue", "Old source.", "same-node")
        old_identity = dict(language_session_id=bridge.language_session_id,
                            language_revision=bridge.language_revision)
        preferences.language = "english"
        bridge._report_native_language_state()
        bridge._apply_message(dict(type="translation", id=request, kind="dialogue",
                                   text="Old source.", context="same-node", translation="旧翻译", **old_identity))
        self.assertNotIn(key, bridge.cache)
        self.assertEqual(("en", "zh-CN"), (bridge.source_language, bridge.target_language))
        current = bridge._request("dialogue", "New source.", "same-node")
        bridge._apply_message(dict(type="translation", id=current, kind="dialogue",
                                   text="New source.", context="same-node", translation="新翻译",
                                   language_session_id=bridge.language_session_id,
                                   language_revision=bridge.language_revision))
        self.assertEqual("新翻译", bridge._cached("dialogue", "New source.", "same-node"))

    def test_even_cache_broadcast_rejects_old_revision_or_other_session(self):
        bridge, preferences = self.make_bridge()
        bridge._report_native_language_state()
        old_revision = bridge.language_revision
        preferences.language = "english"
        bridge._report_native_language_state()
        for session, revision in ((bridge.language_session_id, old_revision), ("other", bridge.language_revision)):
            bridge._apply_message(dict(type="translation", id="cache", kind="dialogue",
                                       text="Old source.", translation="旧翻译",
                                       language_session_id=session, language_revision=revision))
        self.assertIsNone(bridge._cached("dialogue", "Old source."))

    def test_real_capture_lookup_playback_and_prediction_carry_identity(self):
        bridge, preferences = self.make_bridge()
        bridge.directory_mode = False
        engine = bridge._report_native_language_state.__globals__["renpy"]
        engine.is_skipping = lambda: False
        preferences.language = "russian"
        bridge._report_capture("dialogue", "Привет.")
        bridge._request("dialogue", "Привет.")
        bridge._emit_route_prediction(dict(type="prediction", anchorId="a", entries=[], media=[]), {}, None)
        events = self.messages(bridge)
        self.assertEqual("native_language_state", events[0]["type"])
        for event in events:
            self.assertEqual(bridge.language_session_id, event["language_session_id"])
            self.assertEqual(1, event["language_revision"])
        self.assertEqual({"native_language_state", "capture", "lookup", "playback_state", "prediction"},
                         {event["type"] for event in events})

    def test_progress_records_source_session_and_revision_without_erasing_old_rows(self):
        bridge, preferences = self.make_bridge()
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "runtime-progress.tsv"
            path.write_bytes(b"v1\tdialogue\tb2xk\t\tb2xk\n")
            bridge.runtime_progress_path = str(path)
            for language, text in (("russian", "Привет."), ("english", "Hello.")):
                preferences.language = language
                self.assertTrue(bridge._record_runtime_progress("dialogue", text, "node", "game/story.rpy:1"))
            rows = path.read_text(encoding="ascii").splitlines()
            self.assertEqual(3, len(rows))
            for revision, row in enumerate(rows[1:], 1):
                fields = row.split("\t")
                self.assertEqual(["v3", bridge.language_session_id, str(revision), "dialogue"], fields[:4])
                self.assertEqual("Привет." if revision == 1 else "Hello.", base64.b64decode(fields[4]).decode("utf-8"))

    def test_live_font_reference_is_weak_and_does_not_enter_game_store(self):
        bridge, _ = self.make_bridge()
        engine = bridge._report_native_language_state.__globals__["renpy"]
        enabled = lambda: False
        engine.store = types.SimpleNamespace(_lt_native_languages=types.SimpleNamespace(native_font_enabled=enabled))
        bridge._register_live_font_bridge()
        reference = enabled.live_bridge
        self.assertIs(bridge, reference())
        self.assertEqual({"_lt_native_languages"}, set(vars(engine.store)))
        del bridge
        gc.collect()
        self.assertIsNone(reference())

    def test_lazy_font_registration_survives_resolver_function_replacement(self):
        bridge, _ = self.make_bridge()
        engine = bridge._report_native_language_state.__globals__["renpy"]
        first = lambda: False
        native = types.SimpleNamespace(native_font_enabled=first)
        engine.store = types.SimpleNamespace(_lt_native_languages=native)
        bridge._register_live_font_bridge()
        second = lambda: False
        native.native_font_enabled = second
        bridge.font = "msyh.ttc"
        bridge._apply_font(object())
        self.assertIs(bridge, first.live_bridge())
        self.assertIs(bridge, second.live_bridge())


if __name__ == "__main__":
    unittest.main()
