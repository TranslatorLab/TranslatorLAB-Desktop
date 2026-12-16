const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const crypto = require('node:crypto');
const { createRequire } = require('node:module');
const { JSDOM } = createRequire(path.join(process.env.EDGE_TEST_DEPS, 'package.json'))('jsdom');
const browserRoot = process.env.EDGE_BROWSER_SOURCE_ROOT || path.join(__dirname, '../../browser/edge');
const source = name => fs.readFileSync(path.join(browserRoot, name), 'utf8');
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(predicate) {
  for (let n = 0; n < 100; n++) { if (predicate()) return; await wait(20); }
  assert.fail('condition not reached');
}
function event() { const callbacks = []; return { addListener: cb => callbacks.push(cb), fire: (...args) => callbacks.forEach(cb => cb(...args)) }; }
async function backgroundFixture(initialSession = {}, initialOptions = null) {
  const extensionId = 'test-extension', messages = [], pageMessages = [], local = {}, timers = new Set();
  let handler, native;
  if (initialOptions) local.options = initialOptions;
  const session = { ...initialSession };
  const store = backing => ({ get: async () => ({ ...backing }), set: async value => Object.assign(backing, value) });
  const chrome = {
    runtime: { id: extensionId, getURL: name => `chrome-extension://${extensionId}/${name}`,
      onMessage: { addListener: cb => handler = cb }, onStartup: event(),
      connectNative: () => {
        native = { onMessage: event(), onDisconnect: event(), disconnect() {}, postMessage(msg) {
          messages.push(msg);
          if (msg.type !== 'translate') queueMicrotask(() => native.onMessage.fire({ id: msg.id, ok: true,
            status: { state: 'unloaded', pending: 0 } }));
        } }; return native;
      } },
    storage: { local: store(local), session: store(session) },
    extension: { isAllowedFileSchemeAccess: async () => false },
    action: { setBadgeText: async () => {}, setBadgeBackgroundColor: async () => {} },
    scripting: { executeScript: async () => [], getRegisteredContentScripts: async () => [],
      registerContentScripts: async () => {}, unregisterContentScripts: async () => {} },
    tabs: { get: async id => ({ id, url: 'https://example.test/page' }), query: async () => [{ id: 1, url: 'https://example.test/page' }],
      sendMessage: async (id, msg, target) => pageMessages.push({ id, msg, target }), onRemoved: event(), onUpdated: event() },
    permissions: { contains: async () => true, onRemoved: event(), onAdded: event() },
  };
  const context = vm.createContext({ chrome, URL, crypto, queueMicrotask, console, clearTimeout,
    setTimeout: (...args) => { const timer = setTimeout(...args); timers.add(timer); return timer; } });
  const policy = new vm.SourceTextModule(source('policy.js'), { context });
  const background = new vm.SourceTextModule(source('background.js'), { context });
  await background.link(() => policy); await background.evaluate();
  const popup = { id: extensionId, url: chrome.runtime.getURL('popup.html') };
  const sender = { id: extensionId, tab: { id: 1 }, frameId: 0, documentId: 'doc-1', url: 'https://example.test/page' };
  return { chrome, local, session, policy: policy.namespace, sender, messages, pageMessages, get native() { return native; },
    call: (msg, from = popup) => new Promise(resolve => handler(msg, from, resolve)), close: () => timers.forEach(clearTimeout) };
}
function contentFixture(html, options, translate = items => items.map(item => ({ id: item.id, text: 'Translated' }))) {
  const dom = new JSDOM(html, { url: 'https://example.test/page', runScripts: 'outside-only', pretendToBeVisual: true });
  const { window } = dom;
  let listener, revision = 0, settings = options;
  const batches = [];
  window.chrome = { runtime: { id: 'test-extension', onMessage: { addListener: cb => listener = cb },
    sendMessage: async msg => {
      if (msg.type === 'hello') return { enabled: true, options: settings, configurationGeneration: revision };
      if (msg.type === 'translate') { batches.push(msg); return { ok: true, items: await translate(msg.items, settings, msg) }; }
      return { ok: true };
    } } };
  const getStyle = window.getComputedStyle.bind(window);
  window.getComputedStyle = element => { const style = getStyle(element); return { display: style.display,
    visibility: style.visibility || 'visible', opacity: style.opacity || '1' }; };
  window.HTMLElement.prototype.getBoundingClientRect = () => ({ top: 0, bottom: 25, width: 400, height: 25 });
  window.eval(source('content.js'));
  const message = msg => listener(msg, { id: 'test-extension' }, () => {});
  return { window, document: window.document, batches, message,
    change(next) { settings = next; revision++; message({ type: 'stop' }); message({ type: 'start' }); },
    close() { message({ type: 'stop' }); window.close(); } };
}

