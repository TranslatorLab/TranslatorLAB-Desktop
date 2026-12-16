const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const crypto = require('node:crypto');
function event() { const callbacks = []; return { addListener: cb => callbacks.push(cb), fire: (...args) => callbacks.forEach(cb => cb(...args)) }; }
async function fixture(initialUrl = 'https://example.test/page') {
  const extensionId = 'mdhaedmnkfgicefkgcgmoohlklmfjobc';
  let handler, native, connections = 0, currentUrl = initialUrl, fileAllowed = false;
  const messages = [], pageMessages = [], registered = [], allowed = new Set(), local = {}, session = {};
  const store = backing => ({ get: async () => ({ ...backing }), set: async value => Object.assign(backing, value) });
  const chrome = {
    runtime: { id: extensionId, getURL: name => `chrome-extension://${extensionId}/${name}`,
      onMessage: { addListener: fn => handler = fn },
      onStartup: event(),
      connectNative: () => {
        connections++;
        native = { onMessage: event(), onDisconnect: event(), disconnect: () => {},
          postMessage: msg => {
            messages.push(msg);
            if (msg.type !== 'translate') queueMicrotask(() => native.onMessage.fire({ id: msg.id, ok: true,
              status: { state: 'unloaded', pending: 0 } }));
          },
        }; return native;
      },
    },
    storage: { local: store(local), session: store(session) },
    extension: { isAllowedFileSchemeAccess: async () => fileAllowed },
    action: { setBadgeText: async () => {}, setBadgeBackgroundColor: async () => {} },
    scripting: { executeScript: async () => [], getRegisteredContentScripts: async () => registered,
      registerContentScripts: async scripts => registered.push(...scripts), unregisterContentScripts: async () => { registered.length = 0; } },
    tabs: { get: async id => ({ id, url: currentUrl }), query: async () => [{ id: 1, url: currentUrl }],
      sendMessage: async (id, msg, target) => { pageMessages.push({ id, msg, target }); }, onRemoved: event(), onUpdated: event() },
    permissions: { contains: async ({ origins }) => origins.every(x => allowed.has(x)), onRemoved: event(), onAdded: event() },
  };
  const timers = new Set();
  const context = vm.createContext({ chrome, URL, crypto, console, queueMicrotask,
    setTimeout: (...args) => { const id = setTimeout(...args); timers.add(id); return id; }, clearTimeout });
  const policy = new vm.SourceTextModule(fs.readFileSync(path.join(__dirname, '../../browser/edge/policy.js'), 'utf8'), { context });
  const background = new vm.SourceTextModule(fs.readFileSync(path.join(__dirname, '../../browser/edge/background.js'), 'utf8'), { context });
  await background.link(() => policy); await background.evaluate();
  const popup = { id: extensionId, url: chrome.runtime.getURL('popup.html') };
  const sender = { id: extensionId, tab: { id: 1 }, frameId: 0, documentId: 'doc-1', url: initialUrl };
  const call = (message, from = popup) => new Promise(resolve => handler(message, from, resolve));
  return { call, sender, popup, chrome, local, session, allowed, registered, messages, pageMessages,
    policy: policy.namespace, allowFile: value => { fileAllowed = value; }, navigate: url => { currentUrl = url; },
    get native() { return native; }, get connections() { return connections; }, close: () => timers.forEach(clearTimeout) };
}

test('opening popup is lazy; detecting connection sends only status, never inference', async () => {
  const f = await fixture();
  try {
    await f.call({ type: 'ui' }); assert.equal(f.connections, 0);
    await f.call({ type: 'check' }); assert.equal(f.connections, 1);
    assert.deepEqual(f.messages.map(x => x.type), ['status']);
  } finally { f.close(); }
});

