import base64
import json
import os
import pathlib
import shutil
import subprocess
import tempfile
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[2]
BRIDGE = ROOT / "bridge" / "rpgmaker" / "EN_CN_LiveTranslator_RPGMaker.js"


def find_node_executable():
    candidate = shutil.which("node")
    if candidate is None:
        return None
    path = pathlib.Path(candidate)
    if path.suffix.lower() not in {".cmd", ".bat"}:
        return str(path)

    # The bundled Windows runtime exposes node through bin/node.CMD. Running
    # that shim directly through subprocess can return exit code 0 while
    # dropping redirected stdout, so prefer the real sibling executable.
    bundled = path.parent.parent / "tools" / "nodejs" / "node.exe"
    return str(bundled) if bundled.is_file() else None


NODE = find_node_executable()


def extract_document(file_name, document):
    if not BRIDGE.exists():
        raise unittest.SkipTest("RPG Maker bridge has not been created yet")
    if NODE is None:
        raise unittest.SkipTest("Node.js is not available")

    script = f"""
process.env.EN_CN_LT_RPGM_TEST = "1";
const api = require({json.dumps(str(BRIDGE))});
if (!api || typeof api.extractDocument !== "function") {{
  throw new Error("RPG Maker bridge must export extractDocument in test mode");
}}
let input = "";
process.stdin.setEncoding("utf8");
process.stdin.on("data", chunk => input += chunk);
process.stdin.on("end", () => {{
  const request = JSON.parse(input);
  const result = api.extractDocument(request.fileName, request.document);
  process.stdout.write(JSON.stringify(result));
}});
"""
    environment = os.environ.copy()
    environment["EN_CN_LT_RPGM_TEST"] = "1"
    completed = subprocess.run(
        [NODE, "-e", script],
        input=json.dumps({"fileName": file_name, "document": document}),
        text=True,
        capture_output=True,
        env=environment,
        cwd=ROOT,
        timeout=15,
        check=False,
    )
    if completed.returncode != 0:
        raise AssertionError(completed.stderr or completed.stdout)
    return json.loads(completed.stdout)


def run_runtime_protocol_scenario():
    if not BRIDGE.exists():
        raise unittest.SkipTest("RPG Maker bridge has not been created yet")
    if NODE is None:
        raise unittest.SkipTest("Node.js is not available")

    with tempfile.TemporaryDirectory(prefix="rpgmaker-bridge-") as temporary:
        game_root = pathlib.Path(temporary)
        plugin_dir = game_root / "bridge" / "rpgmaker"
        data_dir = game_root / "data"
        plugin_dir.mkdir(parents=True)
        (game_root / "js").mkdir()
        (game_root / "data").mkdir(exist_ok=True)
        data_dir.mkdir(exist_ok=True)
        plugin_path = plugin_dir / BRIDGE.name
        shutil.copy2(BRIDGE, plugin_path)
        (data_dir / "Items.json").write_text(
            json.dumps(
                [
                    None,
                    {"id": 1, "name": "Catalog only", "description": ""},
                    {"id": 2, "name": "Promote me", "description": ""},
                ]
            ),
            encoding="utf-8",
        )

        script = f"""
const net = require("net");
const pluginPath = {json.dumps(str(plugin_path))};

function waitFor(predicate, label, timeout) {{
  timeout = timeout || 4000;
  const started = Date.now();
  return new Promise((resolve, reject) => {{
    function poll() {{
      if (predicate()) return resolve();
      if (Date.now() - started >= timeout) return reject(new Error("timeout: " + label));
      setTimeout(poll, 5);
    }}
    poll();
  }});
}}

function trackedArray(values, writes, shouldThrow) {{
  return new Proxy(Array.from(values || []), {{
    set(target, key, value) {{
      if (/^\\d+$/.test(String(key))) {{
        writes[key] = (writes[key] || 0) + 1;
        if (shouldThrow && shouldThrow(String(key), value)) throw new Error("blocked test write");
      }}
      return Reflect.set(target, key, value);
    }}
  }});
}}

(async function () {{
  let peer = null;
  let incoming = "";
  const messages = [];
  const server = net.createServer(socket => {{
    peer = socket;
    socket.setEncoding("utf8");
    socket.on("data", chunk => {{
      incoming += chunk;
      let newline;
      while ((newline = incoming.indexOf("\\n")) >= 0) {{
        const line = incoming.slice(0, newline);
        incoming = incoming.slice(newline + 1);
        if (!line) continue;
        const message = JSON.parse(line);
        messages.push(message);
        if (message.type === "bridge_hello") {{
          socket.write(JSON.stringify({{type: "bridge_reset"}}) + "\\n");
        }}
      }}
    }});
  }});
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));

  process.env.EN_CN_LT_PORT = String(server.address().port);
  process.env.EN_CN_LT_SOURCE_LANGUAGE = "en";
  process.env.EN_CN_LT_TARGET_LANGUAGE = "zh-CN";
  delete process.env.EN_CN_LT_RPGM_TEST;

  const textWrites = Object.create(null);
  const choiceWrites = Object.create(null);
  let rejectBrokenChoice = false;

  global.Game_Message = function () {{
    this._texts = trackedArray([], textWrites, null);
    this._choices = trackedArray([], choiceWrites, (key, value) =>
      rejectBrokenChoice && key === "1" && value === "损坏选项");
  }};
  global.Game_Message.prototype.add = function (text) {{ this._texts.push(text); }};
  global.Game_Message.prototype.hasText = function () {{ return this._texts.length > 0; }};
  global.Game_Message.prototype.setChoices = function (choices) {{
    this._choices.length = 0;
    choices.forEach(choice => this._choices.push(choice));
  }};
  global.Window_Base = function () {{}};
  global.Window_Base.prototype.drawText = function (text) {{ return text; }};
  global.Window_Base.prototype.drawTextEx = function (text) {{ return text; }};
  global.Window_Command = function () {{}};
  global.Window_Command.prototype = Object.create(global.Window_Base.prototype);
  global.Window_Command.prototype.addCommand = function (name) {{ return name; }};
  global.$gameMessage = new global.Game_Message();
  global.SceneManager = {{_scene: {{_windowLayer: {{children: []}}}}}};

  require(pluginPath);
  await waitFor(() => messages.filter(m => m.type === "lookup").length >= 2,
    "background catalog lookups");

  const window = new global.Window_Base();
  window.drawText("Promote me");
  window.drawText("Promote me");
  global.$gameMessage.add("Repeat now.");
  global.$gameMessage.add("Repeat now.");
  global.$gameMessage.setChoices(["Accept now", "Broken choice"], 0, 0);
  window.drawText("Fresh UI");

  await waitFor(() => messages.some(m => m.type === "lookup_priority")
    && messages.filter(m => m.type === "lookup" && m.priority === "live").length >= 4,
    "live requests and background promotion");

  function lookup(text) {{
    return messages.find(message => message.type === "lookup" && message.text === text);
  }}
  function respond(text, translation) {{
    const request = lookup(text);
    if (!request) throw new Error("missing lookup for " + text);
    peer.write(JSON.stringify({{
      type: "translation", id: request.id, kind: request.kind,
      text: request.text, context: request.context, translation: translation
    }}) + "\\n");
  }}

  global.$gameMessage._texts[0] = "Already advanced.";
  Object.keys(textWrites).forEach(key => delete textWrites[key]);
  Object.keys(choiceWrites).forEach(key => delete choiceWrites[key]);
  rejectBrokenChoice = true;

  respond("Repeat now.", "立即重复。");
  respond("Accept now", "接受");
  respond("Broken choice", "损坏选项");
  respond("Promote me", "提升我");
  respond("Fresh UI", "新界面");
  await waitFor(() => messages.filter(m => m.type === "translation_applied").length >= 5,
    "translation application acknowledgements");

  const repeated = lookup("Repeat now.");
  peer.write(JSON.stringify({{
    type: "translation", id: repeated.id, kind: repeated.kind,
    text: repeated.text, context: repeated.context, translation: "不应再次写入"
  }}) + "\\n");
  await new Promise(resolve => setTimeout(resolve, 40));

  const result = {{
    messages: messages,
    texts: Array.from(global.$gameMessage._texts),
    choices: Array.from(global.$gameMessage._choices),
    textWrites: textWrites,
    choiceWrites: choiceWrites
  }};
  process.stdout.write(JSON.stringify(result));
  if (peer) peer.destroy();
  server.close();
  setTimeout(() => process.exit(0), 10);
}})().catch(error => {{
  process.stderr.write(error && error.stack ? error.stack : String(error));
  process.exit(1);
}});
"""
        environment = os.environ.copy()
        environment.pop("EN_CN_LT_RPGM_TEST", None)
        completed = subprocess.run(
            [NODE, "-e", script],
            text=True,
            encoding="utf-8",
            capture_output=True,
            env=environment,
            cwd=ROOT,
            timeout=15,
            check=False,
        )
        if completed.returncode != 0:
            raise AssertionError(completed.stderr or completed.stdout)
        return json.loads(completed.stdout)


