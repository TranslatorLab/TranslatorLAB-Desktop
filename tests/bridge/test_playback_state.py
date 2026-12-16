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