test('browser context schema rejects missing fields, untrusted commands, controls and oversized messages', async () => {
  const f = await fixture();
  try {
    const context = { title: 'A title', scope: 'game', kind: 'choice', page: 'The source page.',
      block: 'Open the door.', before: 'She saw the door.', after: 'She went inside.' };
    assert.equal(f.policy.validItems([{ id: '1', text: 'Open the door.', context }]), true);
    for (const invalid of [{ ...context, model: 'injected' }, { ...context, scope: 'all-files' },
      { ...context, kind: 'execute' }, { ...context, title: '\0' }, { ...context, before: '\u0001' },
      { ...context, page: 'x'.repeat(12001) }, Object.fromEntries(Object.entries(context).filter(([key]) => key !== 'block'))])
      assert.equal(f.policy.validItems([{ id: '1', text: 'Open the door.', context: invalid }]), false);
    const large = { title: 'x'.repeat(256), scope: 'article', kind: 'prose', page: 'x'.repeat(12000),
      block: 'x'.repeat(4000), before: 'x'.repeat(2000), after: 'x'.repeat(2000) };
    assert.equal(f.policy.validItems(Array.from({ length: 4 }, (_, index) => ({ id: String(index + 1), text: 'x'.repeat(1200), context: large }))), false);
    assert.equal(f.connections, 0);
  } finally { f.close(); }
});

test('validated original page context reaches native inference without accepting page-selected settings', async () => {
  const f = await fixture();
  try {
    await f.call({ type: 'start', tabId: 1 }); await f.call({ type: 'hello' }, f.sender);
    const context = { title: 'A title', scope: 'game', kind: 'choice', page: 'The source page.',
      block: 'Open the door.', before: 'She saw the door.', after: 'She went inside.' };
    const job = f.call({ type: 'translate', generation: 1, items: [{ id: '1', text: 'Open the door.', context }],
      options: { model: 'injected', device: 'cpu' } }, f.sender);
    for (let attempt = 0; !f.messages.some(message => message.type === 'translate') && attempt < 10; attempt++)
      await new Promise(resolve => setTimeout(resolve, 5));
    const native = f.messages.find(message => message.type === 'translate');
    assert.equal(JSON.stringify(native.items[0].context), JSON.stringify(context));
    assert.equal(native.options.model, 'hy-mt2'); assert.equal(native.options.device, 'auto');
    f.native.onMessage.fire({ id: native.id, ok: true, items: [{ id: '1', text: '打开门。' }] });
    assert.equal((await job).ok, true);
  } finally { f.close(); }
});

test('legacy model settings and popup requests always resolve to HY while preserving device', async () => {
  const f = await fixture();
  try {
    for (const model of ['opus-en-zh', 'unknown', 'hy-mt2']) {
      const migrated = f.policy.options({ model, device: 'cpu', idleSeconds: 120 });
      assert.equal(migrated.model, 'hy-mt2');
      assert.equal(migrated.device, 'cpu');
      assert.equal(migrated.idleSeconds, 120);
    }
    assert.equal(f.connections, 0);
  } finally { f.close(); }
});

const localGame = 'file:///E:/%E8%BF%85%E9%9B%B7%E4%B8%8B%E8%BD%BD/Secret_Taboo_0.4.5/Secret%20Taboo%200.4.5/Secret%20Taboo.html';
test('local HTML has its own canonical scope; unsupported files and opaque origins are rejected', async () => {
  const f = await fixture(localGame);
  try {
    const target = f.policy.targetFor(localGame + '?mode=1#passage');
    assert.equal(target.key, localGame); assert.equal(target.local, true);
    assert.equal(target.label, '本地游戏 · Secret Taboo.html');
    assert.equal(f.policy.originOf(localGame.replace('/E:', '/e:')), localGame);
    for (const url of ['file:///E:/private.txt', 'file://server/shared/game.html', 'edge://extensions', 'data:text/html,Hi', 'blob:null/hi'])
      assert.equal(f.policy.targetFor(url), null);
  } finally { f.close(); }
});

test('local file access requires the Edge toggle and explicit grant without loading a model', async () => {
  const f = await fixture(localGame);
  try {
    const ui = await f.call({ type: 'ui' });
    assert.equal(ui.target.local, true); assert.equal(ui.fileAccessAllowed, false);
    assert.match((await f.call({ type: 'start', tabId: 1 })).error, /允许访问文件 URL/);
    f.allowFile(true);
    assert.equal((await f.call({ type: 'start', tabId: 1 })).ok, false);
    f.allowed.add('file:///*');
    assert.equal((await f.call({ type: 'start', tabId: 1 })).ok, true);
    assert.equal((await f.call({ type: 'hello' }, f.sender)).enabled, true);
    const input = { type: 'translate', generation: 1, items: [{ id: '1', text: 'Hello' }] };
    assert.equal((await f.call(input, { ...f.sender, url: 'file:///E:/Another.html' })).ok, false);
    assert.equal(f.connections, 0);
  } finally { f.close(); }
});

