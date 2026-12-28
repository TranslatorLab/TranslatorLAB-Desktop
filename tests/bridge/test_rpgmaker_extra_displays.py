"""Presentation-only plugin adapters against the production bridge and a memory cache."""
import json
import pathlib
import subprocess
import unittest

from test_rpgmaker_bridge import BRIDGE, NODE


FIXTURE = pathlib.Path(__file__).with_name("rpgmaker_screen_fixture.js")

PLUGINS = r"""
    class Surface {
        constructor() {
            this.width = 160; this.height = 24;
            this.context = {measureText: text => ({width: text.length})};
        }
        drawText(text, x, y, width) { this.text = text; this.widthUsed = width; }
        fillRect() {}
        clear() { this.text = ''; }
    }
    const info = context._PD_EventInfomation = {
        infoSprite: [],
        setInformation(id, text) {
            const sprite = this.infoSprite[id] = {x: 8, y: -60, bitmap: new Surface()};
            sprite.bitmap.drawText(text);
            return id;
        }
    };
    const popup = new context.Window_Base();
    context.CommonPopupManager = {window: () => popup};
    context.$gameMap = {displayName: () => 'Eastern Heights'};
    interpreter.animationMapName = function(params) { return this.refreshMapName(params); };
    interpreter.refreshMapName = function(params) {
        return Array.from(params.text || context.$gameMap.displayName(), ch => popup.drawTextEx(ch)).join('');
    };
    const data = context.$gameVariables = {_data: [0, 'Ready', 42]};
    context.CBR_eroStatusState = {numOrigin: [1], num: [1], now: 0};
    const row = {show: true, subject: request.subject || 'Rank: \\V[1] (\\V[2])'};
    context.CBR_eroStatus = [{t: [row], p: []}];
    context.Window_EroStatus = class {
        constructor() { this.contents = new Surface(); this._CBR_complete = false; }
        CBR_complete() { return this._CBR_complete; }
        update() {
            if (this.CBR_complete()) return;
            const native = row.subject.replace(/\\V\[(\d+)\]/g, (_, n) => data._data[n]);
            this.contents.drawText(native, 0, 0, this.contents.context.measureText(native).width);
            if (this.fail) throw new Error('native error');
            this._CBR_complete = true;
        }
    };
    const status = new context.Window_EroStatus();
    const originalMeasure = status.contents.context.measureText;
    const assert = require('assert').strict;
"""

OPERATIONS = r"""
        if (operation.type === 'label') {
            assert.equal(info.setInformation(1, operation.text), 1);
            context.first = context.first || info.infoSprite[1];
        }
        if (operation.type === 'map') {
            const params = Object.freeze({text: operation.text});
            context.renderedMap = new context.Game_Interpreter().animationMapName(params);
        }
        if (operation.type === 'status') {
            status.fail = operation.fail;
            if (status.fail) assert.throws(() => status.update(), /native error/);
            else status.update();
            assert.equal(status.contents.context.measureText, originalMeasure);
            assert.equal(status.contents.drawText, Surface.prototype.drawText);
        }
        if (operation.type === 'leave') context.SceneManager._scene = {_windowLayer: {children: []}};
        state(operation.type);
        const label = info.infoSprite[1];
        Object.assign(states[states.length-1], {
            first: context.first && context.first.bitmap.text,
            label: label && [label.bitmap.text, label.x, label.y],
            status: [status.contents.text, status.contents.widthUsed, status._CBR_complete],
            source: [row.subject, data._data], map: context.renderedMap
        });
"""


def run(operations, entries=None, bridge=BRIDGE, subject=None):
    if not NODE:
        raise unittest.SkipTest("Node.js unavailable")
    script = FIXTURE.read_text(encoding="utf-8").split("if(require.main===module)")[0]
    anchor = "    const messageWindow = new context.Window_Message();"
    script = script.replace(anchor, PLUGINS + anchor)
    script = script.replace("    connect();", "    connect(); context.SceneManager._scene._windowLayer.children.push(status);")
    script = script.replace("        state(operation.label||operation.type);", OPERATIONS)
    request = {"operations": operations, "bridgePath": str(bridge), "sourceLanguage": "auto", "entries": entries,
               "subject": subject}
    script += "\nprocess.stdout.write(JSON.stringify(runScreenProbe(" + json.dumps(request) + ")));"
    result = subprocess.run([NODE, "-"], input=script, encoding="utf-8", capture_output=True, timeout=15)
    if result.returncode:
        raise AssertionError(result.stderr or result.stdout)
    return json.loads(result.stdout)


def cache(text, value, kind="ui"):
    return {"\x1e".join(["auto", "zh-CN", kind, text]): value}


class RpgMakerExtraDisplayTests(unittest.TestCase):
    def test_event_label_refresh_keeps_original_sprite_and_offsets(self):
        result = run([{"type": "label", "text": "Switch\u00a0Room"},
                      {"type": "cache", "entries": cache("Switch Room", "开关室")}])
        self.assertEqual("Switch\u00a0Room", result["states"][0]["first"])
        self.assertEqual("开关室", result["states"][-1]["first"])
        self.assertEqual(["开关室", 8, -60], result["states"][-1]["label"])

    def test_replaced_and_detached_labels_ignore_old_replies(self):
        entries = {**cache("Old Shop", "旧商店"), **cache("New Shop", "新商店")}
        result = run([{"type": "label", "text": "Old Shop"}, {"type": "label", "text": "New Shop"},
                      {"type": "cache", "entries": entries}, {"type": "label", "text": "Bank"},
                      {"type": "leave"}, {"type": "cache", "entries": cache("Bank", "银行")}])
        self.assertEqual("Old Shop", result["states"][2]["first"])
        self.assertEqual("新商店", result["states"][2]["label"][0])
        self.assertEqual("Bank", result["states"][-1]["label"][0])

    def test_map_whole_label_precedes_split_and_no_glyph_capture(self):
        result = run([{"type": "map"}, {"type": "map", "text": "West Bridge"}],
                     cache("Eastern Heights", "东部高地"))
        self.assertEqual(["东部高地", "West Bridge"], [item["map"] for item in result["states"]])
        captures = [m["text"] for m in result["messages"] if m["type"] == "capture"]
        self.assertIn("West Bridge", captures)
        self.assertFalse(any(len(text) == 1 for text in captures))

    def test_status_refresh_preserves_variables_and_measures_display_text(self):
        source = r"Rank: \V[1] (\V[2])"
        entries = {**cache(source, r"等级：\V[1]（\V[2]）"), **cache("Ready", "就绪", "menu")}
        result = run([{"type": "status"}, {"type": "cache", "entries": entries}, {"type": "status"}])
        self.assertFalse(result["states"][1]["status"][2])
        self.assertEqual(["等级：就绪（42）", 9, True], result["states"][-1]["status"])
        self.assertEqual([source, [0, "Ready", 42]], result["states"][-1]["source"])

    def test_status_rejects_dropped_placeholders_and_restores_methods_on_error(self):
        entries = cache(r"Rank: \V[1] (\V[2])", r"等级：\V[1]")
        result = run([{"type": "status", "fail": True}, {"type": "status"}], entries)
        self.assertEqual("Rank: Ready (42)", result["states"][-1]["status"][0])

    def test_status_rejects_incomplete_numeric_template(self):
        source = "Str: 80  Agi: 42  Def: 33"
        result = run([{"type": "status"}], cache(source, "力：80 敏：42 防："), subject=source)
        self.assertEqual([source, len(source), True], result["states"][-1]["status"])