def run_directory_cache_scenario():
    if not BRIDGE.exists():
        raise unittest.SkipTest("RPG Maker bridge has not been created yet")
    if NODE is None:
        raise unittest.SkipTest("Node.js is not available")

    with tempfile.TemporaryDirectory(prefix="rpgmaker-directory-cache-") as temporary:
        game_root = pathlib.Path(temporary)
        plugin_dir = game_root / "bridge" / "rpgmaker"
        data_dir = game_root / "data"
        live_data = game_root / "LiveTranslatorData"
        plugin_dir.mkdir(parents=True)
        (game_root / "js").mkdir()
        (game_root / "data").mkdir(exist_ok=True)
        data_dir.mkdir(exist_ok=True)
        live_data.mkdir()
        plugin_path = plugin_dir / BRIDGE.name
        shutil.copy2(BRIDGE, plugin_path)
        (data_dir / "Items.json").write_text(
            json.dumps([None, {"id": 1, "name": "Must not be runtime scanned"}]),
            encoding="utf-8",
        )
        separator = "\x1e"
        cache_path = live_data / "translations.json"
        cache_entries = {
            separator.join(["en", "zh-CN", "dialogue", "Cached line"]): "缓存对白",
            separator.join(["en", "zh-CN", "menu", "Cached choice"]): "缓存选项",
            separator.join(["en", "zh-CN", "ui", "Cached UI"]): "缓存界面",
        }
        cache_entries.update(
            {
                separator.join(["en", "zh-CN", "ui", f"Burst UI {index}"]):
                    f"批量界面 {index}"
                for index in range(300)
            }
        )
        cache_path.write_text(
            json.dumps(
                {
                    "version": 2,
                    "entries": cache_entries,
                }
            ),
            encoding="utf-8",
        )
        (live_data / "runtime-misses.tsv").write_text(
            "dialogue\t"
            + base64.b64encode(b"Missing line").decode("ascii")
            + "\tprior-run\n",
            encoding="utf-8",
        )
        (live_data / "runtime-progress.tsv").write_bytes(b"x" * (4 * 1024 * 1024))

        script = f"""
const fs = require("fs");
const net = require("net");
const pluginPath = {json.dumps(str(plugin_path))};
const cachePath = {json.dumps(str(cache_path))};
const missPath = {json.dumps(str(live_data / "runtime-misses.tsv"))};
const progressPath = {json.dumps(str(live_data / "runtime-progress.tsv"))};

function waitFor(predicate, label, timeout) {{
  timeout = timeout || 4000;
  const started = Date.now();
  return new Promise((resolve, reject) => {{
    function poll() {{
      if (predicate()) return resolve();
      if (Date.now() - started >= timeout) return reject(new Error("timeout: " + label));
      setTimeout(poll, 5);
    }}
    poll();
  }});
}}

(async function () {{
  let peer = null;
  let incoming = "";
  const messages = [];
  const server = net.createServer(socket => {{
    peer = socket;
    socket.setEncoding("utf8");
    socket.on("data", chunk => {{
      incoming += chunk;
      let newline;
      while ((newline = incoming.indexOf("\\n")) >= 0) {{
        const line = incoming.slice(0, newline);
        incoming = incoming.slice(newline + 1);
        if (!line) continue;
        const message = JSON.parse(line);
        messages.push(message);
        if (message.type === "bridge_hello") {{
          socket.write(JSON.stringify({{type: "bridge_reset"}}) + "\\n");
        }}
      }}
    }});
  }});
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));

  process.env.EN_CN_LT_PORT = String(server.address().port);
  process.env.EN_CN_LT_SOURCE_LANGUAGE = "en";
  process.env.EN_CN_LT_TARGET_LANGUAGE = "zh-CN";
  process.env.EN_CN_LT_CACHE_PATH = cachePath;
  process.env.EN_CN_LT_DISCOVERY_MODE = "directory";
  delete process.env.EN_CN_LT_RPGM_TEST;

  global.Game_Message = function () {{ this._texts = []; this._choices = []; }};
  global.Game_Message.prototype.add = function (text) {{ this._texts.push(text); }};
  global.Game_Message.prototype.hasText = function () {{ return this._texts.length > 0; }};
  global.Game_Message.prototype.setChoices = function (choices) {{ this._choices = Array.from(choices); }};
  global.Window_Base = function () {{}};
  global.Window_Base.prototype.drawText = function (text) {{ return text; }};
  global.Window_Base.prototype.drawTextEx = function (text) {{ return text; }};
  global.Window_Command = function () {{}};
  global.Window_Command.prototype = Object.create(global.Window_Base.prototype);
  global.Window_Command.prototype.addCommand = function (name) {{ return name; }};
  global.$gameMessage = new global.Game_Message();
  global.SceneManager = {{_scene: {{_windowLayer: {{children: []}}}}}};

  require(pluginPath);
  await waitFor(() => messages.some(message => message.type === "bridge_status"), "directory status");
  const window = new global.Window_Base();
  const realDateNow = Date.now;
  let progressNow = realDateNow();
  Date.now = () => progressNow;
  global.$gameMessage.add("Cached line");
  global.$gameMessage.add("Missing line");
  global.$gameMessage.add("Missing line");
  global.$gameMessage.setChoices(["Cached choice", "Missing choice"], 0, 0);
  const cachedUi = window.drawText("Cached UI");
  const missingUi = window.drawText("Missing UI");
  for (let index = 0; index < 300; index++) {{
    window.drawText("Burst UI " + index);
  }}
  window.drawText("Burst UI 299");
  progressNow += 1500;
  window.drawText("Burst UI 299");
  Date.now = realDateNow;
  await waitFor(() => fs.existsSync(missPath)
    && fs.readFileSync(missPath, "utf8").trim().split(/\\r?\\n/).length >= 3,
    "runtime miss telemetry");
  await waitFor(() => fs.existsSync(progressPath)
    && fs.readFileSync(progressPath, "utf8").trim().split(/\\r?\\n/).length >= 7,
    "runtime progress telemetry");
  await new Promise(resolve => setTimeout(resolve, 40));

  process.stdout.write(JSON.stringify({{
    messages: messages,
    texts: global.$gameMessage._texts,
    choices: global.$gameMessage._choices,
    cachedUi: cachedUi,
    missingUi: missingUi,
    misses: fs.readFileSync(missPath, "utf8").trim().split(/\\r?\\n/),
    progress: fs.readFileSync(progressPath, "utf8").trim().split(/\\r?\\n/),
    progressSize: fs.statSync(progressPath).size
  }}));
  if (peer) peer.destroy();
  server.close();
  setTimeout(() => process.exit(0), 10);
}})().catch(error => {{
  process.stderr.write(error && error.stack ? error.stack : String(error));
  process.exit(1);
}});
"""
        environment = os.environ.copy()
        environment.pop("EN_CN_LT_RPGM_TEST", None)
        completed = subprocess.run(
            [NODE, "-e", script],
            text=True,
            encoding="utf-8",
            capture_output=True,
            env=environment,
            cwd=ROOT,
            timeout=15,
            check=False,
        )
        if completed.returncode != 0:
            raise AssertionError(completed.stderr or completed.stdout)
        return json.loads(completed.stdout)


