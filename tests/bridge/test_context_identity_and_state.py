import json
import pathlib
import subprocess
import unittest
from test_bridge_static import cache_key, load_bridge_class
from test_multilingual_capture import make_renpy
from test_rpgmaker_bridge import NODE
from renpy_memory_probe import run_probe as renpy_probe

PROBE = pathlib.Path(__file__).with_name('rpgmaker_memory_probe.js')


def rpg_probe(**request):
    if NODE is None:
        raise unittest.SkipTest('Node.js unavailable')
    completed = subprocess.run([NODE, str(PROBE)], input=json.dumps(request), text=True,
                               encoding='utf-8', capture_output=True, timeout=15, check=False)
    if completed.returncode:
        raise AssertionError(completed.stderr or completed.stdout)
    return json.loads(completed.stdout)


class RenPyContextFallbackTests(unittest.TestCase):
    def bridge(self, entries):
        bridge = make_renpy('en', 'zh-CN')
        bridge.cache = entries
        bridge.cache_by_text = bridge._build_cache_by_text(entries)
        return bridge

    def test_conflicting_contexts_preserve_exact_hits_and_unknown_is_a_miss(self):
        bridge = self.bridge({cache_key('menu', 'Leave', 'shop'): '离开商店',
                              cache_key('menu', 'Leave', 'party'): '退出队伍'})
        self.assertEqual('离开商店', bridge._cached('menu', 'Leave', 'shop'))
        self.assertEqual('退出队伍', bridge._cached('menu', 'Leave', 'party'))
        self.assertIsNone(bridge._cached('menu', 'Leave', 'town'))
        bridge.directory_mode = False
        self.assertIsNotNone(bridge._request('menu', 'Leave', 'town'))
        self.assertEqual('town', bridge.outbound.get_nowait()['context'])

    def test_explicit_four_part_legacy_entry_stays_compatible(self):
        bridge = self.bridge({cache_key('menu', 'Leave'): '离开',
                              cache_key('menu', 'Leave', 'shop'): '离开商店',
                              cache_key('menu', 'Leave', 'party'): '退出队伍'})
        self.assertEqual('离开', bridge._cached('menu', 'Leave', 'town'))
        self.assertEqual('退出队伍', bridge._cached('menu', 'Leave', 'party'))
        self.assertIsNone(bridge._cached('dialogue', 'Leave', 'town'))

    def test_unanimous_contexts_remain_reusable(self):
        bridge = self.bridge({cache_key('menu', 'Leave', 'shop'): '离开',
                              cache_key('menu', 'Leave', 'party'): '离开'})
        self.assertEqual('离开', bridge._cached('menu', 'Leave', 'town'))

    def test_live_responses_remove_and_restore_only_unambiguous_fallbacks(self):
        bridge = self.bridge({})
        bridge._store_cached('menu', 'Leave', '离开商店', 'shop')
        bridge._store_cached('menu', 'Leave', '退出队伍', 'party')
        self.assertIsNone(bridge._cached('menu', 'Leave', 'town'))
        self.assertEqual('离开商店', bridge._cached('menu', 'Leave', 'shop'))
        bridge._store_cached('menu', 'Leave', '离开商店', 'party')
        self.assertEqual('离开商店', bridge._cached('menu', 'Leave', 'town'))

    def test_cross_kind_conflicts_cannot_supply_a_wildcard(self):
        bridge = self.bridge({cache_key('ui', 'Load', 'save'): '读取存档',
                              cache_key('dialogue', 'Load', 'cargo'): '装载货物'})
        self.assertIsNone(bridge._cached('menu', 'Load', 'unknown'))

    def test_conflicting_quoted_ui_and_numeric_templates_do_not_bypass_miss(self):
        bridge = self.bridge({cache_key('ui', '"Open"', 'door'): '"开门"',
                              cache_key('ui', '"Open"', 'file'): '"打开文件"',
                              cache_key('ui', 'HP: {0}', 'one'): '生命：{0}',
                              cache_key('ui', 'HP: {0}', 'two'): '耐久：{0}'})
        self.assertIsNone(bridge._cached_ui('Open'))
        self.assertIsNone(bridge._cached_ui_numeric('HP: 42'))


