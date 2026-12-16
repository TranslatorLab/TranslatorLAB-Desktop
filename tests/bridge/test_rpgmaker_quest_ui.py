"""Numeric v5 UI cache identities and complete-string plugin presentation."""
import json
import pathlib
import subprocess
import unittest

from test_rpgmaker_bridge import BRIDGE, NODE

FIXTURE = pathlib.Path(__file__).with_name("rpgmaker_quest_ui_fixture.js")


def run(operations, entries=None, bridge=BRIDGE):
    if not NODE:
        raise unittest.SkipTest("Node.js unavailable")
    result = subprocess.run([NODE, str(FIXTURE)],
                            input=json.dumps({"bridgePath": str(bridge), "sourceLanguage": "auto",
                                              "operations": operations, "entries": entries or {},
                                              "variables": {"1": "Old body."}}),
                            encoding="utf-8", capture_output=True, timeout=15, check=False)
    if result.returncode:
        raise AssertionError(result.stderr or result.stdout)
    value = json.loads(result.stdout)
    if not value["documentsUnchanged"] or value["modelInvoked"]:
        raise AssertionError("Presentation fixture changed game sources or invoked provider")
    return value


def cache(actual, template, translation, kind="ui", context=None):
    return {"\x1e".join(["auto", "zh-CN", kind, context or "rpgm:runtime:ui:" + actual,
                         template]): translation}