def run_directory_hot_reload_scenario():
    if not BRIDGE.exists():
        raise unittest.SkipTest("RPG Maker bridge has not been created yet")
    if NODE is None:
        raise unittest.SkipTest("Node.js is not available")

    with tempfile.TemporaryDirectory(prefix="rpgmaker-hot-reload-") as temporary:
        game_root = pathlib.Path(temporary)
        plugin_dir = game_root / "bridge" / "rpgmaker"
        live_data = game_root / "LiveTranslatorData"
        plugin_dir.mkdir(parents=True)
        (game_root / "js").mkdir()
        (game_root / "data").mkdir(exist_ok=True)
        live_data.mkdir()
        plugin_path = plugin_dir / BRIDGE.name
        source = BRIDGE.read_text(encoding="utf-8").replace("\n", "\r\n")
        plugin_path.write_bytes(source.encode("utf-8"))
        cache_path = live_data / "translations.json"
        cache_path.write_text(
            json.dumps(
                {
                    "version": 2,
                    "entries": {"\x1e".join(["en", "zh-CN", "ui", "Legacy"]): "旧缓存"},
                },
                ensure_ascii=False,
                separators=(",", ":"),
            ),
            encoding="utf-8",
        )

        script = r"""
const fs = require("fs");
const net = require("net");
const path = require("path");
const pluginPath = __PLUGIN_PATH__;
const cachePath = __CACHE_PATH__;
const fixedTime = new Date(1700000000000);
const originalReadFileSync = fs.readFileSync;
let fullReads = 0;
let cachePoll = null;
const originalSetInterval = global.setInterval;

fs.readFileSync = function (file) {
  if (path.resolve(String(file)) === path.resolve(cachePath)) fullReads++;
  return originalReadFileSync.apply(this, arguments);
};
global.setInterval = function (callback, delay) {
  if (delay === 500 && !cachePoll) {
    cachePoll = callback;
    return { unref: function () {} };
  }
  return originalSetInterval.apply(this, arguments);
};

function key(kind, text, context) {
  const parts = ["en", "zh-CN", kind];
  if (context) parts.push(context);
  parts.push(text);
  return parts.join("\x1e");
}

function documentBytes(revision, entries, padding) {
  const document = { version: 2 };
  if (padding) document.padding = "x".repeat(padding);
  if (revision !== null && revision !== undefined) document.revision = revision;
  document.entries = entries;
  return Buffer.from(JSON.stringify(document), "utf8");
}

function replaceCache(payload) {
  const temporary = cachePath + ".next";
  fs.writeFileSync(temporary, payload);
  fs.renameSync(temporary, cachePath);
  fs.utimesSync(cachePath, fixedTime, fixedTime);
}

function sleep(delay) {
  return new Promise(resolve => setTimeout(resolve, delay));
}

(async function () {
  let peer = null;
  const server = net.createServer(socket => {
    peer = socket;
    socket.setEncoding("utf8");
    socket.on("data", chunk => {
      String(chunk).split(/\r?\n/).forEach(line => {
        if (!line) return;
        const message = JSON.parse(line);
        if (message.type === "bridge_hello") {
          socket.write(JSON.stringify({ type: "bridge_reset" }) + "\n");
        }
      });
    });
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));

  process.env.EN_CN_LT_PORT = String(server.address().port);
  process.env.EN_CN_LT_SOURCE_LANGUAGE = "en";
  process.env.EN_CN_LT_TARGET_LANGUAGE = "zh-CN";
  process.env.EN_CN_LT_CACHE_PATH = cachePath;
  process.env.EN_CN_LT_DISCOVERY_MODE = "directory";
  delete process.env.EN_CN_LT_RPGM_TEST;

  global.Game_Message = function () { this._texts = []; this._choices = []; };
  global.Game_Message.prototype.add = function (text) { this._texts.push(text); };
  global.Game_Message.prototype.hasText = function () { return this._texts.length > 0; };
  global.Game_Message.prototype.setChoices = function (choices) { this._choices = Array.from(choices); };
  global.Window_Base = function () {};
  global.Window_Base.prototype.drawText = function (text) { return text; };
  global.Window_Base.prototype.drawTextEx = function (text) { return text; };
  global.Window_Command = function () {};
  global.Window_Command.prototype = Object.create(global.Window_Base.prototype);
  global.Window_Command.prototype.addCommand = function (name) { return name; };

  let messageStarts = 0;
  let choiceRefreshes = 0;
  let ordinaryRefreshes = 0;
  const choiceWindow = { refresh: function () { choiceRefreshes++; } };
  const messageWindow = {
    _choiceWindow: choiceWindow,
    _textState: {},
    startMessage: function () { messageStarts++; }
  };
  const ordinaryWindow = { refresh: function () { ordinaryRefreshes++; } };
  global.$gameMessage = new global.Game_Message();
  global.SceneManager = {
    _scene: {
      _messageWindow: messageWindow,
      _windowLayer: { children: [messageWindow, choiceWindow, ordinaryWindow] }
    }
  };

  require(pluginPath);
  if (typeof cachePoll !== "function") throw new Error("500ms cache poll was not installed");

  const initialReads = fullReads;
  const legacyPolls = [cachePoll(), cachePoll()];
  const legacyReads = fullReads - initialReads;

  replaceCache(documentBytes(1, { [key("ui", "Late header")]: "晚头部" }, 300));
  const lateInstalled = cachePoll();
  const readsAfterLateInstall = fullReads;
  const lateQuiet = cachePoll();
  const lateQuietReads = fullReads - readsAfterLateInstall;
  await sleep(20);

  const mismatchedRevision = Buffer.from(
    '{"version":2,"revision":2,"entries":'
      + JSON.stringify({ [key("dialogue", "A")]: "错误快照" })
      + ',"revision":99}',
    "utf8"
  );
  replaceCache(mismatchedRevision);
  const mismatchInstalled = cachePoll();

  replaceCache(documentBytes(2, {
    [key("dialogue", "A")]: "甲一",
    [key("dialogue", "B")]: "乙一"
  }));
  const firstInstalled = cachePoll();
  global.$gameMessage = new global.Game_Message();
  global.$gameMessage.add("A");
  global.$gameMessage.add("B");
  const firstValues = global.$gameMessage._texts.slice();

  replaceCache(documentBytes(3, { [key("dialogue", "A")]: "甲二" }));
  const freshInstalled = cachePoll();
  global.$gameMessage = new global.Game_Message();
  global.$gameMessage.add("A");
  global.$gameMessage.add("B");
  const freshValues = global.$gameMessage._texts.slice();

  const malformed = documentBytes(4, { [key("dialogue", "A")]: "甲坏" });
  malformed[malformed.length - 1] = "!".charCodeAt(0);
  replaceCache(malformed);
  const malformedInstalled = cachePoll();
  global.$gameMessage = new global.Game_Message();
  global.$gameMessage.add("A");
  global.$gameMessage.add("B");
  const malformedValues = global.$gameMessage._texts.slice();

  const staleMessage = new global.Game_Message();
  global.$gameMessage = staleMessage;
  staleMessage.add("Late");
  staleMessage._texts[0] = "Already advanced";
  const startsBeforeLate = messageStarts;
  replaceCache(documentBytes(4, {
    [key("dialogue", "A")]: "甲二",
    [key("dialogue", "Late")]: "迟到译文"
  }));
  const lateBindingInstalled = cachePoll();
  await sleep(20);
  const staleValue = staleMessage._texts[0];
  const staleStartDelta = messageStarts - startsBeforeLate;
  global.$gameMessage = new global.Game_Message();
  global.$gameMessage.add("Late");
  const nextGenerationValue = global.$gameMessage._texts[0];

  const activeMessage = new global.Game_Message();
  global.$gameMessage = activeMessage;
  activeMessage.add("Current");
  activeMessage.add("Untouched");
  activeMessage.setChoices(["Pick"], 0, 0);
  const startsBeforeRelated = messageStarts;
  const choicesBeforeRelated = choiceRefreshes;
  replaceCache(documentBytes(5, {
    [key("dialogue", "A")]: "甲二",
    [key("dialogue", "Late")]: "迟到译文",
    [key("dialogue", "Current", "rpgm:runtime:dialogue:Current")]: "当前译文",
    [key("menu", "Pick", "rpgm:runtime:menu:Pick")]: "选择译文",
    [key("ui", "Offline")]: "离线一"
  }));
  const relatedInstalled = cachePoll();
  await sleep(20);
  const relatedTexts = activeMessage._texts.slice();
  const relatedChoices = activeMessage._choices.slice();
  const relatedStartDelta = messageStarts - startsBeforeRelated;
  const relatedChoiceDelta = choiceRefreshes - choicesBeforeRelated;

  const startsBeforeUpgrade = messageStarts;
  const choicesBeforeUpgrade = choiceRefreshes;
  replaceCache(documentBytes(6, {
    [key("dialogue", "A")]: "甲二",
    [key("dialogue", "Late")]: "迟到译文",
    [key("dialogue", "Current", "rpgm:runtime:dialogue:Current")]: "当前成品",
    [key("menu", "Pick", "rpgm:runtime:menu:Pick")]: "选择成品",
    [key("ui", "Offline")]: "离线一"
  }));
  const upgradeInstalled = cachePoll();
  await sleep(20);
  const upgradedTexts = activeMessage._texts.slice();
  const upgradedChoices = activeMessage._choices.slice();
  const upgradeStartDelta = messageStarts - startsBeforeUpgrade;
  const upgradeChoiceDelta = choiceRefreshes - choicesBeforeUpgrade;

  activeMessage._texts[0] = "Already advanced again";
  activeMessage._choices[0] = "Another choice";
  const startsBeforeUnrelated = messageStarts;
  const choicesBeforeUnrelated = choiceRefreshes;
  replaceCache(documentBytes(7, {
    [key("dialogue", "A")]: "甲二",
    [key("dialogue", "Late")]: "迟到译文",
    [key("dialogue", "Current", "rpgm:runtime:dialogue:Current")]: "不应覆盖的迟到成品",
    [key("menu", "Pick", "rpgm:runtime:menu:Pick")]: "不应覆盖的迟到选择",
    [key("ui", "Offline")]: "离线二"
  }));
  const unrelatedInstalled = cachePoll();
  await sleep(20);
  const unrelatedStartDelta = messageStarts - startsBeforeUnrelated;
  const unrelatedChoiceDelta = choiceRefreshes - choicesBeforeUnrelated;

  const ordinaryBeforeBurst = ordinaryRefreshes;
  const startsBeforeUntouched = messageStarts;
  replaceCache(documentBytes(8, {
    [key("dialogue", "A")]: "甲二",
    [key("dialogue", "Late")]: "迟到译文",
    [key("dialogue", "Current", "rpgm:runtime:dialogue:Current")]: "不应覆盖的迟到成品",
    [key("dialogue", "Untouched")]: "稍后译文",
    [key("menu", "Pick", "rpgm:runtime:menu:Pick")]: "不应覆盖的迟到选择",
    [key("ui", "Offline")]: "离线二"
  }));
  const untouchedInstalled = cachePoll();
  replaceCache(documentBytes(9, {
    [key("dialogue", "A")]: "甲二",
    [key("dialogue", "Late")]: "迟到译文",
    [key("dialogue", "Current", "rpgm:runtime:dialogue:Current")]: "不应覆盖的迟到成品",
    [key("dialogue", "Untouched")]: "稍后译文",
    [key("menu", "Pick", "rpgm:runtime:menu:Pick")]: "不应覆盖的迟到选择",
    [key("ui", "Offline")]: "离线三"
  }));
  const burstInstalled = cachePoll();
  await sleep(550);

  const refreshOldMessage = new global.Game_Message();
  global.$gameMessage = refreshOldMessage;
  refreshOldMessage.add("Refresh guard");
  const startsBeforeRefreshGuard = messageStarts;
  replaceCache(documentBytes(10, {
    [key("dialogue", "A")]: "甲二",
    [key("dialogue", "Late")]: "迟到译文",
    [key("dialogue", "Current", "rpgm:runtime:dialogue:Current")]: "不应覆盖的迟到成品",
    [key("dialogue", "Untouched")]: "稍后译文",
    [key("dialogue", "Refresh guard")]: "刷新保护",
    [key("menu", "Pick", "rpgm:runtime:menu:Pick")]: "不应覆盖的迟到选择",
    [key("ui", "Offline")]: "离线三"
  }));
  const refreshGuardInstalled = cachePoll();
  global.$gameMessage = new global.Game_Message();
  await sleep(20);

  process.stdout.write(JSON.stringify({
    legacyPolls: legacyPolls,
    legacyReads: legacyReads,
    lateInstalled: lateInstalled,
    lateQuiet: lateQuiet,
    lateQuietReads: lateQuietReads,
    mismatchInstalled: mismatchInstalled,
    firstInstalled: firstInstalled,
    firstValues: firstValues,
    freshInstalled: freshInstalled,
    freshValues: freshValues,
    malformedInstalled: malformedInstalled,
    malformedValues: malformedValues,
    lateBindingInstalled: lateBindingInstalled,
    staleValue: staleValue,
    staleStartDelta: staleStartDelta,
    nextGenerationValue: nextGenerationValue,
    relatedInstalled: relatedInstalled,
    relatedTexts: relatedTexts,
    relatedChoices: relatedChoices,
    relatedStartDelta: relatedStartDelta,
    relatedChoiceDelta: relatedChoiceDelta,
    upgradeInstalled: upgradeInstalled,
    upgradedTexts: upgradedTexts,
    upgradedChoices: upgradedChoices,
    upgradeStartDelta: upgradeStartDelta,
    upgradeChoiceDelta: upgradeChoiceDelta,
    unrelatedInstalled: unrelatedInstalled,
    unrelatedStartDelta: unrelatedStartDelta,
    unrelatedChoiceDelta: unrelatedChoiceDelta,
    staleUpgradedText: activeMessage._texts[0],
    staleUpgradedChoice: activeMessage._choices[0],
    untouchedInstalled: untouchedInstalled,
    burstInstalled: burstInstalled,
    untouchedValue: activeMessage._texts[1],
    untouchedStartDelta: messageStarts - startsBeforeUntouched,
    ordinaryBurstDelta: ordinaryRefreshes - ordinaryBeforeBurst,
    refreshGuardInstalled: refreshGuardInstalled,
    refreshGuardValue: refreshOldMessage._texts[0],
    refreshGuardStartDelta: messageStarts - startsBeforeRefreshGuard
  }));
  fs.readFileSync = originalReadFileSync;
  global.setInterval = originalSetInterval;
  if (peer) peer.destroy();
  server.close();
  setTimeout(() => process.exit(0), 10);
})().catch(error => {
  process.stderr.write(error && error.stack ? error.stack : String(error));
  process.exit(1);
});
"""
        script = script.replace("__PLUGIN_PATH__", json.dumps(str(plugin_path)))
        script = script.replace("__CACHE_PATH__", json.dumps(str(cache_path)))
        environment = os.environ.copy()
        environment.pop("EN_CN_LT_RPGM_TEST", None)
        completed = subprocess.run(
            [NODE, "-e", script],
            text=True,
            encoding="utf-8",
            capture_output=True,
            env=environment,
            cwd=ROOT,
            timeout=15,
            check=False,
        )
        if completed.returncode != 0:
            raise AssertionError(completed.stderr or completed.stdout)
        return json.loads(completed.stdout)


class RpgMakerBridgeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.runtime = run_runtime_protocol_scenario()

    def test_map_scans_dialogue_all_choices_scrolling_text_and_every_branch(self):
        document = {
            "displayName": "Old Town",
            "events": [
                None,
                {
                    "id": 1,
                    "name": "Internal Event Name",
                    "pages": [
                        {
                            "list": [
                                {"code": 101, "indent": 0, "parameters": ["", 0, 0, 2]},
                                {
                                    "code": 401,
                                    "indent": 0,
                                    "parameters": [r"\n<Alice>Hello there."],
                                },
                                {
                                    "code": 102,
                                    "indent": 0,
                                    "parameters": [["Take the left road", "Take the right road"], 0, 0, 2, 0],
                                },
                                {"code": 402, "indent": 0, "parameters": [0, "Take the left road"]},
                                {"code": 401, "indent": 1, "parameters": ["The left branch continues."]},
                                {"code": 402, "indent": 0, "parameters": [1, "Take the right road"]},
                                {"code": 401, "indent": 1, "parameters": ["The right branch continues."]},
                                {"code": 405, "indent": 0, "parameters": ["A long scrolling epilogue."]},
                            ]
                        }
                    ],
                },
            ],
        }

        entries = extract_document("Map001.json", document)
        pairs = [(entry["kind"], entry["text"]) for entry in entries]

        self.assertIn(("menu", "Take the left road"), pairs)
        self.assertIn(("menu", "Take the right road"), pairs)
        self.assertIn(("dialogue", "The left branch continues."), pairs)
        self.assertIn(("dialogue", "The right branch continues."), pairs)
        self.assertIn(("dialogue", "A long scrolling epilogue."), pairs)
        spoken = next(entry for entry in entries if "Hello there." in entry["text"])
        self.assertEqual("alice", spoken["speaker_key"])
        self.assertEqual("Alice", spoken["speaker_display"])
        self.assertTrue(spoken["context"].startswith("rpgm:Map001.json:"))

    def test_database_name_fields_are_classified_for_global_reuse(self):
        entries = extract_document(
            "Actors.json",
            [
                None,
                {
                    "id": 1,
                    "name": "Anna",
                    "nickname": "Annie",
                    "profile": "A childhood friend.",
                },
            ],
        )
        by_text = {entry["text"]: entry for entry in entries}

        self.assertEqual("name", by_text["Anna"]["kind"])
        self.assertEqual("name", by_text["Annie"]["kind"])
        self.assertEqual("description", by_text["A childhood friend."]["kind"])

    def test_common_event_scans_nested_choice_branches_in_file_order(self):
        document = [
            None,
            {
                "id": 1,
                "name": "Internal Common Event",
                "list": [
                    {"code": 102, "indent": 0, "parameters": [["Agree", "Refuse"], 0, 0, 2, 0]},
                    {"code": 402, "indent": 0, "parameters": [0, "Agree"]},
                    {"code": 401, "indent": 1, "parameters": ["Agreement route"]},
                    {"code": 402, "indent": 0, "parameters": [1, "Refuse"]},
                    {"code": 401, "indent": 1, "parameters": ["Refusal route"]},
                ],
            },
        ]

        entries = extract_document("CommonEvents.json", document)
        visible = [entry["text"] for entry in entries]

        self.assertEqual(
            ["Agree", "Refuse", "Agreement route", "Refusal route"],
            visible,
        )
        self.assertTrue(all(entry.get("branch_path") for entry in entries))

    def test_runtime_uses_one_lookup_and_promotes_background_to_live_once(self):
        messages = self.runtime["messages"]
        lookups = [message for message in messages if message["type"] == "lookup"]

        def for_text(text):
            return [message for message in lookups if message.get("text") == text]

        self.assertEqual(1, len(for_text("Repeat now.")))
        self.assertEqual("live", for_text("Repeat now.")[0]["priority"])
        self.assertEqual("live", for_text("Accept now")[0]["priority"])
        self.assertEqual("live", for_text("Broken choice")[0]["priority"])
        self.assertEqual("live", for_text("Fresh UI")[0]["priority"])
        promoted_lookup = for_text("Promote me")[0]
        self.assertEqual("background", promoted_lookup["priority"])
        self.assertEqual("background", for_text("Catalog only")[0]["priority"])

        promotions = [
            message
            for message in messages
            if message["type"] == "lookup_priority"
            and message.get("text") == "Promote me"
        ]
        self.assertEqual(1, len(promotions))
        self.assertEqual(promoted_lookup["id"], promotions[0]["id"])
        self.assertEqual("live", promotions[0]["priority"])

    def test_runtime_bindings_are_one_shot_stale_safe_and_acknowledged(self):
        acknowledgements = [
            message
            for message in self.runtime["messages"]
            if message["type"] == "translation_applied"
        ]

        def acknowledgement(text):
            matching = [message for message in acknowledgements if message.get("text") == text]
            self.assertEqual(1, len(matching), text)
            return matching[0]

        dialogue = acknowledgement("Repeat now.")
        self.assertEqual("applied", dialogue["status"])
        self.assertEqual(2, dialogue["total"])
        self.assertEqual(1, dialogue["applied"])
        self.assertEqual(0, dialogue["failed"])
        self.assertEqual(["Already advanced.", "立即重复。"], self.runtime["texts"])
        self.assertNotIn("0", self.runtime["textWrites"])
        self.assertEqual(1, self.runtime["textWrites"]["1"])

        self.assertEqual("applied", acknowledgement("Accept now")["status"])
        broken = acknowledgement("Broken choice")
        self.assertEqual("failed", broken["status"])
        self.assertEqual(1, broken["total"])
        self.assertEqual(0, broken["applied"])
        self.assertEqual(1, broken["failed"])
        self.assertEqual(["接受", "Broken choice"], self.runtime["choices"])

        for text in ("Promote me", "Fresh UI"):
            unbound = acknowledgement(text)
            self.assertEqual("unbound", unbound["status"])
            self.assertEqual(0, unbound["total"])


class RpgMakerDirectoryCacheTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.runtime = run_directory_cache_scenario()

    def test_directory_mode_never_submits_runtime_translation(self):
        message_types = [message["type"] for message in self.runtime["messages"]]
        self.assertNotIn("lookup", message_types)
        self.assertNotIn("lookup_priority", message_types)
        self.assertFalse(any(
            message.get("text") == "Must not be runtime scanned"
            for message in self.runtime["messages"]
        ))

    def test_directory_mode_applies_exact_cache_and_deduplicates_misses(self):
        self.assertEqual(["缓存对白", "Missing line", "Missing line"], self.runtime["texts"])
        self.assertEqual(["缓存选项", "Missing choice"], self.runtime["choices"])
        self.assertEqual("缓存界面", self.runtime["cachedUi"])
        self.assertEqual("Missing UI", self.runtime["missingUi"])
        decoded = [
            base64.b64decode(line.split("\t")[1]).decode("utf-8")
            for line in self.runtime["misses"]
        ]
        self.assertCountEqual(["Missing line", "Missing choice", "Missing UI"], decoded)

    def test_directory_progress_includes_cache_hits_and_avoids_frame_or_capture_duplicates(self):
        rows = [line.split("\t") for line in self.runtime["progress"]]
        self.assertTrue(all(
            (len(row) == 5 and row[0] == "v1" and row[1] == "ui")
            or (len(row) == 3 and row[:2] == ["v2", "screen"])
            for row in rows
        ))
        screens = [
            json.loads(base64.b64decode(row[2]).decode("utf-8"))
            for row in rows if row[0] == "v2"
        ]
        # A reconnect reports the empty initial page, then one complete final
        # page coalesces the three adds and setChoices from this fixture turn.
        self.assertEqual([0, 5], [len(screen["entries"]) for screen in screens])
        self.assertEqual(screens[0]["screen_id"], screens[1]["screen_id"])
        self.assertRegex(screens[0]["screen_id"], r"^rpgm:[A-Za-z0-9_-]+:1$")
        self.assertEqual([1, 2], [screen["screen_revision"] for screen in screens])
        self.assertEqual(
            [("dialogue", "Cached line"), ("dialogue", "Missing line"),
             ("dialogue", "Missing line"), ("menu", "Cached choice"), ("menu", "Missing choice")],
            [(entry["kind"], entry["text"]) for entry in screens[1]["entries"]],
        )
        for entry in screens[1]["entries"]:
            self.assertEqual("rpgm:runtime:" + entry["kind"] + ":" + entry["text"], entry["context"])
            self.assertEqual(entry["context"], entry["location"])
            self.assertEqual("", entry["speaker_key"])
            self.assertEqual("", entry["speaker_display"])
        decoded = [
            (
                row[1],
                base64.b64decode(row[2]).decode("utf-8"),
                base64.b64decode(row[3]).decode("utf-8"),
                base64.b64decode(row[4]).decode("utf-8"),
            )
            for row in rows if row[0] == "v1"
        ]
        decoded.extend(
            (entry["kind"], entry["text"], entry["context"], entry["location"])
            for screen in screens for entry in screen["entries"]
        )
        self.assertEqual(1, sum(text == "Cached line" for _, text, _, _ in decoded))
        self.assertEqual(2, sum(text == "Missing line" for _, text, _, _ in decoded))
        self.assertEqual(1, sum(text == "Cached choice" for _, text, _, _ in decoded))
        self.assertEqual(1, sum(text == "Cached UI" for _, text, _, _ in decoded))
        self.assertEqual(1, sum(text == "Missing UI" for _, text, _, _ in decoded))
        self.assertEqual(
            300,
            len({text for _, text, _, _ in decoded if text.startswith("Burst UI ")}),
        )
        self.assertEqual(2, sum(text == "Burst UI 299" for _, text, _, _ in decoded))
        self.assertLess(self.runtime["progressSize"], 4 * 1024 * 1024)

        captures = [
            message for message in self.runtime["messages"]
            if message.get("type") == "capture"
        ]
        self.assertFalse(any(message.get("kind") in {"dialogue", "menu"} for message in captures))
        socket_screens = [
            {field: message[field] for field in ("screen_id", "screen_revision", "entries")}
            for message in self.runtime["messages"] if message.get("type") == "capture_screen"
        ]
        self.assertEqual(screens, socket_screens)


class RpgMakerProgressStaticTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.source = BRIDGE.read_text(encoding="utf-8")

    def test_progress_writer_rejects_control_locations_and_rotates(self):
        self.assertIn("MAX_RUNTIME_PROGRESS_BYTES = 4 * 1024 * 1024", self.source)
        self.assertIn("/[\\x00-\\x1f\\x7f-\\x9f]/", self.source)
        self.assertIn("fs.truncateSync(runtimeProgressPath, 0)", self.source)

    def test_ui_progress_uses_bounded_short_debounce_not_lifetime_cap(self):
        self.assertIn("UI_PROGRESS_DEBOUNCE_MS", self.source)
        self.assertIn("MAX_UI_PROGRESS_RECENT", self.source)
        self.assertIn("pruneUiProgressState", self.source)
        self.assertNotIn("seen.count >= 256", self.source)

    def test_active_hot_reload_bindings_are_bounded_and_pruned(self):
        self.assertIn("MAX_ACTIVE_BINDINGS = 4096", self.source)
        self.assertIn("pruneEntryBindings", self.source)
        self.assertIn("pruneAllBindings", self.source)
        self.assertIn("activeBindingCount", self.source)


class RpgMakerDirectoryHotReloadTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.runtime = run_directory_hot_reload_scenario()

    def test_state_is_quiet_for_legacy_and_revision_after_prefix(self):
        self.assertEqual([False, False], self.runtime["legacyPolls"])
        self.assertEqual(0, self.runtime["legacyReads"])
        self.assertTrue(self.runtime["lateInstalled"])
        self.assertFalse(self.runtime["lateQuiet"])
        self.assertEqual(0, self.runtime["lateQuietReads"])
        self.assertFalse(self.runtime["mismatchInstalled"])

    def test_reload_swaps_fresh_map_and_keeps_last_good_snapshot(self):
        self.assertTrue(self.runtime["firstInstalled"])
        self.assertEqual(["甲一", "乙一"], self.runtime["firstValues"])
        self.assertTrue(self.runtime["freshInstalled"])
        self.assertEqual(["甲二", "B"], self.runtime["freshValues"])
        self.assertFalse(self.runtime["malformedInstalled"])
        self.assertEqual(["甲二", "B"], self.runtime["malformedValues"])

    def test_reload_is_generation_safe_relevant_and_refresh_throttled(self):
        self.assertTrue(self.runtime["lateBindingInstalled"])
        self.assertEqual("Already advanced", self.runtime["staleValue"])
        self.assertEqual(0, self.runtime["staleStartDelta"])
        self.assertEqual("迟到译文", self.runtime["nextGenerationValue"])
        self.assertTrue(self.runtime["relatedInstalled"])
        self.assertEqual(["当前译文", "Untouched"], self.runtime["relatedTexts"])
        self.assertEqual(["选择译文"], self.runtime["relatedChoices"])
        self.assertEqual(1, self.runtime["relatedStartDelta"])
        self.assertEqual(1, self.runtime["relatedChoiceDelta"])
        self.assertTrue(self.runtime["upgradeInstalled"])
        self.assertEqual(["当前成品", "Untouched"], self.runtime["upgradedTexts"])
        self.assertEqual(["选择成品"], self.runtime["upgradedChoices"])
        self.assertEqual(1, self.runtime["upgradeStartDelta"])
        self.assertEqual(1, self.runtime["upgradeChoiceDelta"])
        self.assertTrue(self.runtime["unrelatedInstalled"])
        self.assertEqual(0, self.runtime["unrelatedStartDelta"])
        self.assertEqual(0, self.runtime["unrelatedChoiceDelta"])
        self.assertEqual("Already advanced again", self.runtime["staleUpgradedText"])
        self.assertEqual("Another choice", self.runtime["staleUpgradedChoice"])
        self.assertTrue(self.runtime["untouchedInstalled"])
        self.assertTrue(self.runtime["burstInstalled"])
        self.assertEqual("稍后译文", self.runtime["untouchedValue"])
        self.assertEqual(1, self.runtime["untouchedStartDelta"])
        # This burst updates only message/choice bindings. It must not
        # execute unrelated ordinary-window refresh methods.
        self.assertEqual(0, self.runtime["ordinaryBurstDelta"])
        self.assertTrue(self.runtime["refreshGuardInstalled"])
        self.assertEqual("刷新保护", self.runtime["refreshGuardValue"])
        self.assertEqual(0, self.runtime["refreshGuardStartDelta"])


if __name__ == "__main__":
    unittest.main()