class RpgMakerStateAndFallbackTests(unittest.TestCase):
    def test_database_and_interpreter_parameters_remain_original(self):
        line_context = 'rpgm:Map001.json:event/1/page/0/list/1:dialogue'
        documents = {'Actors.json':[None,{'id':1,'name':'Anna','nickname':'Annie','profile':'A friend.'}],
                     'Map001.json':{'events':[None,{'id':1,'pages':[{'list':[
                         {'code':101,'indent':0,'parameters':[]},
                         {'code':401,'indent':0,'parameters':['Hello there.']},
                         {'code':111,'indent':0,'parameters':[4,1,1,'Anna']},
                     ]}]}]}}
        result = rpg_probe(documents=documents,
                           entries={cache_key('name','Anna'):'安娜',cache_key('dialogue','Hello there.',line_context):'你好。'},
                           operations=[{'type':'event','file':'Map001.json','eventId':1}],drawTexts=['Anna'])
        self.assertTrue(result['documentsUnchanged'])
        self.assertEqual(documents,result['documents'])
        self.assertEqual(['你好。'],result['texts'])
        self.assertEqual(['安娜'],result['drawn'])
        # Standard actor setup/name conditions and JSON save candidates retain English.
        actor_state={'_name':result['documents']['Actors.json'][1]['name']}
        self.assertTrue(actor_state['_name']=='Anna')
        self.assertEqual('Anna',json.loads(json.dumps(actor_state))['_name'])

    def test_identical_choices_keep_their_actual_event_context_and_action_indices(self):
        first='rpgm:Map001.json:event/1/page/0/list/0:choice/0'
        second='rpgm:Map001.json:event/2/page/0/list/0:choice/0'
        documents={'Map001.json':{'events':[None]+[{'id':index,'pages':[{'list':[
            {'code':102,'indent':0,'parameters':[['Leave'],0,-1,2,0]}
        ]}]} for index in (1,2)]}}
        result=rpg_probe(documents=documents,entries={cache_key('menu','Leave',first):'离开商店',cache_key('menu','Leave',second):'退出队伍'},
                         operations=[{'type':'event','file':'Map001.json','eventId':2}])
        self.assertEqual(['退出队伍'],result['choices'])
        self.assertEqual(0,result['defaultType'])
        self.assertEqual(-1,result['cancelType'])
        self.assertTrue(result['documentsUnchanged'])

    def test_conflicting_contexts_miss_and_report_binding_rejections(self):
        result=rpg_probe(entries={cache_key('menu','Leave','shop'):'离开商店',cache_key('menu','Leave','party'):'退出队伍'},
                         samples=[{'kind':'menu','text':'Leave','context':'town'}],operations=[{'type':'choices','choices':['Leave']}])
        trace=result['trace'][0]
        self.assertEqual('ambiguous_miss',trace['disposition'])
        self.assertIsNone(trace['translation'])
        self.assertEqual('Leave',trace['displayed'])
        self.assertEqual(['Leave'],result['choices'])
        self.assertTrue(trace['lateBindingRejected'])
        self.assertTrue(result['inactiveBindingRejected'])

    def test_four_part_legacy_and_unanimous_fallback_are_explicit(self):
        result=rpg_probe(entries={cache_key('menu','Leave'):'离开',cache_key('menu','Leave','shop'):'离开商店'},
                         samples=[{'kind':'menu','text':'Leave','context':'town'}])
        self.assertEqual('legacy_hit',result['trace'][0]['disposition'])
        self.assertEqual('离开',result['trace'][0]['displayed'])
        same=rpg_probe(entries={cache_key('menu','Leave','shop'):'离开',cache_key('menu','Leave','party'):'离开'},
                       samples=[{'kind':'menu','text':'Leave','context':'town'}])
        self.assertEqual('unanimous_fallback',same['trace'][0]['disposition'])

    def test_late_cache_fill_updates_only_message_presentation(self):
        documents={'Actors.json':[None,{'id':1,'name':'Anna'}]}
        result=rpg_probe(documents=documents,operations=[{'type':'message','text':'Late line'}],
                         nextEntries={cache_key('name','Anna'):'安娜',cache_key('dialogue','Late line'):'迟到对白'})
        self.assertTrue(result['documentsUnchanged'])
        self.assertEqual('Anna',result['documents']['Actors.json'][1]['name'])
        self.assertEqual(['迟到对白'],result['texts'])

    def test_ordered_system_font_families_lead_and_original_icons_remain_available(self):
        result=rpg_probe(fontFamilies=['Microsoft YaHei','Yu Gothic','Microsoft YaHei','Segoe UI'],originalFont='GameIconFont')
        expected='"Microsoft YaHei", "Yu Gothic", "Segoe UI", GameIconFont'
        self.assertEqual(expected,result['fontFace'])
        self.assertEqual(expected,result['mzFontFace'])


class ReusableMemoryProbeTests(unittest.TestCase):
    def test_renpy_probe_uses_real_guarded_setter_and_preserves_parameters(self):
        result=renpy_probe({'entries':{cache_key('ui','{b}Hello{/b}'):'{b}你好{/b}'},
                            'samples':[{'kind':'ui','text':'{b}Hello{/b}','context':'screen'}]})
        trace=result['trace'][0]
        self.assertEqual('legacy_hit',trace['disposition'])
        self.assertTrue(trace['applied'])
        self.assertEqual('{b}你好{/b}',trace['displayed'])
        self.assertEqual(trace['displayed'],trace['rendered'])
        self.assertTrue(trace['originalParameterPreserved'])
        self.assertTrue(trace['lateBindingRejected'])

    def test_both_probes_process_more_than_six_hundred_explicit_cache_hits(self):
        samples=[{'kind':'ui','text':'Sample '+str(index),'context':'screen'} for index in range(601)]
        entries={cache_key('ui',sample['text']):'样本 '+str(index) for index,sample in enumerate(samples)}
        renpy=renpy_probe({'entries':entries,'samples':samples})
        rpg=rpg_probe(entries=entries,samples=samples)
        for result in (renpy,rpg):
            self.assertEqual(601,len(result['trace']))
            self.assertTrue(all(trace['displayed']=='样本 '+str(index) for index,trace in enumerate(result['trace'])))
            self.assertTrue(all(trace['lateBindingRejected'] for trace in result['trace']))
            self.assertFalse(result['modelInvoked'])


if __name__=='__main__':unittest.main()