test('browser offers the same 38 source and 20 target languages as native HY', async () => {
  const f = await backgroundFixture();
  try {
    const native = fs.readFileSync(path.join(__dirname, '../../src/EnCn.LiveTranslator.Core/HyLanguageCatalog.cs'), 'utf8');
    const entries = [...native.matchAll(/new\("([^"]+)"[^\r\n]*?\)/g)];
    assert.equal(f.policy.LANGUAGES.length, 38);
    assert.equal(f.policy.LANGUAGES.filter(language => language.target).length, 20);
    assert.deepEqual(Array.from(f.policy.LANGUAGES, language => language.code), entries.map(entry => entry[1]));
    assert.deepEqual(Array.from(f.policy.LANGUAGES.filter(language => language.target), language => language.code),
      entries.filter(entry => !entry[0].includes('false')).map(entry => entry[1]));
    assert.equal(f.policy.options().sourceLanguage, 'auto'); assert.equal(f.policy.options().targetLanguage, 'zh-CN');
    assert.equal(f.policy.options({ sourceLanguage: 'JA_jp', targetLanguage: 'zh-Hant' }).sourceLanguage, 'ja');
    assert.equal(f.policy.options({ sourceLanguage: 'JA_jp', targetLanguage: 'zh-Hant' }).targetLanguage, 'zh-TW');
  } finally { f.close(); }
});

test('all twenty targets survive preferences and native request fields', async () => {
  const targets = ['zh-CN', 'zh-TW', 'en', 'ja', 'ru', 'ko', 'de', 'fr', 'es', 'it', 'pt', 'pl', 'cs', 'nl', 'tr', 'vi', 'ms', 'id', 'tl', 'uk'];
  const f = await backgroundFixture();
  try {
    for (const targetLanguage of targets) {
      assert.equal((await f.call({ type: 'save', options: { sourceLanguage: 'auto', targetLanguage } })).ok, true);
      await f.call({ type: 'start', tabId: 1 });
      const permission = await f.call({ type: 'hello' }, f.sender);
      assert.equal(permission.options.targetLanguage, targetLanguage);
      const job = f.call({ type: 'translate', generation: 1, configurationGeneration: permission.configurationGeneration,
        items: [{ id: '1', text: 'Hello' }] }, f.sender);
      await new Promise(resolve => setImmediate(resolve));
      const batch = f.messages.findLast(msg => msg.type === 'translate');
      assert.equal(batch.options.targetLanguage, targetLanguage); assert.equal(batch.options.sourceLanguage, 'auto');
      f.native.onMessage.fire({ id: batch.id, ok: true, items: [{ id: '1', text: 'done' }] });
      assert.equal((await job).ok, true);
    }
  } finally { f.close(); }
});

test('CJK, Arabic and accented-only visible text are submitted to English', async () => {
  const f = contentFixture('<p>打开大门</p><p>名前</p><p>무료</p><p>مرحبا</p><p>ééé</p><p>12345 !</p>',
    { sourceLanguage: 'auto', targetLanguage: 'en' });
  try {
    await until(() => f.document.querySelectorAll('p')[4].textContent === 'Translated');
    assert.deepEqual(f.batches.flatMap(batch => batch.items).map(item => item.text), ['打开大门', '名前', '무료', 'مرحبا', 'ééé']);
    assert.equal(f.document.querySelectorAll('p')[5].textContent, '12345 !');
  } finally { f.close(); }
});

test('explicit Japanese Han reaches inference while auto Chinese remains preserved', async () => {
  const declared = contentFixture('<p>無料</p><p>名前</p>', { sourceLanguage: 'ja', targetLanguage: 'zh-CN' });
  const automatic = contentFixture('<p>中文保留</p>', { sourceLanguage: 'auto', targetLanguage: 'zh-CN' });
  try {
    await until(() => declared.document.querySelectorAll('p')[1].textContent === 'Translated');
    assert.deepEqual(Array.from(declared.batches[0].items, item => item.text), ['無料', '名前']);
    await wait(100); assert.equal(automatic.batches.length, 0); assert.equal(automatic.document.querySelector('p').textContent, '中文保留');
  } finally { declared.close(); automatic.close(); }
});

test('language change restores the DOM, clears cached translation and ignores old partial/final results', async () => {
  let finishOld;
  const f = contentFixture('<p id="done">First sentence</p><p id="pending">Second sentence</p>',
    { sourceLanguage: 'en', targetLanguage: 'ja' }, (items, settings, msg) => {
      if (settings.targetLanguage === 'ja') return new Promise(resolve => {
        f.message({ type: 'partial', generation: msg.generation, item: { id: items[0].id, text: '最初の文' } });
        finishOld = () => resolve(items.map(item => ({ id: item.id, text: '旧日语' })));
      });
      return items.map(item => ({ id: item.id, text: '新中文:' + item.text }));
    });
  try {
    await until(() => finishOld);
    assert.equal(f.document.getElementById('done').textContent, '最初の文');
    const old = f.batches[0];
    f.change({ sourceLanguage: 'en', targetLanguage: 'zh-CN' });
    assert.equal(f.document.getElementById('done').textContent, 'First sentence');
    f.message({ type: 'partial', generation: old.generation, item: { id: old.items[1].id, text: '迟到日语' } });
    assert.equal(f.document.getElementById('pending').textContent, 'Second sentence');
    finishOld();
    await until(() => f.document.getElementById('pending').textContent === '新中文:Second sentence');
    assert.equal(f.document.getElementById('done').textContent, '新中文:First sentence');
    assert.equal(f.batches.length, 2);
    assert.equal(f.batches[1].configurationGeneration, 1);
    assert.ok(f.batches[1].generation > old.generation);
  } finally { f.close(); }
});

test('save isolates old native work and serializes restart until the new pair is stored', async () => {
  const f = await backgroundFixture();
  try {
    await f.call({ type: 'start', tabId: 1 });
    const first = await f.call({ type: 'hello' }, f.sender);
    const oldJob = f.call({ type: 'translate', generation: 4, configurationGeneration: first.configurationGeneration,
      items: [{ id: '1', text: 'Old page' }] }, f.sender);
    await new Promise(resolve => setImmediate(resolve));
    const oldBatch = f.messages.findLast(msg => msg.type === 'translate');
    let storeFinished, storing;
    const oldSet = f.chrome.storage.local.set;
    f.chrome.storage.local.set = async value => {
      if (value.options) await new Promise(resolve => { storing = true; storeFinished = resolve; });
      return oldSet(value);
    };
    const save = f.call({ type: 'save', options: { sourceLanguage: 'zh-CN', targetLanguage: 'en' } });
    await until(() => storing);
    assert.ok(f.pageMessages.some(entry => entry.msg.type === 'stop'));
    const starts = f.pageMessages.filter(entry => entry.msg.type === 'start').length;
    const restart = f.call({ type: 'start', tabId: 1 });
    await wait(40); assert.equal(f.pageMessages.filter(entry => entry.msg.type === 'start').length, starts);
    storeFinished(); assert.equal((await save).ok, true); await restart;
    const second = await f.call({ type: 'hello' }, f.sender);
    assert.equal(second.options.targetLanguage, 'en'); assert.equal(second.options.sourceLanguage, 'zh-CN');
    const newJob = f.call({ type: 'translate', generation: 6, configurationGeneration: second.configurationGeneration,
      items: [{ id: '2', text: '新页面' }] }, f.sender);
    await new Promise(resolve => setImmediate(resolve));
    const newBatch = f.messages.findLast(msg => msg.type === 'translate');
    const partials = f.pageMessages.filter(entry => entry.msg.type === 'partial').length;
    f.native.onMessage.fire({ type: 'item', id: oldBatch.id, item: { id: '1', text: '旧译文' } });
    f.native.onMessage.fire({ id: oldBatch.id, ok: true, items: [{ id: '1', text: '旧译文' }] });
    assert.equal((await oldJob).ok, false);
    assert.equal(f.pageMessages.filter(entry => entry.msg.type === 'partial').length, partials);
    assert.equal((await f.call({ type: 'translate', configurationGeneration: first.configurationGeneration,
      items: [{ id: '3', text: 'Stale source' }] }, f.sender)).ok, false);
    f.native.onMessage.fire({ id: newBatch.id, ok: true, items: [{ id: '2', text: 'New page' }] });
    assert.equal((await newJob).ok, true);
  } finally { f.close(); }
});

test('identical language pair is rejected without stopping the active page', async () => {
  const f = await backgroundFixture();
  try {
    await f.call({ type: 'start', tabId: 1 }); await f.call({ type: 'hello' }, f.sender);
    const result = await f.call({ type: 'save', options: { sourceLanguage: 'en-US', targetLanguage: 'en' } });
    assert.equal(result.ok, false); assert.match(result.error, /不同/);
    assert.equal(f.pageMessages.some(entry => entry.msg.type === 'stop'), false);
  } finally { f.close(); }
});

test('service worker restart retains the configuration generation used by a live page', async () => {
  const f = await backgroundFixture({ configurationGeneration: 7 }, { sourceLanguage: 'zh-CN', targetLanguage: 'en' });
  try {
    await f.call({ type: 'start', tabId: 1 });
    const permission = await f.call({ type: 'hello' }, f.sender);
    assert.equal(permission.configurationGeneration, 7);
    const job = f.call({ type: 'translate', generation: 3, configurationGeneration: 7,
      items: [{ id: '1', text: '继续翻译' }] }, f.sender);
    await new Promise(resolve => setImmediate(resolve));
    const batch = f.messages.findLast(msg => msg.type === 'translate');
    assert.equal(batch.options.targetLanguage, 'en');
    f.native.onMessage.fire({ id: batch.id, ok: true, items: [{ id: '1', text: 'Continue translating' }] });
    assert.equal((await job).ok, true);
    await f.call({ type: 'save', options: { sourceLanguage: 'ja', targetLanguage: 'en' } });
    assert.equal(f.session.configurationGeneration, 8);
  } finally { f.close(); }
});

test('popup presents auto plus 38 sources, 20 targets and sends the chosen pair', async () => {
  const dom = new JSDOM(source('popup.html'), { url: 'chrome-extension://test-extension/popup.html', runScripts: 'outside-only' });
  const { window } = dom, calls = [];
  try {
    window.chrome = { runtime: { sendMessage: async msg => {
      calls.push(msg);
      return { ok: true, status: { state: 'unloaded' }, options: { model: 'hy-mt2', device: 'cpu', idleSeconds: 60,
        sourceLanguage: 'auto', targetLanguage: 'zh-CN' }, sites: [], origin: 'https://example.test', tabId: 1,
        target: { local: false, label: 'example.test' } };
    } } };
    const context = dom.getInternalVMContext();
    const policy = new vm.SourceTextModule(source('policy.js'), { context });
    const popup = new vm.SourceTextModule(source('popup.js'), { context });
    await popup.link(() => policy); await popup.evaluate();
    await until(() => window.document.getElementById('source-language').value === 'auto');
    assert.equal(window.document.getElementById('source-language').options.length, 39);
    assert.equal(window.document.getElementById('target-language').options.length, 20);
    window.document.getElementById('source-language').value = 'ja';
    window.document.getElementById('target-language').value = 'en';
    await window.document.getElementById('save').onclick();
    await until(() => calls.some(msg => msg.type === 'save'));
    const saved = calls.find(msg => msg.type === 'save').options;
    assert.equal(saved.sourceLanguage, 'ja'); assert.equal(saved.targetLanguage, 'en');
  } finally { window.close(); }
});
