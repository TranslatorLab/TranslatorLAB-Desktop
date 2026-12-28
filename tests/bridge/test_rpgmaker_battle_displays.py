"""Exercise RPG Maker's split popup and skill draws in the isolated bridge VM."""
import json
import pathlib
import subprocess
import unittest

from test_rpgmaker_bridge import BRIDGE, NODE


FIXTURE = pathlib.Path(__file__).with_name("rpgmaker_screen_fixture.js")
TEMPLATE = r'Found \C[2]\I[_icon]_name!\n\C[3]_desc1'
LOCALIZED = r'获得 \C[2]\I[_icon]_name!\n\C[3]_desc1'
SKILL = "Burn [Cost 5]\nPower: a.mat * 4 - b.def * 2"
TITLE = r"Skill \c[7][%2]"
GOLD = r"Lost \I[_icon]_num\G"
ITEM = {"name": "Blue Root", "description": "Restores energy.", "iconIndex": 33}

# Keep the native-like methods inside the existing fake filesystem, socket and
# timer environment. Never load plugins or data from an installed game.
SCRIPT = r"""
const fs = require('fs'), path = require('path');
const request = JSON.parse(fs.readFileSync(0, 'utf8'));
let fixture = fs.readFileSync(request.fixture, 'utf8');
function setup() {
    const base = context.Window_Base.prototype;
    context.Bitmap = function(w, h) {
        this.width = w; this.height = h; this.draws = [];
    };
    context.Bitmap.prototype.clear = function() { this.draws = []; };
    context.Bitmap.prototype.blt = function(src) { this.draws = src.draws.slice(); };
    context.Bitmap.prototype.measureTextWidth = text => text === '0' ? 10 : 20;
    base.drawTextEx = function(text) { this.contents.draws.push(text); };
    base.drawFormatTextEx = function(source, x, y, params) {
        return this.drawTextEx(source.replace(/%([12])/g, (_, n) => params[n - 1]), x, y);
    };
    base.drawStsDescTitle = function(format, x, y, width, skill) {
        this.drawFormatTextEx(format, x, y, ["Hero", skill.name], width);
    };
    base.getStsDesc = function(skill) { return skill.description; };
    base.drawStsDescription = function(x, y, w, skill) {
        this.getStsDesc(skill).split('\n').forEach((line, i) => this.drawTextEx(line, x, y + i * 32));
    };
    context.PluginManager = {parameters(){ return {'Get Item Text':request.template, 'Lost Gold Text':request.gold}; }};
    const popupWindow = new context.Window_Base(), popups = [], snapshots = [];
    const manager = context.CommonPopupManager = {
        _tempCommonSprites:[], window(){ return popupWindow; },
        showInfo(item, amount, type) {
            const bitmap = popupWindow.contents = new context.Bitmap(320, 56);
            bitmap.draws.push('gradient');
            popupWindow.drawTextEx('\\FS[20]', 0, 0);
            const format = type === 'gold' ? request.gold : request.template;
            format.replace('_icon', item.iconIndex).replace('_name', item.name).replace('_num', Math.abs(amount))
                .replace('_desc1', item.description).split('\\n')
                .forEach((row, i) => popupWindow.drawTextEx('\\FS[20]' + row, 8, i * 28));
            this._lastIndex = this._tempCommonSprites.push({bitmap}) - 1;
            popups.push(bitmap);
        }
    };
    const config = {popups:[{text:'-%1 TP'}, {text:'Critical'}], customPops:[{text:'Barrier'}]};
    const before = JSON.stringify([config,request.item]);
    context.SRD = {BattlePopupCustomizer:config};
    context.Sprite_Damage = function(){};
    const damage = context.Sprite_Damage.prototype;
    damage.digitWidthFromBitmap = bitmap => bitmap.measureTextWidth('0');
    damage.createDigits = function(i, n){ return config.popups[i].text.replace('%1', Math.abs(n)); };
    damage.createSpecial = function(i){
        return [config.popups[i].text, this.digitWidthFromBitmap(new context.Bitmap())];
    };
    damage.createSpecialCustom = function(i){
        if (this.failing) throw new Error('native failure');
        return config.customPops[i].text;
    };
    const sprite = new context.Sprite_Damage();
}
function step() {
    if (operation.type === 'pickup') manager.showInfo(request.item, 1, 'item');
    if (operation.type === 'gold') manager.showInfo({iconIndex:9}, -12, 'gold');
    if (operation.type === 'expire') manager._tempCommonSprites[operation.index].terminate = true;
    if (operation.type === 'leave') context.SceneManager._scene = {};
    const win = new context.Window_Base(), skill = {name:"Arc Spray", description:request.skill};
    win.contents = new context.Bitmap(640, 256);
    win.drawStsDescTitle(request.title, 0, 0, 640, skill);
    const title = win.contents.draws.pop();
    win.drawStsDescription(0, 0, 640, skill);
    sprite.failing = true;
    try { sprite.createSpecialCustom(0); }
    catch (error) { if (error.message !== 'native failure') throw error; }
    finally { sprite.failing = false; }
    snapshots.push({
        popups:popups.map(b => b.draws.slice()), latest:popups.indexOf(popupWindow.contents),
        title, name:skill.name, skill:win.contents.draws.slice(), getter:win.getStsDesc(skill),
        digits:sprite.createDigits(0, -234), special:sprite.createSpecial(1),
        custom:sprite.createSpecialCustom(0), width:sprite.digitWidthFromBitmap(new context.Bitmap()),
        original:JSON.stringify([config,request.item]) === before,
        drawRestored:!Object.prototype.hasOwnProperty.call(popupWindow,'drawTextEx')
    });
}
function body(fn) { const s = fn.toString(); return s.slice(s.indexOf('{') + 1, -1); }
fixture = fixture.replace('    const messageWindow = new context.Window_Message();',
    body(setup) + '\n    const messageWindow = new context.Window_Message();')
    .replace('        state(operation.label||operation.type);', body(step))
    .replace('sharedUi:{}', 'sharedUi:{},qualities:request.qualities')
    .replace('    return {states,texts:', '    return {snapshotsOnly:snapshots,states,texts:');
const mod = {exports:{}};
new Function('require', 'module', '__dirname', fixture)(require, mod, path.dirname(request.fixture));
process.stdout.write(JSON.stringify(mod.exports.runScreenProbe(request).snapshotsOnly));
"""


