"""Complete RPG Maker message pages; no real game, filesystem, network or model."""
import json
import pathlib
import subprocess
import unittest

from test_rpgmaker_bridge import BRIDGE, NODE

FIXTURE = pathlib.Path(__file__).with_name("rpgmaker_screen_fixture.js")
GRATE = [r"\nr<\C[9]\N[1]>This old grate is rusted shut. I can't imagine wanting ",
         "to go in there anyway. I bet this is here for a reason."]
NOTICE = ["Peach Towers Property Management:",
          "Closed this week for Chud fumigation. See you all soon,", "and have your rent. "]
NORA = [r"\n<\C[4]\N[6]>Oh, hey. Was wondering when you were going to drop by. ",
        "I'm Nora. This is my shop. Annica is in the back. She ", "does the heavy lifting."]


def page(lines, code=101, choice=None):
    commands = [{"code": code, "parameters": [2, True] if code == 105 else ["", 0, 0, 2]}]
    commands.extend({"code": 405 if code == 105 else 401, "parameters": [line]} for line in lines)
    if choice is not None:
        commands.append({"code": 102, "parameters": [choice, -1, 1]})
    commands.append({"code": 0, "parameters": []})
    return {"events": [None, {"id": 1, "pages": [{"list": commands}]}]}


def operation():
    return {"type": "event", "file": "Map001.json", "eventId": 1}


def cache(lines, suffix="dialogue"):
    return {"\x1e".join(["en", "zh-CN", "dialogue",
                           f"rpgm:Map001.json:event/1/page/0/list/{i + 1}:{suffix}", line.strip()]):
            f"[translated line {i + 1}]" for i, line in enumerate(lines)}


def run(request):
    if NODE is None:
        raise unittest.SkipTest("Node.js unavailable")
    result = subprocess.run([NODE, str(FIXTURE)], input=json.dumps(request),
                            encoding="utf-8", capture_output=True, timeout=15, check=False)
    if result.returncode:
        raise AssertionError(result.stderr or result.stdout)
    value = json.loads(result.stdout)
    if ((not request.get("packetBudgetProbe") and not value["documentsUnchanged"])
            or value["modelInvoked"]):
        raise AssertionError("Probe must preserve the source and avoid providers")
    return value


def screen_snapshots(value, count=1):
    snapshots = value["snapshots"]
    if len(snapshots) < count:
        raise AssertionError(f"Expected {count} complete v2 screen snapshot(s), got {len(snapshots)}")
    return snapshots[-count:]


def last_screen(value):
    return screen_snapshots(value)[0]


