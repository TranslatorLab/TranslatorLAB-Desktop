import json
import os
import pathlib
import subprocess
import tempfile
import types
import unittest
from unittest import mock

from test_bridge_static import load_bridge_class, write_cache
from test_rpgmaker_bridge import BRIDGE as RPG_BRIDGE, NODE


def make_renpy(source, target, cache_path=None):
    namespace, bridge_type = load_bridge_class()
    with mock.patch.dict(os.environ, {
        "EN_CN_LT_SOURCE_LANGUAGE": source,
        "EN_CN_LT_TARGET_LANGUAGE": target,
        "EN_CN_LT_DISCOVERY_MODE": "directory",
        "EN_CN_LT_CACHE_PATH": str(cache_path) if cache_path else "",
        "EN_CN_LT_PORT": "38123",
    }, clear=True):
        bridge = bridge_type()
        bridge.enabled = True
    namespace["renpy"] = types.SimpleNamespace(predicting=lambda: False)
    return bridge


def rpg_scenario(source, target, values, cache=None, live_reply=None):
    if NODE is None:
        raise unittest.SkipTest("Node.js unavailable")
    # Exercise the production wrappers inside a VM with an in-memory socket.
    # No server, game process or network connection is opened.
    script = r'''
const fs = require("fs"), path = require("path"), vm = require("vm");
const EventEmitter = require("events");
const request = JSON.parse(fs.readFileSync(0, "utf8"));
const messages = [], intervals = [], timers = [];
class Socket extends EventEmitter {
  setEncoding() {}
  write(value) { messages.push(JSON.parse(value)); }
}
const socket = new Socket();
const context = {
  Buffer, console, __dirname: path.join(request.root, "bridge", "rpgmaker"),
  process: {pid: 123, env: {
    EN_CN_LT_PORT: "38123", EN_CN_LT_SOURCE_LANGUAGE: request.source,
    EN_CN_LT_RPGM_WEB_ROOT: request.root,
    EN_CN_LT_TARGET_LANGUAGE: request.target,
    EN_CN_LT_CACHE_PATH: path.join(request.root, "translations.json"),
    EN_CN_LT_DISCOVERY_MODE: request.liveReply ? "live" : "directory"
  }},
  require: name => name === "net" ? {createConnection: () => socket} : require(name),
  setInterval: callback => { intervals.push(callback); return {unref() {}}; },
  setTimeout: callback => { timers.push(callback); return {unref() {}}; },
  clearTimeout() {},
  Game_Message: function () {this._texts = []; this._choices = [];},
  Window_Base: function () {},
  Window_Command: function () {}
};
context.Game_Message.prototype.add = function (text) {this._texts.push(text);};
context.Game_Message.prototype.setChoices = function (choices) {this._choices = choices;};
context.Window_Base.prototype.drawText = function (text) {return text;};
context.Window_Base.prototype.drawTextEx = function (text) {return text;};
context.Window_Command.prototype.addCommand = function (name) {return name;};
context.$gameMessage = new context.Game_Message();
vm.runInNewContext(fs.readFileSync(request.bridge, "utf8"), context);
socket.emit("connect");
socket.emit("data", JSON.stringify({type:"bridge_reset"}) + "\n");
const window = new context.Window_Base();
const drawn = [];
for (const value of request.values) {
  drawn.push(window.drawText(value));
  context.$gameMessage.add(value);
  context.$gameMessage.setChoices([value]);
}
// Complete the simulated JS turn so the bridge's atomic message-page flush
// runs. No real timer, sleep, network connection or provider is used here.
timers.splice(0).forEach(callback => callback());
if (request.liveReply) {
  const lookup = messages.find(message => message.type === "lookup" && message.kind === "ui");
  if (!lookup) throw new Error("missing live UI lookup");
  socket.emit("data", JSON.stringify(Object.assign({}, lookup,
    {type:"translation", translation:request.liveReply})) + "\n");
  window.drawText(request.liveReply);
}
process.stdout.write(JSON.stringify({messages, drawn, texts: context.$gameMessage._texts}));
'''
    with tempfile.TemporaryDirectory(prefix="multilingual-bridge-") as temporary:
        root = pathlib.Path(temporary)
        (root / "data").mkdir()
        (root / "js").mkdir()
        write_cache(root / "translations.json", cache or {}, revision=1)
        payload = dict(root=str(root), bridge=str(RPG_BRIDGE), source=source,
                       target=target, values=values, liveReply=live_reply)
        result = subprocess.run([NODE, "-e", script], input=json.dumps(payload),
                                text=True, encoding="utf-8", capture_output=True,
                                timeout=15, check=False)
    if result.returncode:
        raise AssertionError(result.stderr or result.stdout)
    return json.loads(result.stdout)