def cache(text, value, kind="ui"):
    return {"\x1e".join(("en", "zh-CN", kind, text)): value}


def entries():
    return {
        **cache(TEMPLATE, LOCALIZED),
        **cache("Blue Root", "蓝根"),
        **cache("Restores energy.", "恢复能量。", "description"),
        **cache(SKILL, "燃烧 [消耗 5]\n威力：a.攻击 * 9 - b.def * 2", "description"),
        **cache("Barrier", "屏障"),
        **cache("Critical", "关键"),
        **cache("-%1 TP", "-%1 传送力"),
    }


def run(actions, initial=None, skill=SKILL, reviewed=None):
    if not NODE:
        raise unittest.SkipTest("Node.js unavailable")
    payload = {"fixture": str(FIXTURE), "bridgePath": str(BRIDGE), "entries": initial or {},
               "qualities": reviewed or {}, "gold": GOLD, "title": TITLE,
               "operations": actions, "template": TEMPLATE, "item": ITEM, "skill": skill}
    proc = subprocess.run([NODE, "-e", SCRIPT], input=json.dumps(payload), encoding="utf-8",
                          capture_output=True, timeout=15, check=False)
    if proc.returncode:
        raise AssertionError(proc.stderr or proc.stdout)
    return json.loads(proc.stdout)


class RpgMakerBattleDisplayTests(unittest.TestCase):
    expected = ["gradient", r"\FS[20]", r"\FS[20]获得 \C[2]\I[33]蓝根!", r"\FS[20]\C[3]恢复能量。"]

    def test_popup_uses_cached_template_and_components_on_first_frame(self):
        state = run([{"type": "pickup"}], entries())[0]
        self.assertEqual([self.expected], state["popups"])
        self.assertTrue(state["original"] and state["drawRestored"])

    def test_late_popup_paint_preserves_other_notices_and_reused_window(self):
        states = run([{"type": "pickup"}, {"type": "pickup"}, {"type": "pickup"},
                      {"type": "expire", "index": 1}, {"type": "cache", "entries": entries()}])
        self.assertIn("Blue Root", states[0]["popups"][0][2])
        self.assertEqual([self.expected, states[1]["popups"][1], self.expected], states[-1]["popups"])
        self.assertEqual(2, states[-1]["latest"])
        self.assertTrue(states[-1]["drawRestored"])

    def test_changed_scene_and_unsafe_replacements_do_not_replay(self):
        states = run([{"type": "pickup"}, {"type": "leave"}, {"type": "cache", "entries": entries()}])
        self.assertEqual(states[0]["popups"], states[-1]["popups"])
        unsafe = {**entries(), **cache(TEMPLATE, LOCALIZED.replace("_icon", "444")),
                  **cache("Blue Root", r"\CE[12]蓝根")}
        row = run([{"type": "pickup"}], unsafe)[0]["popups"][0][2]
        self.assertIn(r"\I[33]", row)
        self.assertNotIn(r"\CE", row)

    def test_inventory_currency_escape_and_explicit_reviews_have_priority(self):
        data = {**entries(), **cache(GOLD, r"失落 \I[_icon]_num\G")}
        state = run([{"type": "gold"}], data)[0]
        self.assertEqual(r"\FS[20]失去 \I[9]12\G", state["popups"][0][2])
        reviewed = {**cache(GOLD, 1), **cache("Critical", 1)}
        state = run([{"type": "gold"}], data, reviewed=reviewed)[0]
        self.assertEqual(r"\FS[20]失落 \I[9]12\G", state["popups"][0][2])
        self.assertEqual(["关键", 20], state["special"])

    def test_skill_preserves_native_formula_line_breaks_and_data_access(self):
        state = run([{"type": "pickup"}], entries(), SKILL + "\n")[0]
        self.assertEqual(["燃烧 [消耗 5]", "威力： a.mat * 4 - b.def * 2", ""], state["skill"])
        self.assertEqual(SKILL + "\n", state["getter"])

    def test_skill_title_uses_template_and_name_without_prior_runtime_entry(self):
        data = {**entries(), **cache(TITLE, r"技能 \c[7][%2]"), **cache("Arc Spray", "弧光")}
        state = run([{"type": "pickup"}], data)[0]
        self.assertEqual(r"技能 \c[7][弧光]", state["title"])
        self.assertEqual("Arc Spray", state["name"])
        exact = TITLE.replace("%2", "Arc Spray")
        data.update(cache(exact, r"专用标题 \c[7][弧光]"))
        state = run([{"type": "pickup"}], data, reviewed=cache(exact, 1))[0]
        self.assertEqual(r"专用标题 \c[7][弧光]", state["title"])

    def test_damage_slots_restore_after_error_and_keep_signed_number(self):
        state = run([{"type": "pickup"}], entries())[0]
        self.assertEqual("-234 TP", state["digits"])
        self.assertEqual(["暴击", 20], state["special"])
        self.assertEqual("屏障", state["custom"])
        self.assertEqual(10, state["width"])
        self.assertTrue(state["original"])
