"""RPG Maker MV/MZ event roles and runtime presentation, isolated from real games."""
import json
import pathlib
import subprocess
import unittest

from test_rpgmaker_bridge import BRIDGE, NODE, extract_document
from test_rpgmaker_screens import last_screen, operation, page, run
from test_rpgmaker_visible_display import run as visible


def key(kind, text, context=None):
    return "\x1e".join(["en", "zh-CN", kind] + ([context] if context else []) + [text])


def probe(**request):
    if NODE is None:
        raise unittest.SkipTest("Node.js unavailable")
    result = subprocess.run([NODE, str(pathlib.Path(__file__).with_name("rpgmaker_memory_probe.js"))],
                            input=json.dumps(request), encoding="utf8", capture_output=True,
                            timeout=15, check=True)
    value = json.loads(result.stdout)
    if not value["documentsUnchanged"] or value["modelInvoked"]:
        raise AssertionError("Runtime probe must preserve game data and avoid providers")
    return value


def pairs(entries):
    return [(e["kind"], e["text"]) for e in entries]


class RpgMakerRoleTests(unittest.TestCase):
    def test_static_database_roles_and_editor_metadata(self):
        for table in ("Items", "Classes", "Armors", "Skills", "States", "Weapons", "Enemies"):
            with self.subTest(table=table):
                item = {"name": "Spark", "note": "private", "message1": "A flash!", "description": "Bright"}
                rows = pairs(extract_document(table + ".json", [None, item]))
                self.assertIn(("ui", "Spark"), rows)
                self.assertNotIn(("name", "Spark"), rows)
                self.assertNotIn("private", [text for _, text in rows])
                if table in ("Skills", "States"):
                    self.assertIn(("ui", "A flash!"), rows)
                if table in ("Items", "Armors", "Skills", "Weapons"):
                    self.assertIn(("description", "Bright"), rows)
        self.assertEqual([], extract_document("MapInfos.json", [None, {"name": "Test room"}]))
        rows = extract_document("Map007.json", {"displayName": "Town", "events": [{"name": "Control"}]})
        self.assertEqual([("ui", "Town")], pairs(rows))

    def test_quest_steps_and_custom_arrays_only_emit_display_fields(self):
        rows = extract_document("Quests.json", [None, {"name": "Find it", "desc": "Search!",
            "steps": [["Look outside", False, 1, 1, False, "unused script", True], ["<Empty>"]],
            "rewards": [{"name": "Internal key"}]}])
        self.assertEqual([("ui", "Find it"), ("description", "Search!"), ("description", "Look outside")], pairs(rows))
        custom = extract_document("Custom.json", {"objectives": ["Walk", "Sit"], "script": "Hidden"})
        self.assertEqual([("ui", "Walk"), ("ui", "Sit")], pairs(custom))

    def test_interrupted_speech_keeps_event_keys_and_choice_role(self):
        commands = [(101, ["", 0, 0, 2]), (401, ["--Wait for me!"]), (401, [r"\C[2]--Wait!\C[0]"]),
                    (105, [2, False]), (405, ["-- And so it ended."]),
                    (102, [["--Wait for me!", "--待って！"], -1, 0]), (402, [0, "--Old choice!"])]
        rows = extract_document("CommonEvents.json", [None, {"id": 1,
            "list": [{"code": code, "parameters": params} for code, params in commands]}])
        self.assertEqual([("dialogue", "--Wait for me!"), ("dialogue", r"\C[2]--Wait!\C[0]"),
                          ("dialogue", "-- And so it ended."), ("menu", "--Wait for me!"),
                          ("menu", "--待って！")], pairs(rows))

    def test_event_metadata_and_popups_follow_engine_argument_positions(self):
        commands = [(101, ["FaceFile", 0, 0, 2, "Ada"]), (401, ["Hello there."]),
                    (320, [1, "Emma"]), (324, [1, "Captain"]), (325, [1, "An adventurer."]),
                    (102, [["Run"], -1, 0]), (402, [0, "Repeated metadata"]),
                    (356, ["D_TEXT Caught a fish 24"]), (356, ["D_TEXT_SETTING ALIGN RIGHT"]),
                    (356, ["ShowInfo Unlocked"]), (356, ["LL_InfoPopupWIndowMV showWindow Notice 120 auto 60 0"]),
                    (357, ["Plugin", "Show", "Editor", {"Button Text": "Shop", "pictureFile": "Logo"}])]
        rows = extract_document("CommonEvents.json", [None, {"id": 1,
            "list": [{"code": code, "parameters": params} for code, params in commands]}])
        self.assertEqual([("name", "Ada"), ("dialogue", "Hello there."), ("name", "Emma"),
            ("name", "Captain"), ("description", "An adventurer."), ("menu", "Run"),
            ("ui", "Caught a fish"), ("ui", "Unlocked"), ("ui", "Notice"), ("ui", "Shop")], pairs(rows))
        self.assertEqual("Ada", rows[1]["speaker_display"])

    @unittest.skipUnless(NODE, "Node.js unavailable")
    def test_enabled_nested_plugin_parameters_keep_ui_kind_and_skip_disabled_plugins(self):
        script = r"""
process.env.EN_CN_LT_RPGM_TEST='1';
const api=require(process.argv[1]);
const rows=api.extractPluginParameters([
    {name:'Disabled',status:false,parameters:{text:'Hidden'}},
    {name:'Visible',status:true,parameters:{list:JSON.stringify([JSON.stringify({
        'Command Text':'Display',description:'Help',image:'Hidden',itemId:'Private',
        'Speaker Name':'Kira','Reward Message':'Reward',scriptText:'Internal',help:'this.action()',
        title:'logo.png', text:'true'})])}}
]);
process.stdout.write(JSON.stringify(rows));
"""
        value = subprocess.run([NODE, "-e", script, str(BRIDGE)], encoding="utf8",
                               capture_output=True, check=True, timeout=15)
        self.assertEqual([("ui", "Display"), ("ui", "Help"), ("name", "Kira"), ("ui", "Reward")],
                         pairs(json.loads(value.stdout)))

    def test_dtext_picture_preserves_final_newline_and_reuses_individual_command_labels(self):
        source = "  Energy used: 2\nRest\n"
        begin = [{"type": "changePicture", "text": source, "originalValue": source}, {"type": "dynamic"}]
        first = {key("ui", "Energy used: 2"): "消耗体力：2"}
        result = visible(begin + [{"type": "cache", "entries": first}, {"type": "cache", "entries": {
            **first, key("ui", "Rest"): "休息"}}])
        self.assertEqual("  消耗体力：2\nRest\n", result["states"][-2]["picturePixels"])
        self.assertEqual("  消耗体力：2\n休息\n", result["states"][-1]["picturePixels"])
        self.assertEqual(source, result["currentPictureSource"])
        whole = {key("ui", source.strip()): "体力减二\n休息一下"}
        result = visible([{"type": "cache", "entries": whole}] + begin)
        self.assertEqual("  体力减二\n休息一下\n", result["states"][-1]["picturePixels"])
        self.assertEqual(source, result["currentPictureSource"])

    def test_only_declared_legacy_table_name_can_fill_ui_and_no_story_cross_kind(self):
        entries = {key("name", "Rose"): "玫瑰", key("dialogue", "Run"): "快跑！", key("menu", "Leave"): "离开"}
        result = probe(documents={"Items.json": [None, {"name": "Rose"}]}, entries=entries,
            drawTexts=["Rose", "Run", "Leave"],
            operations=[{"type": "message", "text": "Rose"}, {"type": "choices", "choices": ["Rose", "Run"]}])
        self.assertEqual(["玫瑰", "Run", "Leave"], result["drawn"])
        self.assertEqual(["Rose"], result["texts"])
        self.assertEqual(["Rose", "Run"], result["choices"])
        self.assertEqual(["Rose"], probe(entries=entries, drawTexts=["Rose"])["drawn"])
        conflict = {"Actors.json": [None, {"name": "Rose"}], "Items.json": [None, {"name": "Rose"}]}
        draws = [{"type": t, "text": "Rose"} for t in ("actor", "item", "nameBox")]
        self.assertEqual(["玫瑰", "Rose", "玫瑰"], probe(documents=conflict, entries=entries, windowDraws=draws)["windowDraws"])
        entries[key("ui", "Rose")] = "花朵"
        self.assertEqual(["玫瑰", "花朵", "玫瑰"], probe(documents=conflict, entries=entries, windowDraws=draws)["windowDraws"])

    def test_window_roles_keep_commands_separate_from_choice_action_and_description(self):
        document = page(["Hello"], choice=["Stay"])
        document["events"][1]["pages"][0]["list"][0]["parameters"].append("Ada")
        result = probe(documents={"Map001.json": document, "Items.json": [None, {"name": "Potion", "description": "Heal"}]},
            operations=[{"type": "choices", "choices": ["Stay"]}],
            windowDraws=[{"type": "choice", "text": "Stay"}, {"type": "command", "text": "Stay"},
                         {"type": "nameBox", "text": r"\c[0]Ada"}, {"type": "help", "text": "Heal"}])
        self.assertEqual([("ui", "Stay"), ("name", "Ada"), ("description", "Heal")],
                         pairs([m for m in result["messages"] if m["type"] == "capture"]))
        for item in result["windowDraws"][:2]:
            self.assertEqual({"symbol": "original-action", "enabled": False, "ext": 71,
                              "name": "Stay", "drawn": "Stay"}, item)

    def test_yep_last_box_sets_one_speaker_without_becoming_a_spoken_line(self):
        box = r"  \n<\C[2] Alice \C[0]>  "
        doc = page(["First.", "Second.", box], choice=["Go"])
        result = run({"documents": {"Map001.json": doc}, "operations": [operation()],
                      "entries": {key("name", "Alice"): "艾丽丝"}})
        self.assertEqual(["First.", "Second.", box.replace("Alice", "艾丽丝")], result["texts"])
        rows = last_screen(result)["entries"]
        self.assertEqual([("dialogue", "First."), ("dialogue", "Second."), ("menu", "Go")], pairs(rows))
        self.assertEqual(["Alice", "Alice", ""], [r["speaker_display"] for r in rows])
        self.assertTrue(any(row.startswith("v1\tname\t") for row in result["progress"]))

    def test_yep_conflicting_and_cross_command_names_are_not_inherited(self):
        doc = page([r"\N<Ada>", "Who?", r"\NR<Bea>"], choice=["Go"])
        commands = doc["events"][1]["pages"][0]["list"]
        commands.extend([{"code": 401, "parameters": ["Next."]},
                         {"code": 401, "parameters": [r"\NDC<Clara>Hello."]}])
        rows = extract_document("Map001.json", doc)
        self.assertEqual(["", "Clara", "Clara"], [r["speaker_display"] for r in rows if r["kind"] == "dialogue"])
        self.assertEqual(["Ada", "Bea", "Clara"], [r["text"] for r in rows if r["kind"] == "name"])
        self.assertEqual(r"\NDC<Clara>Hello.", rows[-1]["text"])

    def test_control_and_punctuation_only_lines_leave_no_phantom_dialogue(self):
        lines = [r"\n", r"\n<\v[2]> ...", r"\n<Ada>}", r"\n<Inn Owner>}", r"Hello, \V[2]!"]
        doc = page(lines)
        self.assertEqual([("name", "Ada"), ("name", "Inn Owner"), ("dialogue", lines[-1])],
                         pairs(extract_document("Map001.json", doc)))
        value = run({"documents": {"Map001.json": doc}, "operations": [operation()],
                     "entries": {key("name", "Ada"): "艾达", key("name", "Inn Owner"): "旅店老板"}})
        self.assertEqual(lines[:2] + [r"\n<艾达>}", r"\n<旅店老板>}", lines[-1]], value["texts"])
        self.assertEqual([("dialogue", lines[-1])], pairs(last_screen(value)["entries"]))
        self.assertEqual("", last_screen(value)["entries"][0]["speaker_display"])
        live = visible([{"type": "add", "text": r"Hello, \V[20]!"}, {"type": "start"}])
        self.assertEqual([("dialogue", "Hello, Learn!")], pairs(last_screen(live)["entries"]))

    def test_yep_wordwrap_and_late_names_keep_frames_and_never_restart_native_dialogue(self):
        box = r"\.\NT5<Yara>\!"
        result = run({"engine": "yep", "wordWrap": True, "documents": {"Map001.json": page(["Good day.", "", box])},
            "operations": [operation(), {"type": "start"}, {"type": "cache", "entries": {
                key("name", "Yara"): "雅拉", key("dialogue", "Good day."): "你好。"}}],
            "entries": {key("dialogue", "Good day."): "你好。"}})
        self.assertEqual(["<WordWrap>你好。", "<WordWrap>", "<WordWrap>" + box.replace("Yara", "雅拉")], result["texts"])
        self.assertEqual(1, result["states"][-1]["messageStarts"])
        self.assertEqual([("dialogue", "Good day.")], pairs(last_screen(result)["entries"]))
        self.assertEqual([("name", "Yara")], pairs([m for m in result["messages"] if m["type"] == "capture"]))

    def test_yep_direct_and_replaced_slots_preserve_variables_and_reject_injected_controls(self):
        dynamic = r"\N<\C[2]\N[1]>"
        value = run({"operations": [{"type": "add", "text": dynamic}, {"type": "add", "text": r"\N<Ada>"},
                     {"type": "add", "text": "Welcome!"}], "entries": {key("name", "Ada"): r"\CE[1]Bad"}})
        self.assertEqual([dynamic, r"\N<Ada>", "Welcome!"], value["texts"])
        self.assertEqual([("dialogue", "Welcome!")], pairs(last_screen(value)["entries"]))
        replaced = visible([{"type": "replaceText", "texts": [r"\N<Ada>", "Welcome!"]},
            {"type": "cache", "entries": {key("name", "Ada"): "艾达"}},
            {"type": "replaceSlot", "index": 0, "text": r"\N<Bea>"},
            {"type": "cache", "entries": {key("name", "Ada"): "旧角色"}}])
        self.assertEqual([r"\N<艾达>", "Welcome!"], replaced["states"][1]["texts"])
        self.assertEqual([r"\N<Bea>", "Welcome!"], replaced["texts"])

    def test_multiline_and_long_runtime_rows_cannot_erase_the_whole_screen(self):
        for value in ("Good\nmorning", "Welcome\tback", "B" * 550):
            with self.subTest(value=value):
                result = run({"operations": [{"type": "add", "text": "Hello"}, {"type": "add", "text": value},
                    {"type": "choices", "choices": ["Wait\nhere", "Go"]}]})
                rows = last_screen(result)["entries"]
                self.assertEqual(["Hello", value, "Wait\nhere", "Go"], [r["text"] for r in rows])
                for row in rows[1:3]:
                    self.assertRegex(row["location"], "^rpgm:runtime:(dialogue|menu):display:[a-f0-9]{64}$")
                    self.assertEqual(row["context"], row["location"])
        replaced = visible([{"type": "replaceText", "texts": ["Hello\nthere"]},
                            {"type": "replaceChoices", "choices": ["Stay\nhere"]}])
        self.assertEqual([("dialogue", "Hello\nthere"), ("menu", "Stay\nhere")], pairs(last_screen(replaced)["entries"]))

    def test_mixed_player_name_and_font_wrapped_popup_reuse_cache_without_mutating_controls(self):
        row = "Hi, 小明! Are we going now?"
        result = probe(entries={key("dialogue", row): "小明，我们现在去吗？", key("ui", "Got it"): "收到了",
                                key("name", "Ada"): "艾达"},
            operations=[{"type": "message", "text": row}], drawTexts=[r"\FS[28]Got it"],
            windowDraws=[{"type": "nameBox", "text": r"\c[0]Ada"}])
        self.assertEqual(["小明，我们现在去吗？"], result["texts"])
        self.assertEqual([r"\FS[28]收到了"], result["drawn"])
        self.assertEqual([r"\c[0]艾达"], result["windowDraws"])

    def test_mz_late_choice_refresh_keeps_action_callback(self):
        result = run({"engine": "mz", "documents": {"Map001.json": page(["Ready?"], choice=["Wait", "Go"])},
            "operations": [operation(), {"type": "cache", "entries": {key("menu", "Go"): "走"}},
                           {"type": "choiceCallback", "value": 1}]})
        self.assertEqual(["Wait", "走"], result["choices"])
        self.assertEqual({"0": 1}, result["choiceBranch"])
        self.assertEqual(1, result["states"][-1]["choiceRefreshes"])