def rpg_capture_entries(messages):
    """Preserve message order and original fields across both capture protocols."""
    entries = []
    for message in messages:
        if message.get("type") == "capture":
            entries.append(message)
        elif message.get("type") == "capture_screen":
            if not isinstance(message.get("entries"), list):
                raise AssertionError("A screen capture must carry the complete entry list")
            entries.extend(message["entries"])
    return entries


class MultilingualCaptureTests(unittest.TestCase):
    def mixed_ui(self, source_table=None):
        bridge = make_renpy("en", "zh-CN")
        engine = bridge._observe_ui_widget.__globals__["renpy"]
        engine.translation = types.SimpleNamespace(translate_string=lambda text, language:
            (source_table or {}).get(language, {}).get(text, text))
        bridge.source_renpy_language = "english"

        class Widget:
            def __init__(self, text):
                self.text = [text]
                self.text_parameter = [text]
                self._location = ("game/sandbox.rpy", 769)

            def set_text(self, text, scope=None, substitute=False, update=True):
                self.text = [text]
                self.text_parameter = [text]
                return True

        bridge.ui_text_original_set_text = Widget.set_text
        return bridge, Widget, engine

    def test_dlss5_notifications_never_enter_translation_but_matching_game_labels_do(self):
        bridge, Widget, _ = self.mixed_ui()
        notice = Widget("DLSS5 started")
        notice._en_cn_dlss5_notice = True
        game = Widget("DLSS5 started")
        with mock.patch.object(bridge, "_report_capture") as capture, \
                mock.patch.object(bridge, "_request") as request, \
                mock.patch.object(bridge, "_record_runtime_progress", return_value=True):
            bridge._observe_ui_widget(notice)
            capture.assert_not_called()
            request.assert_not_called()
            self.assertNotIn(id(notice), bridge.ui_bindings)
            bridge._observe_ui_widget(game)
            self.assertEqual("DLSS5 started", capture.call_args.args[1])

    def test_english_game_captures_russian_residue_but_not_russian_target_output(self):
        self.assertTrue(make_renpy("en", "zh-CN")._eligible_ui_text("Тренировать ловкость"))
        self.assertTrue(make_renpy("en", "zh-CN")._eligible_ui_text("Train ловкость"))
        self.assertFalse(make_renpy("en", "ru")._eligible_ui_text("Тренировать ловкость"))
        self.assertFalse(make_renpy("en", "zh-CN")._eligible_ui_text("训练敏捷"))

    def test_visible_russian_uses_exact_english_table_for_capture_and_apply(self):
        bridge, Widget, _ = self.mixed_ui({"english": {"Тренировать ловкость": "Train agility"}})
        widget = Widget("Тренировать ловкость")
        # Actual sandbox/combat screens interpolate this value after native TL.
        widget.text_parameter = ["[info_text]"]
        with mock.patch.object(bridge, "_report_capture") as capture, \
                mock.patch.object(bridge, "_request") as request, \
                mock.patch.object(bridge, "_record_runtime_progress", return_value=True), \
                mock.patch.object(bridge, "_record_ui_progress_once", wraps=bridge._record_ui_progress_once) as progress:
            bridge._observe_ui_widget(widget)
        self.assertEqual("Train agility", capture.call_args.args[1])
        self.assertEqual("Train agility", request.call_args.args[1])
        self.assertEqual("Train agility", progress.call_args.args[2])
        binding = bridge.ui_bindings[id(widget)]
        self.assertEqual("Тренировать ловкость", binding["expected"])
        self.assertTrue(bridge._apply_ui_binding(binding, "训练敏捷", acknowledge=False))
        self.assertEqual(["训练敏捷"], widget.text)
        self.assertEqual(["[info_text]"], widget.text_parameter)

    def test_unmapped_russian_is_submitted_without_becoming_punctuation(self):
        bridge, Widget, _ = self.mixed_ui()
        widget = Widget("Неизвестная подсказка")
        with mock.patch.object(bridge, "_report_capture") as capture, \
                mock.patch.object(bridge, "_request") as request:
            bridge._observe_ui_widget(widget)
        self.assertEqual("Неизвестная подсказка", capture.call_args.args[1])
        self.assertEqual("Неизвестная подсказка", request.call_args.args[1])

    def test_hover_change_rejects_late_english_alias_result(self):
        bridge, Widget, _ = self.mixed_ui({"english": {"Тренировать ловкость": "Train agility"}})
        widget = Widget("Тренировать ловкость")
        bridge._observe_ui_widget(widget)
        binding = bridge.ui_bindings[id(widget)]
        widget.set_text("Тренировать силу")
        self.assertFalse(bridge._apply_ui_binding(binding, "训练敏捷", acknowledge=False))
        self.assertEqual(["Тренировать силу"], widget.text)

    def test_russian_alias_preserves_tags_variables_whitespace_and_native_language(self):
        raw = "{b}Тренировать [hero]{/b}"
        bridge, _, engine = self.mixed_ui({"english": {raw: "{b}Train [hero]{/b}"}})
        self.assertEqual("  {b}Train [hero]{/b} ", bridge._source_layer_visible_text("  " + raw + " "))
        for invalid in ("Train [hero]", "{b}Train [other]{/b}", "", "训练敏捷", "Тренировать ловкость"):
            engine.translation.translate_string = lambda text, language: invalid
            self.assertEqual(raw, bridge._source_layer_visible_text(raw))
        engine.translation.translate_string = lambda text, language: "Train agility"
        self.assertEqual("", bridge._source_layer_visible_text(""))
        self.assertEqual("训练敏捷", bridge._source_layer_visible_text("训练敏捷"))
        bridge.native_language = "cn"
        engine.game = types.SimpleNamespace(preferences=types.SimpleNamespace(language="english"))
        self.assertEqual("Тренировать ловкость", bridge._source_layer_visible_text("Тренировать ловкость"))

    def test_native_menu_russian_gap_borrows_source_but_native_chinese_wins(self):
        bridge, _, engine = self.mixed_ui({"english": {"Тренировать ловкость": "Train agility"},
                                          "cn": {"Тренировать силу": "训练力量"}})
        bridge.native_language = bridge.bundled_native_language = "cn"
        engine.game = types.SimpleNamespace(preferences=types.SimpleNamespace(language="cn"))
        self.assertEqual("Train agility", bridge._source_layer_menu_text("Тренировать ловкость"))
        self.assertEqual("训练力量", bridge._source_layer_menu_text("Тренировать силу"))

    def test_source_table_exact_whitespace_key_is_not_lost_before_lookup(self):
        bridge, _, _ = self.mixed_ui({"english": {" Блокировать атаку ": " Block attack "}})
        self.assertEqual(" Block attack ", bridge._source_layer_visible_text(" Блокировать атаку "))

    def test_renpy_selected_source_scripts_and_target_pairs(self):
        samples = {"en": "Settings", "ja": "設定", "ru": "Настройки", "auto": "설정"}
        for source, text in samples.items():
            for target in ("zh-CN", "ja", "ko"):
                with self.subTest(source=source, target=target):
                    bridge = make_renpy(source, target)
                    self.assertEqual(source != target, bridge._eligible_ui_text(text))
        self.assertFalse(make_renpy("en", "zh-CN")._eligible_ui_text("设置 Settings"))
        self.assertTrue(make_renpy("ja", "zh-CN")._eligible_ui_text("一緒に帰ろう"))

    def test_renpy_actual_dynamic_ui_is_captured_without_latin(self):
        for source, text in (("ja", "設定"), ("ru", "Сохранить"), ("auto", "继续")):
            bridge = make_renpy(source, "zh-CN")
            # A normal weak-referenceable object matches a real Text widget.
            class Widget:
                pass
            widget = Widget()
            widget.text = [text]
            with mock.patch.object(bridge, "_report_capture") as capture, \
                    mock.patch.object(bridge, "_request") as request:
                bridge._observe_ui_widget(widget)
            self.assertEqual(text, capture.call_args.args[1])
            self.assertEqual(text, request.call_args.args[1])

    def test_renpy_cache_outputs_stop_loops_for_shared_scripts_and_auto(self):
        for source, original, output in (("ja", "設定", "设置"),
                                         ("auto", "Settings", "설정"),
                                         ("ru", "Настройки", "設定")):
            bridge = make_renpy(source, "ko" if source == "auto" else "ja" if source == "ru" else "zh-CN")
            bridge._store_cached("ui", original, output)
            self.assertFalse(bridge._eligible_ui_text(output))
            self.assertFalse(bridge._eligible_ui_text("{b}" + output + "{/b}"))

    def test_renpy_cache_outputs_respect_language_pair_and_names(self):
        with tempfile.TemporaryDirectory() as temporary:
            cache = pathlib.Path(temporary) / "translations.json"
            write_cache(cache, {
                "ja\x1ezh-CN\x1ename\x1e太郎": "大郎",
                "en\x1ezh-CN\x1eui\x1eUnused": "設定",
            }, revision=2)
            bridge = make_renpy("ja", "zh-CN", cache)
            self.assertTrue(bridge._eligible_ui_text("設定"))
            self.assertFalse(bridge._eligible_ui_text("大郎"))
            self.assertEqual("大郎", bridge._cached("name", "太郎", "different-scene"))

    def test_renpy_technical_and_placeholder_only_values_still_skip(self):
        for source in ("en", "ja", "ru", "auto"):
            bridge = make_renpy(source, "zh-CN")
            for text in ("https://example.com/設定", "C:/image.png", "0123456789abcdef0123456789abcdef",
                         "player_name", "__RPT_001__", "[player_name]", "{color=#fff}123{/color}"):
                with self.subTest(source=source, text=text):
                    self.assertFalse(bridge._eligible_ui_text(text))

    def test_rpg_selected_languages_capture_dialogue_choices_and_ui(self):
        for source, target, text in (("ja", "zh-CN", "設定"), ("ru", "ja", "Сохранить"),
                                     ("auto", "ko", "继续"), ("en", "ko", "Settings")):
            result = rpg_scenario(source, target, [text])
            kinds = {entry["kind"] for entry in rpg_capture_entries(result["messages"])
                     if entry.get("text") == text}
            self.assertEqual({"dialogue", "menu", "ui"}, kinds)

    def test_rpg_real_cache_outputs_block_recapture_without_kanji_guess(self):
        result = rpg_scenario("ja", "zh-CN", ["設定", "设置", "未翻訳"], {
            "ja\x1ezh-CN\x1eui\x1e設定": "设置",
            "en\x1ezh-CN\x1eui\x1eForeign": "未翻訳",
        })
        captured = [entry.get("text") for entry in rpg_capture_entries(result["messages"])]
        self.assertIn("設定", captured)
        self.assertIn("未翻訳", captured)
        self.assertNotIn("设置", captured)
        self.assertEqual("设置", result["drawn"][0])

    def test_rpg_live_reply_updates_output_identity_and_technical_ui_skips(self):
        result = rpg_scenario("auto", "ja", ["Настройки"], live_reply="設定")
        self.assertFalse(any(message.get("text") == "設定" and message.get("type") in ("lookup", "capture")
                             for message in result["messages"]))
        technical = ["https://example.com/file.png", "player_name", "__RPT_001__", "\\V[1]"]
        result = rpg_scenario("auto", "zh-CN", technical)
        self.assertFalse(any(message.get("kind") == "ui" and message.get("type") == "capture"
                             for message in result["messages"]))


if __name__ == "__main__":
    unittest.main()
