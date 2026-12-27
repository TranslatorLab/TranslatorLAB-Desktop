"""Plugin presentation mutations and late cache rendering, entirely in memory."""
import json
import pathlib
import subprocess
import unittest

from test_rpgmaker_bridge import BRIDGE, NODE

FIXTURE = pathlib.Path(__file__).with_name("rpgmaker_visible_display_fixture.js")


def run(operations, bridge=BRIDGE, documents=None, engine="mv"):
    if not NODE:
        raise unittest.SkipTest("Node.js unavailable")
    request = {"bridgePath": str(bridge), "operations": operations, "documents": documents or {}, "engine": engine}
    result = subprocess.run([NODE, str(FIXTURE)], input=json.dumps(request), encoding="utf-8",
                            capture_output=True, timeout=15, check=False)
    if result.returncode:
        raise AssertionError(result.stderr or result.stdout)
    value = json.loads(result.stdout)
    if not value["documentsUnchanged"] or value["modelInvoked"]:
        raise AssertionError("Presentation test changed sources or invoked a provider")
    if value["probeContents"] != {"nativeSets": 2, "uninitializedSets": 0,
                                  "sameBitmap": True, "sameSprite": True, "sameWindowskin": True}:
        raise AssertionError("Visual painter used an uninitialized native contents setter or changed native surfaces")
    return value


def cache_for(value, text, translation):
    entries = [entry for snapshot in value["snapshots"] for entry in snapshot["entries"]]
    entries.extend(message for message in value["messages"] if message["type"] == "capture")
    entry = next(entry for entry in reversed(entries) if entry["text"] == text)
    return {"\x1e".join(["en", "zh-CN", entry["kind"], entry["context"], entry["text"]]): translation}


