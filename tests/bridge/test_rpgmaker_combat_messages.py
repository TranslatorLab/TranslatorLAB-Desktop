"""Database-driven combat rendering against the unmodified production bridge."""
import json
import pathlib
import subprocess
import unittest

from test_rpgmaker_bridge import BRIDGE, NODE

SCRIPT = r"""
const fs = require('fs'), vm = require('vm'), path = require('path');
const req = JSON.parse(fs.readFileSync(0, 'utf8'));
const fixture = fs.readFileSync(req.fixture, 'utf8')
  .replace('revision,entries:entries', 'revision,qualities:request.qualities,entries:entries')
  .replace('context.Window_Base.prototype.drawText=function(text){return text;};',
    'Object.assign(context,request.data);var labels=[];context.Window_Base.prototype.drawText=function(text){labels.push(text);return text;};')
  .replace("return {states,texts:", "return {labels,states,texts:");
const mod={exports:{}};
vm.runInNewContext(fixture,{module:mod,require,Buffer,console,__dirname:path.dirname(req.fixture)});
process.stdout.write(JSON.stringify(mod.exports.runScreenProbe(req)));
"""


@unittest.skipUnless(NODE, 'Node.js required')
class ActionDisplayTests(unittest.TestCase):
    def render(self, battle=True, checked=False):
        ui = {'Wolf': '狼', 'is waiting.': '正在等待。', 'Frost': '冰霜',
              '%1 arrived!': '%1出现了！', 'Won %2 of %1!': '获得%1%2！', 'XP': '经验值'}
        entries = {'en\x1ezh-CN\x1eui\x1e' + k: v for k, v in ui.items()}
        key = 'en\x1ezh-CN\x1eui\x1erpgm:runtime:ui:WolfＡis waiting.\x1eWolfＡis waiting.'
        entries[key] = '已确认'
        args = dict(fixture=str(pathlib.Path(__file__).with_name('rpgmaker_screen_fixture.js')),
                    bridgePath=str(BRIDGE), entries=entries, qualities={key: 2 if checked else 0},
                    data={'$gameParty': {'_inBattle': battle}, '$dataEnemies': [{'name': 'Wolf'}],
                          '$dataSystem': {'terms': {'messages': {'emerge': '%1 arrived!', 'obtainExp': 'Won %2 of %1!'}}},
                          '$dataSkills': [{'name': 'Block', 'message1': 'is waiting.'},
                                          {'name': 'Frost', 'message1': r"'s %1! \I[9]"}]},
                    operations=[dict(type='ui', text=t) for t in
                                ['WolfＡis waiting.', r"WolfＢ's Frost! \I[9]", 'Unknownis waiting.', 'Wolf A']]
                    + [dict(type='add', text=t) for t in ['Wolf arrived!', r'\.Won XP of 480!']])
        raw = subprocess.run([NODE, '-e', SCRIPT], input=json.dumps(args), encoding='utf-8',
                             capture_output=True, timeout=10)
        self.assertEqual(raw.returncode, 0, raw.stderr)
        return json.loads(raw.stdout)

    def test_combat(self):
        result = self.render()
        self.assertEqual(result['labels'], ['狼Ａ正在等待。', r'狼Ｂ的冰霜！ \I[9]', 'Unknownis waiting.', '狼 A'])
        self.assertEqual(result['texts'], ['狼出现了！', r'\.获得480经验值！'])

    def test_manual(self):
        self.assertEqual(self.render(checked=True)['labels'][0], '已确认')

    def test_non_combat(self):
        result = self.render(False)
        self.assertEqual(result['labels'][1], r"WolfＢ's Frost! \I[9]")
        self.assertEqual(result['texts'][0], 'Wolf arrived!')
