/* Synthetic NW.js integration fixture. Never loads an actual game or plugins. */
(function () {
    'use strict';
    var fs = require('fs'), path = require('path'), net = require('net');
    var output = process.env.LT_NW_FIXTURE_OUTPUT;
    var mode = process.env.LT_NW_FIXTURE_MODE || 'explicit';
    var state = path.dirname(output), cache = path.join(state, 'translations.json');
    var appRoot = nw.App.startPath, webRoot = path.join(appRoot, 'www');
    var checks = [], messages = [], peers = [], revision = 0, entries = {};
    var report = { synthetic: true, runtimeCopiedToWorkspace: true, mode: mode,
        versions: { nw: process.versions.nw, node: process.versions.node, chromium: process.versions.chromium },
        globals: { dirname: typeof __dirname, process: typeof process, require: typeof require, globalThisIsWindow: globalThis === window },
        checks: checks, errors: [], realGameScriptsExecuted: false, providerRequests: false };
    window.addEventListener('error', function (e) { report.errors.push({ message: e.message, line: e.lineno }); });
    function check(label, value) {
        checks.push({ label: label, passed: !!value });
        if (!value) throw new Error(label);
    }
    function sleep(ms) { return new Promise(function (resolve) { setTimeout(resolve, ms); }); }
    async function until(predicate, label) {
        for (var i = 0; i < 100; i++) { if (predicate()) return; await sleep(30); }
        throw new Error('Timed out: ' + label);
    }
    function key(kind, text, context) {
        return ['en', 'zh-CN', kind].concat(context ? [context, text] : [text]).join('\x1e');
    }
    function publish(values) {
        Object.keys(values).forEach(function (name) { entries[name] = values[name]; });
        fs.writeFileSync(cache, JSON.stringify({ version: 5, revision: ++revision, entries: entries, qualities: {} }));
    }
    window.$plugins = [];
    window.DataManager = { onLoad: function () {}, loadMapData: function () {}, _databaseFiles: [{ name: '$dataActors', src: 'Actors.json' }] };
    window.Game_Message = function () { this._texts = []; this._choices = []; };
    Game_Message.prototype.add = function (text) { this._texts.push(text); };
    Game_Message.prototype.setChoices = function (choices) {
        if (this.reuseChoiceArray) { this._choices.length = 0; Array.prototype.push.apply(this._choices, choices); }
        else this._choices = choices.slice();
    };
    Game_Message.prototype.hasText = function () { return this._texts.length > 0; };
    window.Window_Base = function () {};
    Window_Base.prototype.drawText = function (text) { this.lastText = text; return text; };
    Window_Base.prototype.drawTextEx = function (text) { this.lastText = text; return text; };
    Window_Base.prototype.standardFontFace = function () { return 'GameFont'; };
    function subclass(name, face) {
        window[name] = function () {};
        window[name].prototype = Object.create(Window_Base.prototype);
        window[name].prototype.constructor = window[name];
        if (face) window[name].prototype.standardFontFace = face;
    }
    subclass('Window_Command'); Window_Command.prototype.addCommand = function (text) { return text; };
    subclass('Window_ChoiceList', function () { return 'FancyChoiceFont'; });
    subclass('Window_ScrollText', function () { return 'ScrollGameFont'; });
    subclass('Window_NameBox', function () { return 'NameGameFont'; });
    subclass('Window_IconHint', function () { return 'IconFont'; });
    window.$gameSystem = { face: 'VariableMessageFont', getMessageFontName: function () { return this.face; } };
    subclass('Window_Message', function () { return $gameSystem.getMessageFontName(); });
    window.Game_System = function () {};
    Game_System.prototype.mainFontFace = function () { return 'MZGameFont, sans-serif'; };
    var refreshes = 0, messageStarts = 0;
    var choiceWindow = { refresh: function () { refreshes++; } };
    var messageWindow = { _choiceWindow: choiceWindow, startMessage: function () { messageStarts++; } };
    window.SceneManager = { _scene: { _messageWindow: messageWindow, _windowLayer: { children: [] } } };
    window.$gameMessage = new Game_Message();
    // Only the authored public behavior is modeled; no third-party JS is loaded.
    window.Galv = { CPICS: { picList: [], setPic: function (index, match) {
        $gameMessage._choices[index] = $gameMessage._choices[index].replace(match[0], '');
        var parts = match[1].split(','); this.picList[index] = { img: parts[0], x: Number(parts[1]), y: Number(parts[2]) };
    }, getPics: function () {
        this.picList = [];
        for (var i = 0; i < $gameMessage._choices.length; i++) {
            var match = $gameMessage._choices[i].match(/<p:(.*)>/i);
            if (match) this.setPic(i, match);
        }
    } } };
    var server = net.createServer(function (peer) {
        peers.push(peer); peer.setEncoding('utf8'); var incoming = '';
        peer.on('error', function () {});
        peer.on('data', function (chunk) {
            incoming += chunk; var newline;
            while ((newline = incoming.indexOf('\n')) >= 0) {
                var line = incoming.slice(0, newline); incoming = incoming.slice(newline + 1);
                if (!line) continue;
                var value = JSON.parse(line); messages.push(value);
                if (value.type === 'bridge_hello') peer.write(JSON.stringify({ type: 'bridge_reset' }) + '\n');
            }
        });
    });
    async function run() {
        await new Promise(function (resolve) { server.listen(0, '127.0.0.1', resolve); });
        process.env.EN_CN_LT_PORT = String(server.address().port);
        process.env.EN_CN_LT_SOURCE_LANGUAGE = 'en'; process.env.EN_CN_LT_TARGET_LANGUAGE = 'zh-CN';
        process.env.EN_CN_LT_DISCOVERY_MODE = 'directory'; process.env.EN_CN_LT_CACHE_PATH = cache;
        process.env.EN_CN_LT_FONT_FAMILY = 'Microsoft YaHei';
        process.env.EN_CN_LT_RPGM_DIAGNOSTIC_PATH = path.join(state, 'rpgmaker-bridge-startup-error.log');
        if (mode === 'explicit') process.env.EN_CN_LT_RPGM_WEB_ROOT = webRoot;
        else if (mode === 'invalid-root') process.env.EN_CN_LT_RPGM_WEB_ROOT = path.join(appRoot, 'missing');
        else delete process.env.EN_CN_LT_RPGM_WEB_ROOT;
        var initial = {}; initial[key('dialogue', 'Cached greeting')] = '已缓存的问候'; publish(initial);
        await new Promise(function (resolve, reject) {
            var script = document.createElement('script'); script.src = 'js/plugins/EN_CN_LiveTranslator_RPGMaker.js';
            script.onload = resolve; script.onerror = reject; document.head.appendChild(script);
        });
        check('real NW version matches Lisa', process.versions.nw === '0.49.2');
        check('browser context has no __dirname', typeof __dirname === 'undefined');
        check('window remains bridge global context', globalThis === window);
        if (mode === 'invalid-root') {
            await sleep(150);
            var diagnostic = JSON.parse(fs.readFileSync(process.env.EN_CN_LT_RPGM_DIAGNOSTIC_PATH, 'utf8'));
            check('invalid explicit root reports startup error', diagnostic.code === 'web_root_invalid');
            check('failed startup sends no ready handshake', !messages.some(function (m) { return m.type === 'bridge_hello'; }));
            check('failed startup installs no hooks', !Game_Message.prototype._enCnLiveTranslatorWrapped);
            return;
        }
        await until(function () { return messages.some(function (m) { return m.type === 'bridge_status'; }); }, 'handshake');
        check('bridge handshake reached reset and status', messages.some(function (m) { return m.type === 'bridge_hello'; }));
        check('data hook installed', DataManager._enCnLiveTranslatorWrapped);
        check('message hook installed', Game_Message.prototype._enCnLiveTranslatorWrapped);
        check('UI hook installed', Window_Base.prototype._enCnLiveTranslatorUiWrapped);
        check('no startup error log', !fs.existsSync(process.env.EN_CN_LT_RPGM_DIAGNOSTIC_PATH));
        $gameMessage.add('Cached greeting'); check('cached draft displays immediately', $gameMessage._texts[0] === '已缓存的问候');
        $gameMessage.add('Late greeting');
        var tagged = 'Open the door<p:DoorPic,10,20>';
        $gameMessage.setChoices([tagged, 'Stay here']); Galv.CPICS.getPics();
        check('picture plugin strips exact metadata', $gameMessage._choices[0] === 'Open the door');
        check('picture metadata retained before translation', Galv.CPICS.picList[0].img === 'DoorPic' && Galv.CPICS.picList[0].x === 10);
        window.$dataActors = [null, { id: 1, name: 'Synthetic Guide', nickname: '', profile: '' }, { id: 2, name: 'Synthetic Guide', nickname: '', profile: '' }];
        DataManager.onLoad($dataActors);
        var update = {}; update[key('dialogue', 'Late greeting')] = '迟到的问候';
        update[key('menu', tagged)] = '打开门<p:DoorPic,10,20>'; update[key('name', 'Synthetic Guide')] = '合成向导';
        publish(update);
        await until(function () { return $gameMessage._choices[0] === '打开门' && $gameMessage._texts[1] === '迟到的问候' && $dataActors[1].name === '合成向导'; }, 'late apply');
        check('late draft updates active dialogue', $gameMessage._texts[1] === '迟到的问候');
        check('late tagged choice updates after metadata consumed', $gameMessage._choices[0] === '打开门');
        check('late choice never displays picture tag', $gameMessage._choices[0].indexOf('<p:') < 0);
        check('late choice keeps picture identity and coordinates', JSON.stringify(Galv.CPICS.picList[0]) === JSON.stringify({ img: 'DoorPic', x: 10, y: 20 }));
        check('global name cache applies across actor contexts', $dataActors[1].name === '合成向导' && $dataActors[2].name === '合成向导');
        await sleep(30); check('active choice refreshes after apply', refreshes > 0); check('active message refreshes after apply', messageStarts > 0);
        update = {}; update[key('menu', tagged)] = '把门打开<p:DoorPic,10,20>'; publish(update);
        await until(function () { return $gameMessage._choices[0] === '把门打开'; }, 'refined choice');
        check('refinement preserves presentation binding', $gameMessage._choices[0] === '把门打开');
        $gameMessage.reuseChoiceArray = true;
        var old = 'Old option<p:OldPic,1,2>';
        $gameMessage.setChoices([old]); Galv.CPICS.getPics(); var reused = $gameMessage._choices;
        $gameMessage.setChoices(['New option']); check('fixture reuses same choice array', reused === $gameMessage._choices);
        update = {}; update[key('menu', old)] = '旧选项<p:OldPic,1,2>'; publish(update); await sleep(650);
        check('old generation cannot overwrite reused choice array', $gameMessage._choices[0] === 'New option');
        var unrelated = 'Protected option<p:SafePic,3,4>';
        $gameMessage.setChoices([unrelated]); Galv.CPICS.getPics(); $gameMessage._choices[0] = 'Different current action';
        update = {}; update[key('menu', unrelated)] = '受保护选项<p:SafePic,3,4>'; publish(update); await sleep(650);
        check('unrelated third-party text mutation is not authorized', $gameMessage._choices[0] === 'Different current action');
        var faces = { base: new Window_Base().standardFontFace(), choice: new Window_ChoiceList().standardFontFace(),
            scroll: new Window_ScrollText().standardFontFace(), name: new Window_NameBox().standardFontFace(),
            message: new Window_Message().standardFontFace(), icon: new Window_IconHint().standardFontFace(), mz: new Game_System().mainFontFace() };
        Object.keys(faces).forEach(function (name) { check(name + ' font retains original and adds Chinese fallback', faces[name].indexOf('Microsoft YaHei') > 0); });
        check('icon font remains first choice', faces.icon.indexOf('IconFont,') === 0);
        $gameSystem.face = 'AnotherGameFont'; check('dynamic YEP message font still respected', new Window_Message().standardFontFace().indexOf('AnotherGameFont,') === 0);
        $gameSystem.face = 'GameFont, Microsoft YaHei'; check('font fallback is not duplicated', (new Window_Message().standardFontFace().match(/Microsoft YaHei/g) || []).length === 1);
        report.fontFaces = faces;
        var canvas = document.createElement('canvas'); canvas.width = 840; canvas.height = 330; var ctx = canvas.getContext('2d');
        ctx.fillStyle = '#202020'; ctx.fillRect(0, 0, 840, 330); ctx.fillStyle = '#eeeeee';
        ['中文菜单：打开门', '姓名：合成向导', '迟到的问候', 'English font and 中文 fallback'].forEach(function (line, i) {
            ctx.font = '24px ' + faces.message; ctx.fillText(line, 20, 55 + i * 65);
        });
        fs.writeFileSync(path.join(state, 'font-render.png'), Buffer.from(canvas.toDataURL('image/png').split(',')[1], 'base64'));
        check('system Chinese fallback available', document.fonts.check('24px "Microsoft YaHei"', '中文菜单'));
        check('runtime misses recorded', fs.existsSync(path.join(state, 'runtime-misses.tsv')));
        check('runtime progress recorded', fs.existsSync(path.join(state, 'runtime-progress.tsv')));
        check('capture traffic reached loopback', messages.filter(function (m) { return m.type === 'capture'; }).length >= 4);
        check('no browser exceptions', report.errors.length === 0);
    }
    run().then(function () { report.success = true; }, function (error) { report.success = false; report.failure = error.stack || String(error); }).then(function () {
        report.messageCounts = {};
        messages.forEach(function (m) { report.messageCounts[m.type] = (report.messageCounts[m.type] || 0) + 1; });
        fs.writeFileSync(output, JSON.stringify(report, null, 2)); peers.forEach(function (peer) { peer.destroy(); });
        server.close(); nw.App.quit();
    });
})();