test('automatic local scopes register exact files; disabling one game retains the other', async () => {
  const f = await fixture(localGame);
  try {
    f.allowFile(true); f.allowed.add('file:///*');
    assert.equal((await f.call({ type: 'site', enabled: true, tabId: 1 })).ok, true);
    assert.equal(f.registered[0].matches[0], localGame);
    const second = 'file:///E:/Another.html'; f.navigate(second);
    f.chrome.permissions.onAdded.fire();
    assert.equal((await f.call({ type: 'site', enabled: true, tabId: 1 })).ok, true);
    assert.equal(f.registered.length, 2);
    f.navigate(localGame);
    assert.equal((await f.call({ type: 'site', enabled: false, tabId: 1 })).ok, true);
    assert.deepEqual(Array.from(f.local.sites), [second]);
    assert.equal(f.registered.length, 1); assert.equal(f.registered[0].matches[0], second);
    assert.equal(f.allowed.has('file:///*'), true);
    assert.equal((await f.call({ type: 'hello' }, { ...f.sender, documentId: 'doc-2' })).enabled, false);
    assert.equal((await f.call({ type: 'hello' }, { ...f.sender, documentId: 'doc-3', url: second + '#new' })).enabled, true);
  } finally { f.close(); }
});

test('revoking file access prevents subsequent local inference', async () => {
  const f = await fixture(localGame);
  try {
    f.allowFile(true); f.allowed.add('file:///*');
    await f.call({ type: 'start', tabId: 1 }); await f.call({ type: 'hello' }, f.sender);
    f.allowFile(false);
    const result = await f.call({ type: 'translate', items: [{ id: '1', text: 'Hello' }] }, f.sender);
    assert.equal(result.ok, false); assert.match(result.error, /允许访问文件 URL/);
    assert.equal(f.connections, 0);
  } finally { f.close(); }
});

test('passage cancellation does not disable translation or display a model failure', async () => {
  const f = await fixture();
  try {
    await f.call({ type: 'start', tabId: 1 }); await f.call({ type: 'hello' }, f.sender);
    const job = f.call({ type: 'translate', generation: 1, items: [{ id: '1', text: 'Old passage' }] }, f.sender);
    await new Promise(r => setImmediate(r));
    const batch = f.messages.at(-1);
    await f.call({ type: 'contextChanged' }, f.sender);
    assert.ok(f.messages.some(m => m.type === 'cancel' && m.requestId === batch.id));
    f.native.onMessage.fire({ id: batch.id, ok: false, cancelled: true, error: '翻译已停止。' });
    assert.equal((await job).cancelled, true);
    const ui = await f.call({ type: 'ui' });
    assert.equal(ui.page.enabled, true); assert.equal(ui.page.error, '');
  } finally { f.close(); }
});

test('one rejected fragment is a page warning and later batches still translate', async () => {
  const f = await fixture();
  try {
    await f.call({ type: 'start', tabId: 1 }); await f.call({ type: 'hello' }, f.sender);
    for (const number of [1, 2]) {
      const job = f.call({ type: 'translate', generation: 1, items: [{ id: String(number), text: 'Comment' }] }, f.sender);
      await new Promise(r => setImmediate(r));
      f.native.onMessage.fire({ id: f.messages.at(-1).id, ok: true, items: number === 1 ? [] : [{ id: '2', text: '评论' }],
        failures: number === 1 ? [{ id: '1', code: 'OFFLINE_TARGET_LANGUAGE' }] : [] });
      assert.equal((await job).ok, true);
    }
    const ui = await f.call({ type: 'ui' });
    assert.equal(ui.page.enabled, true); assert.equal(ui.page.count, 1); assert.equal(ui.page.skipped, 1);
    assert.equal(ui.page.error, ''); assert.match(ui.page.warning, /其余内容继续翻译/);
  } finally { f.close(); }
});

