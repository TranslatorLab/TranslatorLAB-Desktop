import queue
import types
import unittest

from test_bridge_static import load_bridge_class


class PlaybackStateTests(unittest.TestCase):
    def make_bridge(self):
        namespace, bridge_type = load_bridge_class()
        bridge = object.__new__(bridge_type)
        bridge.outbound = queue.Queue()
        return namespace, bridge

    def test_menu_preserves_only_its_own_question_and_releases_it_on_exit(self):
        ns, bridge = self.make_bridge()
        owner = object()
        bridge.menu_depth = 0
        bridge._current_ast_node = lambda: owner
        bridge._node_id = lambda node, mapping, suffix: "story:1" + suffix
        bridge._clear_menu_context = lambda: None
        def show():
            return bridge.current_dialogue
        wrapped = bridge._make_menu_wrapper(show, False)
        for pending in (None, {"source": "old"}, {"question_node": object()}):
            bridge.current_dialogue = pending
            self.assertIsNone(wrapped())
        bridge.current_dialogue = {"question_node": owner, "source": "Current?"}
        seen = wrapped()
        self.assertEqual("story:1#menu:narration", seen["node_id"])
        self.assertEqual(0, seen["next_capture_at"])
        self.assertIsNone(bridge.current_dialogue)

    def test_ctrl_stays_down_while_choice_opens_and_closes(self):
        namespace, bridge = self.make_bridge()
        namespace["renpy"] = types.SimpleNamespace(is_skipping=lambda: True)
        bridge.menu_depth, bridge.menu_sources = 0, {}
        bridge._report_playback_state()
        self.assertTrue(bridge.outbound.get_nowait()["skipping"])
        bridge.menu_depth, bridge.menu_sources = 1, {1: {}}
        bridge._report_playback_state()
        state = bridge.outbound.get_nowait()
        self.assertTrue(state["skipping"] and state["waiting_input"] and state["waiting_choice"])
        self.assertFalse(bridge._report_playback_state())
        bridge.menu_depth, bridge.menu_sources = 0, {}
        bridge._report_playback_state()
        self.assertNotIn("waiting_input", bridge.outbound.get_nowait())

    def test_stationary_line_must_still_own_its_widget(self):
        namespace, bridge = self.make_bridge()
        namespace["renpy"] = types.SimpleNamespace(is_skipping=lambda: True)
        bridge.current_dialogue = dict(stable_since=0, expected_display="A")
        bridge._clock = lambda: .49
        bridge._resolve_widget = lambda current: object()
        bridge._dialogue_current_text = lambda widget: "A"
        self.assertFalse(bridge._waiting_during_skip())
        bridge._clock = lambda: .51
        self.assertTrue(bridge._waiting_during_skip())
        bridge._dialogue_current_text = lambda widget: "B"
        self.assertFalse(bridge._waiting_during_skip())

    def test_managed_layer_reuses_only_unambiguous_matching_base_choices(self):
        namespace, bridge = self.make_bridge()
        pref = types.SimpleNamespace(language="live_translator_schinese_from_auto")
        namespace["renpy"] = types.SimpleNamespace(game=types.SimpleNamespace(preferences=pref))
        bridge.source_language, bridge.target_language = "auto", "zh-CN"
        bridge.shared_ui_cache, bridge.literal_alias_cache = {}, {}
        bridge.runtime_miss_limit = 100
        key = "auto\x1ezh-CN\x1emenu\x1erenpy-native-v1::\x1eTake the train"
        bridge.cache = {key: "乘火车"}
        def lookup():
            bridge.cache_by_text = bridge._build_cache_by_text(bridge.cache)
            return bridge._cached("menu", "Take the train")
        self.assertEqual("乘火车", lookup())
        pref.language = "german"
        self.assertIsNone(lookup())
        pref.language = "live_translator_schinese_from_auto"
        bridge.cache[key.replace("v1::", "v1::YQ==")] = "另一段剧情"
        self.assertIsNone(lookup())

    def test_engine_skip_changes_are_metadata_and_repeated_state_is_coalesced(self):
        namespace, bridge = self.make_bridge()
        state = [False]
        namespace["renpy"] = types.SimpleNamespace(is_skipping=lambda: state[0])
        self.assertTrue(bridge._report_playback_state())
        self.assertEqual({"type": "playback_state", "version": 1, "skipping": False}, bridge.outbound.get_nowait())
        self.assertFalse(bridge._report_playback_state())
        state[0] = True
        self.assertTrue(bridge._report_playback_state())
        self.assertTrue(bridge.outbound.get_nowait()["skipping"])
        self.assertFalse(bridge._report_playback_state())
        self.assertTrue(bridge._report_playback_state(force=True))
        self.assertNotIn("text", bridge.outbound.get_nowait())

    def test_old_engine_config_capability_fallback_is_read_only(self):
        namespace, bridge = self.make_bridge()
        config = types.SimpleNamespace(skipping="slow")
        namespace["renpy"] = types.SimpleNamespace(config=config)
        self.assertTrue(bridge._report_playback_state())
        self.assertTrue(bridge.outbound.get_nowait()["skipping"])
        self.assertEqual("slow", config.skipping)

    def test_missing_or_failing_engine_capability_emits_nothing(self):
        namespace, bridge = self.make_bridge()
        namespace["renpy"] = types.SimpleNamespace()
        self.assertFalse(bridge._report_playback_state())
        def unavailable():
            raise RuntimeError("offline unavailable engine")
        namespace["renpy"].is_skipping = unavailable
        self.assertFalse(bridge._report_playback_state())
        self.assertTrue(bridge.outbound.empty())


if __name__ == "__main__":
    unittest.main()
