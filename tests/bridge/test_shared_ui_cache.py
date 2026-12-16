import json
import os
import pathlib
import shutil
import subprocess
import tempfile
import unittest
from unittest import mock

from test_bridge_static import cache_key, force_cache_poll, load_bridge_class
from test_multilingual_capture import make_renpy, rpg_scenario
from test_rpgmaker_bridge import BRIDGE as RPG_BRIDGE, NODE


ROOT = pathlib.Path(__file__).resolve().parents[2]
UNITY = ROOT / "src/EnCn.LiveTranslator.UnityPlugin/UnityLiveTranslatorPlugin.cs"
HOOKS = ROOT / "src/EnCn.LiveTranslator.UnityPlugin/DirectoryTranslationHooks.cs"
BASELINE = ROOT.parent / "baseline-v1.2.44"


def shared(text, source="en", target="zh-CN"):
    return "\x1e".join((source, target, "shared_ui", text.lower().strip()))


def write_ui_cache(path, values, revision=1):
    ordinary = {key: value for key, value in values.items() if key.split("\x1e")[2] != "shared_ui"}
    shared_ui = {key: value for key, value in values.items() if key.split("\x1e")[2] == "shared_ui"}
    document = {"version": 5, "revision": revision, "entries": ordinary,
                "qualities": {}, "sharedUi": shared_ui}
    temporary = path.with_name(path.name + ".tmp")
    temporary.write_text(json.dumps(document, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    os.replace(str(temporary), str(path))


class SharedUiRenPyTests(unittest.TestCase):
    def test_legacy_renpy_cannot_see_v5_shared_words_through_any_kind(self):
        baseline_bridge = BASELINE / "bridge/renpy8/bridge.rpy"
        if not baseline_bridge.is_file():
            self.skipTest("Optional v1.2.44 audit baseline unavailable")
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_ui_cache(path, {shared("load"): "读取", cache_key("dialogue", "Separate"): "普通缓存"})
            unused_namespace, bridge_type = load_bridge_class(baseline_bridge)
            with mock.patch.dict(os.environ, {"EN_CN_LT_CACHE_PATH": str(path),
                                             "EN_CN_LT_SOURCE_LANGUAGE": "en", "EN_CN_LT_TARGET_LANGUAGE": "zh-CN",
                                             "EN_CN_LT_DISCOVERY_MODE": "directory", "EN_CN_LT_PORT": "38123"}, clear=True):
                bridge = bridge_type()
                bridge.enabled = True
            for kind in ("ui", "dialogue", "menu", "name", "script"):
                self.assertIsNone(bridge._cached(kind, "load"))
            self.assertEqual("普通缓存", bridge._cached("dialogue", "Separate"))

    def test_fixed_ui_wins_over_contextual_cache_and_never_crosses_kinds(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_ui_cache(path, {shared("load"): "读取", cache_key("ui", "Load", "screen"): "旧翻译"}, 1)
            bridge = make_renpy("en", "zh-CN", path)
            self.assertIsNone(bridge._cached("ui", "  LoAd\r\n", "screen"))
            self.assertEqual("读取", bridge._cached_ui("LOAD", True))
            # The shared source spelling is lower-case; no wildcard may expose it.
            for kind in ("dialogue", "menu", "name", "script"):
                self.assertIsNone(bridge._cached(kind, "load", "scene"))
            self.assertNotIn("*\x1fload", bridge.cache_by_text)
            self.assertNotIn("shared_ui\x1fload", bridge.cache_by_text)

    def test_ui_wrappers_work_without_sharing_story_templates_or_outputs(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_ui_cache(path, {shared("load"): "读取", shared("slot {0}"): "栏位 {0}"}, 1)
            bridge = make_renpy("en", "zh-CN", path)
            self.assertEqual("{b}{color=#fff}读取{/color}{/b}",
                             bridge._cached_ui("{b}{color=#fff}LOAD{/color}{/b}", True))
            self.assertIsNone(bridge._cached("dialogue", "{b}LOAD{/b}"))
            self.assertIsNone(bridge._cached_ui("slot 2"))
            self.assertFalse(bridge._eligible_ui_text("读取"))
            with mock.patch.object(bridge.outbound, "put") as send, \
                    mock.patch.object(bridge, "_record_runtime_miss") as miss:
                self.assertIsNone(bridge._cached_ui("LoAd", False))
                send.assert_not_called()
                miss.assert_not_called()

    def test_snapshot_reload_and_language_pair_are_isolated(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_ui_cache(path, {shared("load"): "读取"}, 1)
            bridge = make_renpy("en", "zh-CN", path)
            self.assertIsNone(make_renpy("ja", "zh-CN", path)._cached_ui("load"))
            write_ui_cache(path, {shared("load"): "读取存档", cache_key("shared_ui", "save", "bad"): "不该出现"}, 2)
            self.assertTrue(force_cache_poll(bridge))
            self.assertEqual("读取存档", bridge._cached_ui("Load", True))
            self.assertIsNone(bridge._cached("dialogue", "load"))
            self.assertIsNone(bridge._cached_ui("save"))
            bridge._store_cached("shared_ui", "load", "错误覆盖")
            self.assertEqual("读取存档", bridge._cached_ui("load", True))


class SharedUiRpgTests(unittest.TestCase):
    def test_legacy_rpg_cannot_see_v5_shared_words_through_any_kind(self):
        baseline_bridge = BASELINE / "bridge/rpgmaker/EN_CN_LiveTranslator_RPGMaker.js"
        if not baseline_bridge.is_file():
            self.skipTest("Optional v1.2.44 audit baseline unavailable")
        with mock.patch("test_multilingual_capture.write_cache", side_effect=write_ui_cache), \
                mock.patch("test_multilingual_capture.RPG_BRIDGE", baseline_bridge):
            result = rpg_scenario("en", "zh-CN", ["Load", "load"], {shared("load"): "读取"})
        self.assertEqual(["Load", "load"], result["drawn"])
        self.assertEqual(["Load", "load"], result["texts"])

    def test_generic_drawing_story_and_choices_all_miss(self):
        with mock.patch("test_multilingual_capture.write_cache", side_effect=write_ui_cache):
            result = rpg_scenario("en", "zh-CN", ["Load", "LOAD", "load"], {shared("load"): "读取"})
        self.assertEqual(["Load", "LOAD", "load"], result["drawn"])
        self.assertEqual(["Load", "LOAD", "load"], result["texts"])
        requests = [item for item in result["messages"] if item.get("type") == "lookup"]
        self.assertFalse(any(item.get("kind") == "ui" for item in requests))

    def test_snapshot_maps_exclude_shared_and_reload_uses_new_ui_map(self):
        if NODE is None:
            self.skipTest("Node.js unavailable")
        # Test-only access to the production closure; no real socket or game.
        script = r'''
const fs = require("fs"), vm = require("vm"), path = require("path"), EventEmitter = require("events");
const request = JSON.parse(fs.readFileSync(0, "utf8"));
class Socket extends EventEmitter { setEncoding(){} write(){} }
const context = {Buffer, console, __dirname: request.root,
  process:{pid:1, env:{EN_CN_LT_PORT:"38123", EN_CN_LT_SOURCE_LANGUAGE:"en", EN_CN_LT_TARGET_LANGUAGE:"zh-CN",
    EN_CN_LT_RPGM_WEB_ROOT:request.root,
    EN_CN_LT_DISCOVERY_MODE:"directory", EN_CN_LT_CACHE_PATH:request.cache}},
  require:name=>name==="net"?{createConnection:()=>new Socket()}:require(name),
  setInterval:()=>({unref(){}}), setTimeout:()=>({unref(){}}), clearTimeout(){}};
class Window_Command {addCommand(name){return name;}}
class Window_TitleCommand extends Window_Command {}
class Window_ChoiceList extends Window_Command {}
Object.assign(context,{Window_Base:class Window_Base {},Window_Command,Window_TitleCommand,Window_ChoiceList});
let source = fs.readFileSync(request.bridge,"utf8");
source = source.replace("    loadCache();", "    root.testApi={buildCacheMaps,translatedFrom,translated,reloadCacheIfChanged};\n    loadCache();");
vm.runInNewContext(source, context);
const api=context.testApi, ui={kind:"ui",text:"LoAd",context:"different-menu"};
const before=api.translated(ui);
if(new Window_TitleCommand().addCommand("Load")!=="读取" ||
   new Window_ChoiceList().addCommand("Load")!=="Load") throw Error("command scope");
const maps=api.buildCacheMaps({}, request.next);
const preview=api.translatedFrom(ui,maps.translations,maps.byText,maps.anyKind,maps.sharedUi,maps.uiTemplates);
fs.writeFileSync(request.cache,JSON.stringify({version:5,revision:2,entries:{},qualities:{},sharedUi:request.next}));
const reloaded=api.reloadCacheIfChanged();
const after=api.translated(ui);
if(new Window_TitleCommand().addCommand("Load")!=="读取存档") throw Error("menu reload");
const isolated=["dialogue","menu","name","script"].map(kind=>api.translated({kind,text:"load",context:"scene"}));
process.stdout.write(JSON.stringify({before,preview,reloaded,after,isolated,any:maps.anyKind,byText:maps.byText,outputs:maps.outputs}));
'''
        with tempfile.TemporaryDirectory() as temporary:
            root = pathlib.Path(temporary)
            (root / "data").mkdir()
            (root / "js").mkdir()
            cache = root / "translations.json"
            write_ui_cache(cache, {shared("load"): "读取"}, 1)
            payload = dict(root=str(root), cache=str(cache), bridge=str(RPG_BRIDGE),
                           next={shared("load"): "读取存档", shared("load", "ja"): "错误语言对",
                                 cache_key("shared_ui", "load", "bad"): "错误上下文"})
            process = subprocess.run([NODE, "-e", script], input=json.dumps(payload),
                                     text=True, encoding="utf-8", capture_output=True, timeout=15)
        self.assertEqual(0, process.returncode, process.stderr)
        result = json.loads(process.stdout)
        self.assertIsNone(result["before"])
        self.assertIsNone(result["preview"])
        self.assertTrue(result["reloaded"])
        self.assertIsNone(result["after"])
        self.assertEqual([None] * 4, result["isolated"])
        self.assertEqual({}, result["any"])
        self.assertEqual({}, result["byText"])
        self.assertEqual({}, result["outputs"])


class SharedUiUnityTests(unittest.TestCase):
    def test_actual_cache_class_and_menu_role_in_offline_harness(self):
        dotnet = shutil.which("dotnet")
        if not dotnet:
            self.skipTest(".NET SDK unavailable")
        if pathlib.Path(dotnet).suffix.lower() == ".cmd":
            candidate = pathlib.Path(dotnet).parent.parent / "tools/dotnet/dotnet.exe"
            if candidate.is_file():
                dotnet = str(candidate)
        source = UNITY.read_text(encoding="utf-8")
        hooks = HOOKS.read_text(encoding="utf-8")
        identity = source[source.index("    internal static class TextIdentity"):source.index("    [BepInPlugin")]
        # NetworkBridge is now a separate source file; the cache remains before
        # its serialization document in the main plugin source.
        cache = source[source.index("    internal sealed class CacheStore"):source.index("    [DataContract]\n    internal sealed class CacheDocument")]
        protocol = UNITY.with_name("UnityWireProtocol.cs").read_text(encoding="utf-8")
        codec = (protocol[protocol.index("    internal static class JsonCodec"):protocol.rfind("\n}")]
                 + source[source.index("    [DataContract]\n    internal sealed class CacheDocument"):source.rfind("\n}")])
        role = hooks[hooks.index("        private static bool IsTrustedStandardMenu"):hooks.index("        private void MarkGenericProgressDisplay")]
        production = ("using System; using System.Collections.Generic; using System.IO; using System.Text; "
                      "using System.Runtime.Serialization; using System.Runtime.Serialization.Json; "
                      "using EnCn.LiveTranslator.Shared; using UnityEngine;\n"
                      "namespace EnCn.LiveTranslator.UnityPlugin {\n" + identity + cache + codec +
                      "internal static class MenuRole { public static bool Test(object target) => IsTrustedStandardMenu(target);\n" + role + "}\n}\n"
                      "namespace UnityEngine { public class Component { public Transform transform; } "
                      "public class Transform { public string name; public Transform parent; } }\n")
        program = r'''
using System; using System.Collections.Generic; using System.IO; using System.Text.Json;
using EnCn.LiveTranslator.UnityPlugin; using UnityEngine;
internal static class Program {
 static int checks;
 static void Check(bool value,string message){ if(!value) throw new Exception(message); checks++; }
 static string Key(string kind,string text)=>"en\u001ezh-CN\u001e"+kind+"\u001e"+text;
 static Component Tree(params string[] names){Transform root=null;for(int i=names.Length-1;i>=0;i--)root=new Transform{name=names[i],parent=root};return new Component{transform=root};}
 public static void Main(string[] args){
  var path=args[0]; var sharedUi=new Dictionary<string,string>{{Key("shared_ui","load"),"读取"},{Key("shared_ui","slot {0}"),"栏位 {0}"},
   {"en\u001ezh-CN\u001eshared_ui\u001ebad-context\u001esave","错误"},{"ja\u001ezh-CN\u001eshared_ui\u001esave","错误"}};
  var entries=new Dictionary<string,string>{{Key("dialogue","Separate"),"普通缓存"}};
  File.WriteAllText(path,JsonSerializer.Serialize(new{version=5,revision=1,entries,sharedUi}));
  var cache=new CacheStore(path,"en","zh-CN"); string value;
  Check(!cache.TryGet("ui","unknown","load",out value),"generic UI leaked");
  Check(cache.TryGet("ui","menu:main"," LoAd\r\n",out value)&&value=="读取","fixed UI case/context");
  foreach(var kind in new[]{"dialogue","menu","name","script","unknown"}) Check(!cache.TryGet(kind,"load",out value),"shared leaked into "+kind);
  Check(!cache.TryGetAny("load",out value),"shared leaked into generic lookup");
  Check(!cache.TryGet("ui","save",out value),"malformed context/pair accepted");
  Check(!cache.TryGet("ui","slot 2",out value),"shared leaked into numeric template");
  Check(cache.TryGet("ui","menu:main","<b><color=#fff>LOAD</color></b>",out value)&&value=="<b><color=#fff>读取</color></b>","UI outer style tags");
  Check(!cache.TryGet("dialogue","<b>LOAD</b>",out value),"shared style leaked to dialogue");
  Check(!cache.TryGet("ui","<link=x>LOAD</link>",out value),"semantic wrapper accepted");
  cache.Set("shared_ui","load","错误覆盖");
  Check(cache.TryGet("ui","menu:main","load",out value)&&value=="读取","provider replaced shared entry");
  cache.Set("ui","Load","旧 UI"); cache.Set("script","Story text","剧情缓存");
  Check(cache.TryGet("ui","menu:main","Load",out value)&&value=="读取","curated UI must win");
  Check(cache.TryGet("script","Story text",out value)&&value=="剧情缓存","ordinary script cache broken");
  sharedUi[Key("shared_ui","load")]="读取存档";
  File.WriteAllText(path,JsonSerializer.Serialize(new{version=5,revision=2,entries,sharedUi}));
  Check(cache.ReloadIfChanged(),"reload missed snapshot");
  Check(cache.TryGet("ui","menu:main","Load",out value)&&value=="读取存档","reloaded UI missing");
  Check(!cache.TryGetAny("load",out value),"reload leaked into generic lookup");
  Check(MenuRole.Test(Tree("Label","LoadButton","MainMenu","Canvas")),"main-menu ancestor not accepted");
  Check(MenuRole.Test(Tree("Label","Settings_Menu(Clone)","Canvas")),"normalized explicit menu ancestor");
  Check(!MenuRole.Test(Tree("Load","Button","Canvas")),"Button/word alone trusted");
  Check(!MenuRole.Test(Tree("Label","ChoicePanel","MainMenu","Canvas")),"story choice under menu trusted");
  Check(!MenuRole.Test(Tree("Label","MainMenu","DialoguePanel","Canvas")),"higher dialogue parent ignored");
  Check(!MenuRole.Test(Tree("Label","MainMenuButton","Canvas")),"substring menu accepted");
  Check(!MenuRole.Test(new object()),"non-Unity object trusted");
  var longTree=new string[13];Array.Fill(longTree,"Panel");longTree[12]="MainMenu";
  Check(!MenuRole.Test(Tree(longTree)),"ancestor bound exceeded");
  Console.WriteLine("shared-ui checks="+checks);
 }
}
'''
        expected_checks = 27
        baseline_unity = BASELINE / "src/EnCn.LiveTranslator.UnityPlugin/UnityLiveTranslatorPlugin.cs"
        if baseline_unity.is_file():
            # Compile the exact older reader against the new document too:
            # its unknown-kind fallback cannot see a separate JSON field.
            old = baseline_unity.read_text(encoding="utf-8")
            production += ("namespace LegacyUnity {\n" +
                           old[old.index("    internal static class TextIdentity"):old.index("    [BepInPlugin")] +
                           old[old.index("    internal sealed class CacheStore"):old.index("    internal sealed class NetworkBridge")] +
                           old[old.index("    internal static class JsonCodec"):old.rfind("\n}")] + "}\n")
            legacy_checks = '''
  var legacy=new LegacyUnity.CacheStore(path,"en","zh-CN");
  foreach(var kind in new[]{"ui","dialogue","menu","name","script","unknown"}) Check(!legacy.TryGet(kind,"load",out value),"v44 shared leaked into "+kind);
  Check(!legacy.TryGetAny("load",out value),"v44 shared leaked into generic lookup");
  Check(legacy.TryGet("dialogue","Separate",out value)&&value=="普通缓存","v44 ordinary cache compatibility");
'''
            program = program.replace('  Console.WriteLine("shared-ui checks="+checks);', legacy_checks + '  Console.WriteLine("shared-ui checks="+checks);')
            expected_checks += 8
        with tempfile.TemporaryDirectory(prefix="shared-ui-unity-") as temporary:
            root = pathlib.Path(temporary)
            (root / "NuGet.Config").write_text("<configuration><packageSources><clear /></packageSources></configuration>", encoding="utf-8")
            (root / "Harness.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><Nullable>disable</Nullable></PropertyGroup></Project>', encoding="utf-8")
            (root / "Production.cs").write_text(production, encoding="utf-8")
            (root / "Program.cs").write_text(program, encoding="utf-8")
            shutil.copyfile(ROOT / "src/EnCn.LiveTranslator.Shared/RuntimeTextTemplate.cs", root / "RuntimeTextTemplate.cs")
            process = subprocess.run([dotnet, "run", "--project", str(root / "Harness.csproj"), "--", str(root / "translations.json")],
                                     text=True, encoding="utf-8", capture_output=True, timeout=90,
                                     env=dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1"))
        self.assertEqual(0, process.returncode, process.stdout + process.stderr)
        self.assertIn("shared-ui checks=" + str(expected_checks), process.stdout)

    def test_generic_lookup_and_capture_use_same_trusted_role(self):
        source = HOOKS.read_text(encoding="utf-8")
        self.assertEqual(4, source.count('? _cache.TryGet("ui",'))
        self.assertIn('IsTrustedStandardMenu(pending.Target) ? "ui" : "script"', source)
        self.assertIn('kind != "ui" && kind != "script"', source)
        # All existing ordinary-cache paths remain available for unknown text.
        self.assertIn('_cache.TryGetAny(pending.Source, out translation)', source)
        self.assertIn('_cache.TryGetAny(binding.Source, out translation)', source)


if __name__ == "__main__":
    unittest.main()