test('unapproved pages, subframes and stale documents cannot submit to the native host', async () => {
  const f = await fixture();
  try {
    const request = { type: 'translate', generation: 1, items: [{ id: '1', text: 'Hello' }] };
    assert.equal((await f.call(request, f.sender)).ok, false);
    await f.call({ type: 'start', tabId: 1 });
    assert.equal((await f.call({ type: 'hello' }, f.sender)).enabled, true);
    assert.equal((await f.call(request, { ...f.sender, documentId: 'old' })).ok, false);
    assert.equal((await f.call(request, { ...f.sender, frameId: 1 })).ok, false);
    assert.equal((await f.call(request, { ...f.sender, url: 'https://evil.test/' })).ok, false);
    assert.equal(f.connections, 0);
  } finally { f.close(); }
});

test('same native connection streams results and is reused across subsequent batches', async () => {
  const f = await fixture();
  try {
    await f.call({ type: 'start', tabId: 1 }); await f.call({ type: 'hello' }, f.sender);
    for (let n = 0; n < 2; n++) {
      const result = f.call({ type: 'translate', generation: 2, items: [{ id: '1', text: 'Hello' }] }, f.sender);
      await new Promise(r => setImmediate(r));
      const msg = f.messages.at(-1);
      assert.equal(msg.type, 'translate'); assert.equal(msg.options.model, 'hy-mt2');
      f.native.onMessage.fire({ id: msg.id, type: 'item', item: { id: '1', text: '你好' } });
      f.native.onMessage.fire({ id: msg.id, ok: true, items: [{ id: '1', text: '你好' }] });
      assert.equal((await result).ok, true);
    }
    assert.equal(f.connections, 1);
    assert.equal(f.pageMessages.filter(x => x.msg.type === 'partial').length, 2);
  } finally { f.close(); }
});

test('automatic translation requires permission and stop-all suppresses automatic restarts', async () => {
  const f = await fixture();
  try {
    assert.equal((await f.call({ type: 'site', enabled: true, tabId: 1 })).ok, false);
    f.allowed.add('https://example.test/*');
    await f.call({ type: 'site', enabled: true, tabId: 1 });
    assert.equal(f.registered.length, 1);
    assert.equal((await f.call({ type: 'hello' }, f.sender)).enabled, true);
    await f.call({ type: 'stopAll' });
    assert.equal(f.session.suspended, true);
    assert.equal((await f.call({ type: 'hello' }, f.sender)).enabled, false);
    assert.ok(f.pageMessages.some(x => x.msg.type === 'stop'));
  } finally { f.close(); }
});

test('native settings and commands cannot be injected by page messages', async () => {
  const f = await fixture();
  try {
    assert.equal((await f.call({ type: 'save', options: { model: 'evil' } }, f.sender)).ok, false);
    assert.equal((await f.call({ type: 'unload' }, f.sender)).ok, false);
    assert.equal(f.connections, 0);
    await f.call({ type: 'start', tabId: 1 }); await f.call({ type: 'hello' }, f.sender);
    assert.equal((await f.call({ type: 'translate', items: [{ id: 'a', text: 'x' }] }, f.sender)).ok, false);
  } finally { f.close(); }
});

test('hidden tab cannot start new inference until it explicitly resumes', async () => {
  const f = await fixture();
  try {
    await f.call({ type: 'start', tabId: 1 }); await f.call({ type: 'hello' }, f.sender);
    await f.call({ type: 'pause' }, f.sender);
    const input = { type: 'translate', generation: 3, items: [{ id: '1', text: 'Hello' }] };
    assert.equal((await f.call(input, f.sender)).ok, false);
    assert.equal(f.connections, 0);
    await f.call({ type: 'resume' }, f.sender);
    const task = f.call(input, f.sender);
    await new Promise(r => setImmediate(r));
    const message = f.messages.at(-1);
    f.native.onMessage.fire({ id: message.id, ok: true, items: [{ id: '1', text: '你好' }] });
    assert.equal((await task).ok, true);
  } finally { f.close(); }
});