class RpgMakerVisibleDisplayTests(unittest.TestCase):
    def test_mz_late_paint_uses_independent_buffered_state_and_flushes_the_last_line(self):
        begin = [{"type": "add", "text": "Good day."}, {"type": "add", "text": "Welcome!"},
                 {"type": "start"}]
        before = run(begin, engine="mz")
        cache = cache_for(before, "Good day.", "你好。")
        cache.update(cache_for(before, "Welcome!", "欢迎！"))
        value = run(begin + [{"type": "cache", "entries": cache}], engine="mz")
        state = value["states"][-1]
        self.assertEqual("你好。欢迎！", state["messagePixels"])
        self.assertEqual("Good day.\nWelcome!", state["messageNativeText"])
        self.assertEqual(7, state["messageIndex"])
        self.assertEqual(1, state["messageStarts"])
        self.assertEqual(0, state["controlCalls"])

    def test_help_array_replacement_keeps_the_complete_current_page_and_choices(self):
        value = run([{"type": "add", "text": "Pick a destination"},
                     {"type": "choices", "choices": ["Home", "Academy"]},
                     {"type": "drain"}, {"type": "replaceText", "texts": ["Your home.", "Rest there."]}])
        self.assertEqual(["Your home.", "Rest there.", "Home", "Academy"],
                         [entry["text"] for entry in value["snapshots"][-1]["entries"]])

    def test_direct_slot_and_choice_replacement_reconcile_without_old_provenance(self):
        value = run([{"type": "add", "text": "Old help."}, {"type": "choices", "choices": ["Home"]},
                     {"type": "drain"}, {"type": "replaceSlot", "index": 0, "text": "Current help."},
                     {"type": "replaceChoices", "choices": ["Academy"]}])
        self.assertEqual(["Current help.", "Academy"],
                         [entry["text"] for entry in value["snapshots"][-1]["entries"]])
        self.assertNotIn("Old help.", value["snapshots"][-1]["entries"][0]["context"])

    def test_late_old_help_cannot_write_a_new_help_slot(self):
        begin = [{"type": "add", "text": "Old help."}, {"type": "drain"}]
        cache = cache_for(run(begin), "Old help.", "旧说明")
        value = run(begin + [{"type": "replaceText", "texts": ["Current help."]},
                             {"type": "cache", "entries": cache}])
        self.assertEqual(["Current help."], value["texts"])
        self.assertNotIn("旧说明", value["states"][-1]["messagePixels"])

    def test_one_hud_window_reports_once_per_observation_not_per_frame(self):
        value = run([{"type": "ui", "text": "Night"}] * 100)
        self.assertEqual(1, len([message for message in value["messages"]
                                 if message["type"] == "capture" and message["text"] == "Night"]))
        self.assertEqual(1, len([row for row in value["progress"] if row.startswith("v1\tui\t")]))

    def test_reconnect_and_clear_allow_current_hud_to_report_again(self):
        value = run([{"type": "ui", "text": "Night"}, {"type": "reconnect"},
                     {"type": "ui", "text": "Night"}, {"type": "clear"}, {"type": "ui", "text": "Night"}])
        self.assertEqual(3, len([message for message in value["messages"]
                                 if message["type"] == "capture" and message["text"] == "Night"]))

    def test_expanded_variable_ui_is_captured_and_late_cache_repaints_owned_surface(self):
        begin = [{"type": "clearUi"}, {"type": "ui", "text": r"\V[20]"}]
        cache = cache_for(run(begin), "Learn", "学习")
        value = run(begin + [{"type": "cache", "entries": cache}])
        self.assertEqual("学习", value["states"][-1]["uiPixels"])
        self.assertEqual("Learn", value["probeVariable20"])

    def test_late_ui_does_not_erase_a_foreign_drawing(self):
        begin = [{"type": "clearUi"}, {"type": "ui", "text": r"\V[20]"}]
        cache = cache_for(run(begin), "Learn", "学习")
        value = run(begin + [{"type": "foreignUi"}, {"type": "cache", "entries": cache}])
        self.assertEqual("Learn[foreign graphic]", value["states"][-1]["uiPixels"])

    def test_variable_only_native_message_is_the_current_complete_dialogue(self):
        value = run([{"type": "add", "text": r"\V[20]"}, {"type": "start"}])
        self.assertEqual(["Learn"], [entry["text"] for entry in value["snapshots"][-1]["entries"]])
        self.assertEqual([r"\V[20]"], value["texts"])

    def test_expanded_name_keeps_current_static_route_anchor_and_separate_cache_identity(self):
        document = {"events": [None, {"id": 1, "pages": [{"list": [
            {"code": 101, "parameters": ["", 0, 0, 2]},
            {"code": 401, "parameters": [r"\N[1] says good morning."]},
            {"code": 0, "parameters": []}]}]}]}
        value = run([{"type": "event", "file": "Map045.json", "eventId": 1}, {"type": "start"}],
                    documents={"Map045.json": document})
        entry = value["snapshots"][-1]["entries"][0]
        self.assertEqual("Iroha says good morning.", entry["text"])
        self.assertEqual("rpgm:Map045.json:event/1/page/0/list/1:dialogue", entry["location"])
        self.assertTrue(entry["context"].startswith("rpgm:runtime:dialogue:"))
        self.assertNotEqual(entry["context"], entry["location"])

    def test_late_variable_message_paints_without_restarting_native_cursor_pause_or_controls(self):
        begin = [{"type": "variable", "text": "Learn now."},
                 {"type": "add", "text": r"\CE[7]\C[2]\V[20]\OC[3]"}, {"type": "start"}]
        cache = cache_for(run(begin), r"\CE[7]\C[2]Learn now.\OC[3]", r"现在\CE[7]\C[2]学习\OC[3]。")
        value = run(begin + [{"type": "cache", "entries": cache}, {"type": "nativeUpdate"}])
        cached, updated = value["states"][-2:]
        self.assertEqual("现在学习。", cached["messagePixels"])
        self.assertEqual("现在学习。", updated["messagePixels"])
        self.assertEqual(7, cached["messageIndex"])
        self.assertEqual("\x1bCE[7]\x1bC[2]Learn now.\x1bOC[3]", cached["messageNativeText"])
        self.assertEqual([{"text": "现", "textColor": "white", "outlineColor": "black"},
                          {"text": "在", "textColor": "white", "outlineColor": "black"},
                          {"text": "学", "textColor": "pixel:126,150", "outlineColor": "black"},
                          {"text": "习", "textColor": "pixel:126,150", "outlineColor": "black"},
                          {"text": "。", "textColor": "pixel:126,150", "outlineColor": "pixel:138,150"}],
                         cached["messageDrawCalls"])
        self.assertEqual({"fontFace": "GameFont", "fontSize": 22, "textColor": "white",
                          "outlineWidth": 4, "outlineColor": "black"}, cached["messageFont"])
        self.assertIn([126, 150], value["probePaletteReads"])
        self.assertIn([138, 150], value["probePaletteReads"])
        self.assertTrue(cached["pause"])
        self.assertEqual(0, cached["controlCalls"])
        self.assertEqual(1, updated["controlCalls"])
        self.assertEqual(1, value["states"][-1]["messageStarts"])

    def test_old_variable_result_cannot_paint_a_new_native_state(self):
        begin = [{"type": "add", "text": r"\V[20]"}, {"type": "start"}]
        cache = cache_for(run(begin), "Learn", "学习")
        value = run(begin + [{"type": "variable", "text": "Leave"}, {"type": "start"},
                             {"type": "cache", "entries": cache}])
        self.assertNotIn("学习", value["states"][-1]["messagePixels"])
        self.assertEqual("Leave", value["states"][-1]["messageNativeText"])
        self.assertEqual(["Leave"], [entry["text"] for entry in value["snapshots"][-1]["entries"]])

    def test_normal_help_late_cache_does_not_reexecute_native_controls(self):
        begin = [{"type": "add", "text": r"\CE[7]This is your home."},
                 {"type": "start"}, {"type": "nativeUpdate"}]
        cache = cache_for(run(begin), r"\CE[7]This is your home.", r"\CE[7]这里是你的家。")
        value = run(begin + [{"type": "cache", "entries": cache}, {"type": "nativeUpdate"}])
        self.assertEqual("这里是你的家。", value["states"][-1]["messagePixels"])
        self.assertEqual(1, value["states"][-1]["messageStarts"])
        self.assertEqual(1, value["states"][-1]["controlCalls"])
        self.assertTrue(value["states"][-1]["pause"])
        self.assertEqual([r"\CE[7]这里是你的家。"], value["texts"])
        self.assertEqual("\x1bCE[7]This is your home.", value["states"][-1]["messageNativeText"])

    def test_late_variable_message_after_native_end_keeps_null_cursor_and_pause(self):
        begin = [{"type": "add", "text": r"\V[20]"}, {"type": "start"}, {"type": "nativeEnd"}]
        cache = cache_for(run(begin), "Learn", "学习")
        value = run(begin + [{"type": "cache", "entries": cache}, {"type": "nativeUpdate"}])
        for state in value["states"][-2:]:
            self.assertEqual("学习", state["messagePixels"])
            self.assertIsNone(state["messageNativeText"])
            self.assertIsNone(state["messageIndex"])
            self.assertTrue(state["pause"])
            self.assertEqual(10, state["wait"])
            self.assertEqual(1, state["inputCalls"])
            self.assertEqual(1, state["messageStarts"])
        self.assertEqual("Learn", value["probeVariable20"])

    def test_late_help_after_native_end_preserves_current_choice_input_and_callback(self):
        document = {"events": [None, {"id": 1, "pages": [{"list": [
            {"code": 101, "parameters": ["", 0, 0, 2]},
            {"code": 401, "parameters": [r"\CE[7]This is your home."]},
            {"code": 102, "parameters": [["Home", "Academy"], 1, 0]},
            {"code": 0, "parameters": []}]}]}]}
        begin = [{"type": "event", "file": "Map002.json", "eventId": 1},
                 {"type": "start"}, {"type": "nativeUpdate"}, {"type": "nativeEnd"}]
        cache = cache_for(run(begin, documents={"Map002.json": document}),
                          r"\CE[7]This is your home.", r"\CE[7]这里是你的家。")
        value = run(begin + [{"type": "cache", "entries": cache},
                             {"type": "choiceCallback", "value": 1}], documents={"Map002.json": document})
        state = value["states"][-1]
        self.assertEqual("这里是你的家。", state["messagePixels"])
        self.assertIsNone(state["messageNativeText"])
        self.assertTrue(state["inputActive"])
        self.assertEqual(1, state["inputCalls"])
        self.assertEqual(1, state["messageStarts"])
        self.assertEqual(1, state["controlCalls"])
        self.assertEqual({"0": 1}, value["choiceBranch"])

    def test_waiting_message_rejects_late_cache_after_bitmap_clear_or_native_slot_edit(self):
        begin = [{"type": "add", "text": r"\V[20]"}, {"type": "start"}, {"type": "nativeEnd"}]
        cache = cache_for(run(begin), "Learn", "学习")
        for change in [{"type": "clearMessageBitmap"},
                       {"type": "editTextWithoutStart", "index": 0, "text": "Different page."},
                       {"type": "clear"}]:
            with self.subTest(change=change):
                value = run(begin + [change, {"type": "cache", "entries": cache}])
                self.assertNotIn("学习", value["states"][-1]["messagePixels"])
                self.assertIsNone(value["states"][-1]["messageNativeText"])

    def test_arbitrary_null_cursor_does_not_authorize_late_visual_repaint(self):
        begin = [{"type": "add", "text": r"\V[20]"}, {"type": "start"}]
        cache = cache_for(run(begin), "Learn", "学习")
        value = run(begin + [{"type": "nullCursor"}, {"type": "cache", "entries": cache}])
        self.assertNotIn("学习", value["states"][-1]["messagePixels"])
        self.assertIsNone(value["states"][-1]["messageNativeText"])

    def test_dynamic_picture_capture_and_late_repaint_preserve_serialized_source(self):
        begin = [{"type": "dynamic"}]
        cache = cache_for(run(begin), "Energy used: 2", "消耗体力：2")
        value = run(begin + [{"type": "cache", "entries": cache}])
        self.assertEqual("消耗体力：2", value["states"][-1]["picturePixels"])
        self.assertEqual(2, value["states"][-1]["pictureRenders"])
        self.assertEqual("Energy used: 2", value["probeGamePicture"]["dTextInfo"]["value"])

    def test_old_picture_result_cannot_redraw_a_reused_sprite(self):
        begin = [{"type": "dynamic"}]
        cache = cache_for(run(begin), "Energy used: 2", "消耗体力：2")
        value = run(begin + [{"type": "changePicture", "text": "Different picture"},
                             {"type": "dynamic"}, {"type": "cache", "entries": cache}])
        self.assertEqual("Different picture", value["states"][-1]["picturePixels"])
        self.assertEqual(2, value["states"][-1]["pictureRenders"])


if __name__ == "__main__":
    unittest.main()
