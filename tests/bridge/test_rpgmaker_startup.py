"""Browser-context startup contracts; no game, network, or provider is used."""
import json
import pathlib
import subprocess
import tempfile
import unittest
from test_rpgmaker_bridge import BRIDGE, NODE


class RpgMakerBrowserStartupTests(unittest.TestCase):
    def check_startup(self, mode):
        if NODE is None:
            self.skipTest('Node.js is unavailable')
        with tempfile.TemporaryDirectory(prefix='rpgm-browser-startup-') as folder:
            root = pathlib.Path(folder)
            (root/'www/data').mkdir(parents=True)
            (root/'www/js').mkdir()
            script = r'''
const fs=require('fs'),path=require('path'),vm=require('vm');
const root=process.argv[1],mode=process.argv[2],bridge=process.argv[3];
const webRoot=path.join(root,'www'),diagnosticPath=path.join(root,'rpgmaker-bridge-startup-error.log');
let connects=0,errors=[];
let env={EN_CN_LT_PORT:'12345',EN_CN_LT_DISCOVERY_MODE:'directory',EN_CN_LT_RPGM_DIAGNOSTIC_PATH:diagnosticPath};
if(mode==='explicit')env.EN_CN_LT_RPGM_WEB_ROOT=webRoot;
if(mode==='invalid-explicit')env.EN_CN_LT_RPGM_WEB_ROOT=path.join(root,'missing');
if(mode==='relative-explicit')env.EN_CN_LT_RPGM_WEB_ROOT='www';
const fakeNet={createConnection:()=>{connects++;return{destroyed:false,setEncoding(){},on(){return this;}}}};
const sandbox={process:{env,pid:123,mainModule:{filename:path.join(webRoot,'index.html')}},
 require:function(name){if(name==='net'){if(mode==='node-unavailable')throw new Error('private secret must not be logged');return fakeNet;}return require(name);},
 console:{error:function(message){errors.push(message);}},setInterval:()=>({unref(){}}),clearInterval(){},setTimeout,clearTimeout,Buffer};
if(mode==='nw-main'){
 sandbox.nw={App:{startPath:root,manifest:{main:'www/index.html'}}};
 sandbox.process.mainModule={filename:path.join(root,'irrelevant-node-main.js')};
}
if(mode==='no-root')sandbox.process.mainModule={filename:path.join(root,'outside','index.html')};
if(mode==='commonjs') { sandbox.__dirname=path.join(webRoot,'js/plugins');sandbox.process.mainModule=null; }
if(mode==='init-failure') {
 sandbox.DataManager={onLoad(){}};
 Object.defineProperty(sandbox.DataManager,'_enCnLiveTranslatorWrapped',{set(){throw new TypeError('private secret must not be logged');}});
}
sandbox.window=sandbox;
vm.runInNewContext(fs.readFileSync(bridge,'utf8'),sandbox,{filename:'bridge.js'});
const diagnostic=fs.existsSync(diagnosticPath)?JSON.parse(fs.readFileSync(diagnosticPath,'utf8')):null;
process.stdout.write(JSON.stringify({connects,diagnostic,errors,dirnamePresent:'__dirname' in sandbox}));
'''
            result = subprocess.run([NODE,'-e',script,str(root),mode,str(BRIDGE)],capture_output=True,text=True,encoding='utf-8',timeout=10,check=False)
            self.assertEqual(result.returncode,0,result.stderr)
            data=json.loads(result.stdout)
            self.assertNotIn('private secret',result.stdout)
            return data

    def test_explicit_absolute_web_root_in_browser(self):
        value=self.check_startup('explicit')
        self.assertFalse(value['dirnamePresent'])
        self.assertEqual(value['connects'],1)
        self.assertIsNone(value['diagnostic'])

    def test_nw_manifest_resolves_html_even_with_node_main(self):
        value=self.check_startup('nw-main')
        self.assertEqual(value['connects'],1)
        self.assertIsNone(value['diagnostic'])

    def test_browser_main_module_fallback(self):
        self.assertEqual(self.check_startup('main-module')['connects'],1)

    def test_commonjs_legacy_fallback_is_guarded(self):
        self.assertEqual(self.check_startup('commonjs')['connects'],1)

    def test_explicit_invalid_root_does_not_silently_use_other_game(self):
        for mode in ['invalid-explicit','relative-explicit','no-root']:
            with self.subTest(mode=mode):
                value=self.check_startup(mode)
                self.assertEqual(value['connects'],0)
                self.assertEqual(value['diagnostic']['code'],'web_root_invalid')
                self.assertTrue(value['diagnostic']['timestamp'])

    def test_node_api_failure_writes_sanitized_diagnostic(self):
        value=self.check_startup('node-unavailable')
        self.assertEqual(value['connects'],0)
        self.assertEqual(value['diagnostic']['code'],'node_unavailable')

    def test_initialization_exception_writes_sanitized_diagnostic(self):
        value=self.check_startup('init-failure')
        self.assertEqual(value['connects'],0)
        self.assertEqual(value['diagnostic']['code'],'initialization_failed')
        self.assertEqual(value['diagnostic']['errorType'],'TypeError')

if __name__=='__main__':
    unittest.main()