class RpgMakerCompleteScreenTests(unittest.TestCase):
    def test_complete_socket_frame_budget_includes_type_and_allocated_id(self):
        value = run({"packetBudgetProbe": True})
        self.assertTrue(value["syntheticProtocolMetadata"])
        self.assertFalse(value["actualNativePageMaximumValidated"])
        self.assertEqual(value["limit"], value["payloadBytes"])
        self.assertEqual(value["limit"] + 33, value["completeFrameBytes"])
        self.assertEqual([], value["packet"]["entries"])
        self.assertEqual("1", value["packet"]["id"])
        self.assertLessEqual(value["emittedFrameBytes"], value["limit"])
        self.assertEqual({key:value["packet"][key] for key in ["screen_id", "screen_revision", "entries"]},
                         value["fileSnapshot"])
        self.assertTrue(value["statuses"])

    def test_three_reported_pages_preserve_every_line_in_one_atomic_snapshot(self):
        for lines in [GRATE, NOTICE, NORA]:
            with self.subTest(lines=lines):
                value = run({"documents": {"Map001.json": page(lines)}, "operations": [operation()]})
                snapshot = last_screen(value)
                self.assertEqual([line.strip() for line in lines], [item["text"] for item in snapshot["entries"]])
                self.assertEqual([f"rpgm:Map001.json:event/1/page/0/list/{i + 1}:dialogue"
                                  for i in range(len(lines))], [item["context"] for item in snapshot["entries"]])
                self.assertEqual(2, len(value["snapshots"]))  # initial clear and exactly one completed page
                self.assertFalse(any(item["type"] == "capture" for item in value["messages"]))
                self.assertFalse(any(row.startswith("v1\tdialogue\t") for row in value["progress"]))
                self.assertEqual(lines, value["texts"])

    def test_last_line_cache_hit_still_reports_all_original_source_lines(self):
        entries = cache(NORA)
        last = dict([list(entries.items())[-1]])
        value = run({"documents": {"Map001.json": page(NORA)}, "entries": last, "operations": [operation()]})
        self.assertEqual(NORA[:-1] + ["[translated line 3]"], value["texts"])
        self.assertEqual([line.strip() for line in NORA], [item["text"] for item in last_screen(value)["entries"]])

    def test_existing_line_cache_keys_and_late_hot_reload_fill_every_slot(self):
        value = run({"documents": {"Map001.json": page(GRATE)},
                     "operations": [operation(), {"type": "start"}, {"type": "cache", "entries": cache(GRATE)}]})
        self.assertEqual(["[translated line 1]", "[translated line 2]"], value["texts"])
        self.assertEqual("[translated line 1]\n[translated line 2]", value["rendered"])
        self.assertEqual(2, value["states"][-1]["messageStarts"])

    def test_same_turn_direct_adds_coalesce_and_start_message_flushes_synchronously(self):
        value = run({"operations": [{"type": "add", "text": line} for line in NOTICE] + [{"type": "start"}]})
        self.assertEqual(2, len(value["snapshots"]))
        self.assertEqual([line.strip() for line in NOTICE], [item["text"] for item in last_screen(value)["entries"]])

    def test_same_page_across_polls_is_complete_with_stable_id_and_new_revision(self):
        value = run({"operations": [{"type": "add", "text": "First visible line"}, {"type": "drain"},
                                     {"type": "add", "text": "Second visible line"}, {"type": "drain"}]})
        first, second = screen_snapshots(value, 2)
        self.assertEqual(first["screen_id"], second["screen_id"])
        self.assertGreater(second["screen_revision"], first["screen_revision"])
        self.assertEqual(["First visible line", "Second visible line"], [item["text"] for item in second["entries"]])

    def test_native_command101_choices_remain_on_same_page_and_keep_callback_parameters(self):
        value = run({"documents": {"Map001.json": page(GRATE, choice=["Open it", "Leave it"])},
                     "operations": [operation(), {"type": "choiceCallback", "value": 1}]})
        self.assertEqual(["dialogue", "dialogue", "menu", "menu"],
                         [item["kind"] for item in last_screen(value)["entries"]])
        self.assertEqual(1, value["states"][-1]["defaultType"])
        self.assertEqual(-1, value["states"][-1]["cancelType"])
        self.assertEqual({"0": 1}, value["choiceBranch"])

    def test_direct_choices_update_same_page_without_losing_dialogue(self):
        value = run({"operations": [{"type": "add", "text": "Visible dialogue"}, {"type": "drain"},
                                     {"type": "choices", "choices": ["Choose one", "Choose two"], "defaultType": 0, "cancelType": -2},
                                     {"type": "drain"}]})
        first, second = screen_snapshots(value, 2)
        self.assertEqual(first["screen_id"], second["screen_id"])
        self.assertEqual(["Visible dialogue", "Choose one", "Choose two"], [item["text"] for item in second["entries"]])

    def test_yep_rows_over_four_join_adjacent_command101_into_actual_page(self):
        document = page(["Visible one", "Visible two", "Visible three"])
        commands = document["events"][1]["pages"][0]["list"]
        commands[-1:] = page(["Visible four", "Visible five", "Visible six"])["events"][1]["pages"][0]["list"]
        value = run({"engine": "yep", "rows": 6, "documents": {"Map001.json": document}, "operations": [operation()]})
        self.assertEqual(6, len(last_screen(value)["entries"]))
        self.assertEqual([line.strip() for line in value["texts"]], [item["text"] for item in last_screen(value)["entries"]])

    def test_yep_row_limit_excludes_not_yet_added_commands(self):
        value = run({"engine": "yep", "rows": 4, "documents": {"Map001.json": page([f"Line {i}" for i in range(6)])},
                     "operations": [operation()]})
        self.assertEqual(4, len(value["texts"]))
        self.assertEqual(4, len(last_screen(value)["entries"]))

    def test_clear_cancels_queued_direct_add_snapshot_and_emits_empty_new_page(self):
        value = run({"operations": [{"type": "add", "text": "Old pending page"}, {"type": "clear"}, {"type": "drain"}]})
        self.assertEqual([], last_screen(value)["entries"])
        self.assertFalse(any(item["text"] == "Old pending page" for snapshot in value["snapshots"] for item in snapshot["entries"]))
        self.assertEqual([], value["texts"])

    def test_late_old_page_translation_does_not_modify_or_restart_current_page(self):
        old_key = "\x1e".join(["en", "zh-CN", "dialogue", "rpgm:runtime:dialogue:Old page", "Old page"])
        value = run({"operations": [{"type": "add", "text": "Old page"}, {"type": "start"}, {"type": "clear"},
                                     {"type": "add", "text": "New page"}, {"type": "start"},
                                     {"type": "cache", "entries": {old_key: "Old translated"}}]})
        self.assertEqual(["New page"], value["texts"])
        self.assertEqual("New page", value["rendered"])
        self.assertEqual(2, value["states"][-1]["messageStarts"])

    def test_scroll_text_late_translation_repaints_without_resetting_origin_or_speed(self):
        value = run({"documents": {"Map001.json": page(GRATE, code=105)},
                     "operations": [operation(), {"type": "startScroll"}, {"type": "scrollPosition", "origin": {"x": 7, "y": 123}},
                                    {"type": "cache", "entries": cache(GRATE, "scroll")}]})
        self.assertEqual("[translated line 1]\n[translated line 2]", value["scroll"]["text"])
        self.assertEqual({"x": 7, "y": 123}, value["scroll"]["origin"])
        self.assertEqual(1, value["scroll"]["starts"])
        self.assertEqual(2, value["scroll"]["refreshes"])
        self.assertTrue(all(item["context"].endswith(":scroll") for item in last_screen(value)["entries"]))

    def test_reconnect_reemits_complete_current_page_with_same_page_id(self):
        value = run({"documents": {"Map001.json": page(NORA)}, "operations": [operation(), {"type": "reconnect"}]})
        previous, reconnect = screen_snapshots(value, 2)
        self.assertEqual(previous["screen_id"], reconnect["screen_id"])
        self.assertGreater(reconnect["screen_revision"], previous["screen_revision"])
        self.assertEqual(previous["entries"], reconnect["entries"])

    def test_file_append_failure_still_delivers_complete_socket_snapshot(self):
        value = run({"appendFails": True, "documents": {"Map001.json": page(NORA)}, "operations": [operation()]})
        screens = [item for item in value["messages"] if item["type"] == "capture_screen"]
        self.assertTrue(screens, "Expected a complete socket capture_screen despite file failure")
        self.assertEqual([line.strip() for line in NORA], [item["text"] for item in screens[-1]["entries"]])
        self.assertEqual([], value["progress"])
        self.assertEqual(NORA, value["texts"])

    def test_over_budget_page_clears_old_work_and_never_sends_partial_anchors(self):
        lines = [f"Visible line {i}" for i in range(65)]
        value = run({"documents": {"Map001.json": page(lines)}, "operations": [operation()]})
        self.assertEqual(lines, value["texts"])
        self.assertEqual([], last_screen(value)["entries"])
        self.assertTrue(any(item["type"] == "bridge_status" and "快照限制" in item["text"] for item in value["messages"]))
        self.assertFalse(any(item["type"] == "capture" for item in value["messages"]))

    def test_page_total_text_budget_does_not_truncate_source_or_packet(self):
        lines = ["A" * 26000, "B" * 26000]
        value = run({"documents": {"Map001.json": page(lines)}, "operations": [operation()]})
        self.assertEqual(lines, value["texts"])
        self.assertEqual([], last_screen(value)["entries"])

    def test_ui_keeps_legacy_progress_while_screen_metadata_is_not_saved(self):
        value = run({"operations": [{"type": "add", "text": "Visible source"}, {"type": "drain"},
                                     {"type": "ui", "text": "Settings"}]})
        self.assertTrue(any(row.startswith("v1\tui\t") for row in value["progress"]))
        self.assertFalse(any("screen" in key.lower() for key in value["messageOwnFields"]))
        self.assertEqual(1, value["addCalls"])

    def test_socket_and_file_packets_are_identical_complete_snapshots(self):
        value = run({"documents": {"Map001.json": page(NORA, choice=["Continue", "Return"])}, "operations": [operation()]})
        socket = [{key: item[key] for key in ["screen_id", "screen_revision", "entries"]}
                  for item in value["messages"] if item["type"] == "capture_screen"]
        self.assertTrue(screen_snapshots(value), "Expected a nonempty atomic snapshot sequence")
        self.assertEqual(value["snapshots"], socket)


if __name__ == "__main__":
    unittest.main()