class RpgMakerQuestUiTests(unittest.TestCase):
    def test_existing_numeric_template_restores_icon_and_count_before_native_draw(self):
        source = r"\i[71]Available (4)"
        entries = cache(source, r"\i[{0}]Available ({1})", r"\i[{0}]可接任务（{1}）")
        value = run([{"type": "draw", "method": "drawTextEx", "text": source}], entries)
        self.assertEqual("可接任务（4）", value["states"][-1]["uiPixels"])
        self.assertEqual([71], [icon["id"] for icon in value["states"][-1]["icons"]])

    def test_native_command_then_draw_does_not_recapture_rendered_numeric_output(self):
        source = r"\i[71]Available (4)"
        value = run([{"type": "command", "text": source}],
                    cache(source, r"\i[{0}]Available ({1})", r"\i[{0}]可接任务（{1}）"))
        self.assertEqual("可接任务（4）", value["states"][-1]["commandPixels"])
        self.assertEqual([], [m for m in value["messages"] if m["type"] == "capture"])
        self.assertEqual("available", value["states"][-1]["commandList"][0]["ext"])
        self.assertEqual("category", value["states"][-1]["commandList"][0]["symbol"])

    def test_late_numeric_template_repaints_current_pixels_without_refresh(self):
        source = r"\i[219]Completed (1)"
        entries = cache(source, r"\i[{0}]Completed ({1})", r"\i[{0}]已完成（{1}）")
        value = run([{"type": "draw", "method": "drawTextEx", "text": source},
                     {"type": "cache", "entries": entries}])
        state = value["states"][-1]
        self.assertEqual("已完成（1）", state["uiPixels"])
        self.assertEqual([219], [icon["id"] for icon in state["icons"]])
        self.assertEqual(0, state["refreshCalls"])
        self.assertEqual({"x": 0, "y": 48}, state["origin"])
        self.assertEqual(9, state["countdown"])
        self.assertEqual(1, state["questId"])

    def test_public_quest_draw_captures_complete_description_and_repaints_new_contents(self):
        source = "This is your Quest Log!\nHere, you can review the various quests."
        entries = cache(source, source, "这是任务日志！\n你可以在这里查看各项任务。")
        value = run([{"type": "draw", "text": source}, {"type": "cache", "entries": entries}])
        captures = [m for m in value["messages"] if m["type"] == "capture"]
        self.assertEqual([source], [m["text"] for m in captures])
        self.assertEqual("这是任务日志！你可以在这里查看各项任务。", value["states"][-1]["uiPixels"])
        self.assertEqual(0, value["states"][-1]["refreshCalls"])

    def test_offscreen_and_wordwrap_measurement_does_not_capture_or_bind(self):
        source = r"\i[71]Available (4)"
        entries = cache(source, r"\i[{0}]Available ({1})", r"\i[{0}]可接任务（{1}）")
        value = run([{"type": "measure", "text": source}, {"type": "wordWrapMeasure", "text": source},
                     {"type": "clearUi"}, {"type": "draw", "text": "Current body."},
                     {"type": "cache", "entries": entries}])
        captures = [m["text"] for m in value["messages"] if m["type"] == "capture"]
        self.assertEqual(["Current body."], captures)
        self.assertEqual("Current body.", value["states"][-1]["uiPixels"])

    def test_measurement_can_use_cache_width_without_visual_capture(self):
        source = r"\i[71]Available (4)"
        value = run([{"type": "measure", "text": source}],
                    cache(source, r"\i[{0}]Available ({1})", r"\i[{0}]任务（{1}）"))
        self.assertEqual([], [m for m in value["messages"] if m["type"] == "capture"])
        self.assertEqual("", value["states"][-1]["uiPixels"])
        self.assertEqual(82, value["states"][-1]["measuredWidth"])

    def test_same_origin_redraw_rejects_old_label_translation(self):
        source = "Available (4)"
        entries = cache(source, "Available ({0})", "可接任务（{0}）")
        value = run([{"type": "draw", "text": source}, {"type": "draw", "text": "Available (5)"},
                     {"type": "cache", "entries": entries}])
        self.assertNotIn("可接任务", value["states"][-1]["uiPixels"])
        self.assertIn("Available (5)", value["states"][-1]["uiPixels"])

    def test_different_text_api_at_same_origin_supersedes_old_binding(self):
        value = run([{"type": "draw", "method": "drawTextEx", "text": "Old body."},
                     {"type": "draw", "method": "drawText", "text": "New body."},
                     {"type": "cache", "entries": cache("Old body.", "Old body.", "旧正文。") }])
        self.assertNotIn("旧正文。", value["states"][-1]["uiPixels"])
        self.assertIn("New body.", value["states"][-1]["uiPixels"])

    def test_late_variable_ui_replays_observed_expansion_without_rereading_new_value(self):
        value = run([{"type": "draw", "text": r"\V[1]"},
                     {"type": "setVariable", "id": "1", "text": "New body."},
                     {"type": "cache", "entries": cache("Old body.", "Old body.", "旧正文。") }])
        self.assertEqual("旧正文。", value["states"][-1]["uiPixels"])
        self.assertEqual(["Old body."], [m["text"] for m in value["messages"] if m["type"] == "capture"])

    def test_full_surface_budget_can_replace_an_existing_observed_slot(self):
        operations = [{"type": "draw", "method": "drawText", "text": "Slot " + str(i), "x": i * 10}
                      for i in range(64)]
        operations.extend([{"type": "draw", "method": "drawTextEx", "text": "New slot", "x": 0},
                           {"type": "cache", "entries": cache("New slot", "New slot", "新位置") }])
        value = run(operations)
        self.assertIn("新位置", value["states"][-1]["uiPixels"])

    def test_late_translation_rejects_scene_hide_bitmap_replacement_and_foreign_drawing(self):
        entries = cache("Current body.", "Current body.", "当前正文。")
        for change in ("leaveScene", "hide", "replaceBitmap", "foreignUi"):
            with self.subTest(change=change):
                value = run([{"type": "draw", "text": "Current body."}, {"type": change},
                             {"type": "cache", "entries": entries}])
                self.assertNotIn("当前正文。", value["states"][-1]["uiPixels"])

    def test_template_context_cannot_cross_count_icon_style_or_dialogue(self):
        source = r"\i[71]Available (4)"
        entries = cache(source, r"\i[{0}]Available ({1})", r"\i[{0}]可接任务（{1}）")
        for actual in (r"\i[72]Available (4)", r"\i[71]Available (5)"):
            with self.subTest(actual=actual):
                value = run([{"type": "draw", "text": actual}], entries)
                self.assertNotIn("可接任务", value["states"][-1]["uiPixels"])
        value = run([{"type": "add", "text": "Available (4)"}],
                    cache("Available (4)", "Available ({0})", "可接任务（{0}）"))
        self.assertEqual(["Available (4)"], value["texts"])

    def test_template_slot_reordering_cannot_change_icon_or_add_controls(self):
        source = r"\i[71]Available (4)"
        for translation in (r"\i[{1}]任务（{0}）", r"\i[{0}]任务（{1}）\CE[7]"):
            with self.subTest(translation=translation):
                value = run([{"type": "draw", "text": source}],
                            cache(source, r"\i[{0}]Available ({1})", translation))
                self.assertEqual("Available (4)", value["states"][-1]["uiPixels"])
                self.assertEqual([71], [icon["id"] for icon in value["states"][-1]["icons"]])

    def test_template_cannot_reorder_existing_colour_controls(self):
        source = r"\c[17]Quest 4\c[0]"
        value = run([{"type": "draw", "text": source}],
                    cache(source, r"\c[{0}]Quest {1}\c[{2}]", r"\c[{2}]任务{1}\c[{0}]"))
        self.assertEqual("Quest 4", value["states"][-1]["uiPixels"])

    def test_malformed_missing_adjacent_and_non_numeric_templates_keep_source(self):
        for template, translation in (("Available ({00})", "任务（{00}）"),
                                      ("Available ({1})", "任务（{1}）"),
                                      ("Available ({0}{1})", "任务（{0}{1}）"),
                                      ("Available ({0})", "任务"),
                                      ("Available ({0})", "任务（{0")):
            with self.subTest(template=template, translation=translation):
                value = run([{"type": "draw", "text": "Available (4)"}],
                            cache("Available (4)", template, translation))
                self.assertEqual("Available (4)", value["states"][-1]["uiPixels"])
        value = run([{"type": "draw", "text": "Available (Home)"}],
                    cache("Available (Home)", "Available ({0})", "任务（{0}）"))
        self.assertEqual("Available (Home)", value["states"][-1]["uiPixels"])

    def test_derived_own_draw_override_captures_once_and_late_repaints(self):
        value = run([{"type": "override", "text": "Visible body."},
                     {"type": "cache", "entries": cache("Visible body.", "Visible body.", "可见正文。") }])
        self.assertEqual(["Visible body."], [m["text"] for m in value["messages"] if m["type"] == "capture"])
        self.assertEqual("可见正文。", value["states"][-1]["overridePixels"])

    def test_unknown_native_control_is_not_replayed_by_late_ui_cache(self):
        source = r"\CE[7]Current body."
        value = run([{"type": "draw", "text": source},
                     {"type": "cache", "entries": cache(source, source, r"\CE[7]当前正文。") }])
        self.assertEqual(1, value["states"][-1]["controlCalls"])
        self.assertEqual("Current body.", value["states"][-1]["uiPixels"])

    def test_numeric_runs_preserve_sign_decimal_and_reordered_plain_values(self):
        source = "HP: -12.5/+3.75"
        value = run([{"type": "draw", "text": source}],
                    cache(source, "HP: -{0}.{1}/+{2}.{3}", "生命：-{0}.{1}/+{2}.{3}"))
        self.assertEqual("生命：-12.5/+3.75", value["states"][-1]["uiPixels"])
        value = run([{"type": "draw", "text": "First 12, second 3."}],
                    cache("First 12, second 3.", "First {0}, second {1}.", "后者{1}，前者{0}。"))
        self.assertEqual("后者3，前者12。", value["states"][-1]["uiPixels"])

    def test_literal_braces_repeated_placeholder_and_ordinal_matching(self):
        source = "{label} Count 4/4"
        value = run([{"type": "draw", "text": source}],
                    cache(source, "{{label}} Count {0}/{0}", "{{标签}}计数{0}/{0}"))
        self.assertEqual("{标签}计数4/4", value["states"][-1]["uiPixels"])
        for actual in ("{label} Count 4/5", "{label} Count 4/4 extra", "{Label} Count 4/4"):
            with self.subTest(actual=actual):
                value = run([{"type": "draw", "text": actual}],
                            cache(actual, "{{label}} Count {0}/{0}", "{{标签}}计数{0}/{0}"))
                self.assertEqual(actual, value["states"][-1]["uiPixels"])

    def test_exact_actual_cache_precedes_numeric_template_without_formatting_literal_placeholder(self):
        source = "Literal {0}, count 4."
        entries = cache(source, source, "字面{0}，计数4。")
        entries.update(cache(source, "Literal {0}, count {1}.", "字面{0}，模板计数{1}。"))
        value = run([{"type": "draw", "text": source}], entries)
        self.assertEqual("字面{0}，计数4。", value["states"][-1]["uiPixels"])

    def test_template_bounds_and_ui_capture_character_limit(self):
        for template in ("Count {4096}", "Count {000}", "Count {9999999999}"):
            with self.subTest(template=template):
                value = run([{"type": "draw", "text": "Count 4"}], cache("Count 4", template, "计数{0}"))
                self.assertEqual("Count 4", value["states"][-1]["uiPixels"])
        value = run([{"type": "draw", "text": "A" * 50001}])
        self.assertEqual([], [m for m in value["messages"] if m["type"] == "capture"])


if __name__ == "__main__":
    unittest.main()
