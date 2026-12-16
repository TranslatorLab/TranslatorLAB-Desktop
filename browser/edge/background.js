import { DEFAULTS, options, originOf, targetFor, FILE_ACCESS_HELP, validItems, mayTranslate } from './policy.js';

const HOST = 'com.encn_translator.local';
let port = null;
let status = { state: 'disconnected', pending: 0 };
let suspended = false;
let registrationQueue = Promise.resolve();
let settingsQueue = Promise.resolve(), configurationGeneration = 0;
function settingsAction(action) {
  const task = settingsQueue.then(action, action);
  settingsQueue = task.catch(() => {});
  return task;
}
const tabs = new Map();
const pending = new Map();
const ready = chrome.storage.session.get(['suspended', 'configurationGeneration']).then(v => {
  suspended = !!v.suspended;
  configurationGeneration = Number.isSafeInteger(v.configurationGeneration) && v.configurationGeneration >= 0
    ? v.configurationGeneration : 0;
});
const fileAccess = () => chrome.extension.isAllowedFileSchemeAccess();
const targetPermitted = async target => !!target && (!target.local || await fileAccess())
  && await chrome.permissions.contains({ origins: [target.permission] });
const sendTab = (tabId, message, documentId) => chrome.tabs.sendMessage(tabId, message,
  documentId ? { documentId } : { frameId: 0 }).catch(() => null);

function updateStatus(next) {
  status = next;
  const text = { disconnected: '', unloaded: '停', loading: '载', translating: '译', idle: '闲', unloading: '退', error: '!' }[next.state] ?? '';
  void chrome.action.setBadgeText({ text });
  void chrome.action.setBadgeBackgroundColor({ color: next.state === 'error' ? '#b84635' : '#26765b' });
}
function disconnect(current, error) {
  if (port !== current) return;
  port = null;
  updateStatus({ state: 'disconnected', pending: 0, error });
  for (const job of pending.values()) { clearTimeout(job.timeout); job.reject(new Error(error || '本机服务已停止。')); }
  pending.clear();
}
function connect() {
  if (port) return port;
  const current = chrome.runtime.connectNative(HOST);
  port = current;
  current.onMessage.addListener(msg => {
    if (msg.type === 'status') { updateStatus(msg.status); return; }
    const job = pending.get(msg.id);
    if (!job) return;
    if (msg.type === 'item') { job.partial?.(msg.item); return; }
    clearTimeout(job.timeout);
    pending.delete(msg.id);
    if (msg.status) updateStatus(msg.status);
    if (msg.ok) job.resolve(msg);
    else job.reject(new Error(msg.error || '本地翻译失败。'));
  });
  current.onDisconnect.addListener(() => {
    const reason = chrome.runtime.lastError?.message;
    disconnect(current, reason
      ? '本机服务未连接。请先运行扩展目录中的安装脚本；若已安装，请检查模型目录是否仍存在。' : '');
  });
  return current;
}
function request(type, fields = {}, partial = null) {
  const id = crypto.randomUUID();
  const promise = new Promise((resolve, reject) => {
    try {
      const native = connect();
      const timeout = setTimeout(() => {
        disconnect(native, '本地模型响应超时，已断开浏览器翻译服务。请停止后重试。');
        native.disconnect();
      }, 150000);
      pending.set(id, { resolve, reject, timeout, partial });
      native.postMessage({ type, id, ...fields });
    } catch (error) { clearTimeout(pending.get(id)?.timeout); pending.delete(id); reject(error); }
  });
  return { id, promise };
}
function cancelTab(tabId) {
  const state = tabs.get(tabId);
  if (state?.requestId && port) void request('cancel', { requestId: state.requestId }).promise.catch(() => {});
  if (state) { state.enabled = false; state.error = ''; }
}
async function preferences() {
  const stored = await chrome.storage.local.get(['options', 'sites']);
  return { options: options(stored.options || DEFAULTS), sites: Array.isArray(stored.sites) ? stored.sites : [] };
}
async function stopAll() {
  suspended = true;
  await chrome.storage.session.set({ suspended: true, configurationGeneration });
  const restore = [];
  for (const [tabId, state] of tabs) {
    cancelTab(tabId);
    restore.push(sendTab(tabId, { type: 'stop' }, state.documentId));
  }
  await Promise.all(restore);
  if (port) await request('unload').promise;
  else updateStatus({ state: 'unloaded', pending: 0 });
}
function start(tabId) { return settingsAction(() => startNow(tabId)); }
async function startNow(tabId) {
  const tab = await chrome.tabs.get(tabId);
  const target = targetFor(tab.url);
  if (!target) throw new Error('此页面无法注入扩展，请在普通网页或本地 HTML 游戏上使用。');
  if (target.local && !await fileAccess()) throw new Error(FILE_ACCESS_HELP);
  if (target.local && !await targetPermitted(target)) throw new Error('请点击“翻译此页”并授予本地文件访问权限。');
  const origin = target.key;
  cancelTab(tabId);
  suspended = false;
  await chrome.storage.session.set({ suspended: false, configurationGeneration });
  // The temporary grant from clicking the toolbar action applies only to this page.
  tabs.set(tabId, { enabled: true, origin, documentId: null, count: 0, error: '' });
  await chrome.scripting.executeScript({ target: { tabId, frameIds: [0] }, files: ['content.js'] });
  await sendTab(tabId, { type: 'start', options: (await preferences()).options });
}
async function syncSites() {
  const { sites } = await preferences();
  const registered = await chrome.scripting.getRegisteredContentScripts();
  if (registered.length) await chrome.scripting.unregisterContentScripts({ ids: registered.map(x => x.id) });
  const scripts = [];
  for (const [index, site] of sites.entries()) {
    const target = targetFor(site);
    if (target?.key === site && await targetPermitted(target))
      scripts.push({ id: `site-${index}`, matches: [target.pattern], js: ['content.js'], runAt: 'document_idle', persistAcrossSessions: true });
  }
  if (scripts.length) await chrome.scripting.registerContentScripts(scripts);
}
function registerSavedSites() {
  // Permission events and popup changes can overlap. Read the saved scopes
  // when each synchronization starts, and never unregister concurrently.
  const task = registrationQueue.then(syncSites, syncSites);
  registrationQueue = task.catch(() => {});
  return task;
}

async function handle(message, sender) {
  await ready;
  if (!message || typeof message.type !== 'string') return { ok: false };
  if (sender.tab) {
    const tabId = sender.tab.id;
    const target = targetFor(sender.url);
    if (sender.frameId !== 0 || !sender.documentId || !target) return { ok: false };
    if (target.local && !await targetPermitted(target)) {
      cancelTab(tabId);
      return { ok: false, error: !await fileAccess() ? FILE_ACCESS_HELP : '本地文件访问权限已关闭，请重新点击“翻译此页”。' };
    }
    if (message.type === 'hello') {
      const prefs = await preferences();
      let state = tabs.get(tabId);
      const origin = originOf(sender.url);
      const manual = state?.enabled && state.origin === origin && (!state.documentId || state.documentId === sender.documentId);
      const automatic = prefs.sites.includes(origin) && await targetPermitted(target);
      const enabled = !suspended && (manual || automatic);
      if (!state || state.documentId !== sender.documentId) {
        cancelTab(tabId);
        state = { enabled, origin, documentId: sender.documentId, count: 0, error: '', paused: false };
        tabs.set(tabId, state);
      } else state.enabled = enabled;
      state.configurationGeneration = configurationGeneration;
      return { ok: true, enabled, options: prefs.options, configurationGeneration };
    }
    const state = tabs.get(tabId);
    if (!mayTranslate(sender, state, suspended)) return { ok: false, error: '此页翻译已停止。' };
    if (message.type === 'pause') {
      state.paused = true;
      if (state.requestId && port) void request('cancel', { requestId: state.requestId }).promise.catch(() => {});
      return { ok: true };
    }
    if (message.type === 'resume') { state.paused = false; return { ok: true }; }
    if (message.type === 'contextChanged') {
      // SugarCube can replace a passage without navigating the tab. Cancel
      // the outgoing text batch while keeping this document's authorization.
      state.cancelledRequestId = state.requestId;
      if (state.requestId && port) void request('cancel', { requestId: state.requestId }).promise.catch(() => {});
      return { ok: true };
    }
    if (message.type === 'translate') {
      if ((message.configurationGeneration ?? 0) !== configurationGeneration
          || state.configurationGeneration !== configurationGeneration)
        return { ok: false, error: '语言设置已更改，请重新开始此页翻译。' };
      if (!validItems(message.items) || state.requestId) throw new Error('网页文本批次无效或仍在处理中。');
      // Page scripts never select native commands, paths, URLs or model settings.
      const config = (await preferences()).options;
      if (!state.enabled || suspended || state.paused || tabs.get(tabId) !== state
          || state.configurationGeneration !== configurationGeneration)
        return { ok: false, error: '此页翻译已暂停。' };
      const batch = request('translate', { items: message.items.map(i => ({ id: i.id, text: i.text,
        ...(i.context ? { context: i.context } : {}) })), options: config }, item => {
        if (tabs.get(tabId) === state && state.enabled && !suspended && state.cancelledRequestId !== state.requestId
            && state.configurationGeneration === configurationGeneration)
          void sendTab(tabId, { type: 'partial', generation: message.generation, item }, sender.documentId);
      });
      state.requestId = batch.id;
      try {
        const result = await batch.promise;
        if (tabs.get(tabId) !== state || !state.enabled || suspended
            || state.configurationGeneration !== configurationGeneration) return { ok: false, error: '此页翻译已停止。' };
        if (state.cancelledRequestId === batch.id) return { ok: false, cancelled: true };
        state.count += result.items.length;
        state.skipped = (state.skipped || 0) + (result.failures?.length || 0);
        state.warning = state.skipped ? `本页有 ${state.skipped} 个片段保留原文，其余内容继续翻译。` : '';
        state.error = '';
        return { ok: true, items: result.items, failures: result.failures || [] };
      } catch (error) {
        if (state.cancelledRequestId === batch.id) { state.error = ''; return { ok: false, cancelled: true }; }
        state.error = state.enabled && !state.paused && !suspended ? error.message : ''; throw error;
      }
      finally { if (state.requestId === batch.id) state.requestId = null; }
    }
    return { ok: false };
  }
  if (sender.id !== chrome.runtime.id || sender.url !== chrome.runtime.getURL('popup.html')) return { ok: false };
  switch (message.type) {
    case 'ui': {
      const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
      const prefs = await preferences();
      // Polling UI may query a running host, but cannot start a model or renew its idle timer.
      if (port) await request('status').promise;
      const target = targetFor(tab?.url);
      return { ok: true, status, suspended, tabId: tab?.id, origin: target?.key, target,
        fileAccessAllowed: await fileAccess(), page: tabs.get(tab?.id), ...prefs };
    }
    case 'check': return { ok: true, ...(await request('status').promise) };
    case 'start': await start(message.tabId); return { ok: true };
    case 'stopPage': {
      cancelTab(message.tabId);
      await sendTab(message.tabId, { type: 'stop' }, tabs.get(message.tabId)?.documentId);
      return { ok: true };
    }
    case 'stopAll': await stopAll(); return { ok: true };
    case 'save': return settingsAction(async () => {
      const next = options(message.options);
      if (next.sourceLanguage === next.targetLanguage) throw new Error('请选择不同的来源和目标语言。');
      configurationGeneration++;
      await stopAll();
      await chrome.storage.local.set({ options: next });
      return { ok: true };
    });
    case 'site': {
      const tab = await chrome.tabs.get(message.tabId);
      const target = targetFor(tab.url);
      if (!target) throw new Error('此页面不支持自动翻译。');
      const origin = target.key;
      const prefs = await preferences();
      const sites = prefs.sites.filter(x => x !== origin);
      if (message.enabled) {
        if (target.local && !await fileAccess()) throw new Error(FILE_ACCESS_HELP);
        if (!await targetPermitted(target)) throw new Error('尚未授予当前页面的访问权限。');
        sites.push(origin);
      }
      if (sites.length > 100) throw new Error('自动翻译的网站和本地游戏合计最多保存 100 个。');
      await chrome.storage.local.set({ sites });
      try { await registerSavedSites(); }
      catch (error) {
        await chrome.storage.local.set({ sites: prefs.sites });
        await registerSavedSites().catch(() => {});
        throw error;
      }
      if (message.enabled) await start(message.tabId);
      else { cancelTab(message.tabId); await sendTab(message.tabId, { type: 'stop' }); }
      return { ok: true };
    }
    default: return { ok: false };
  }
}
chrome.runtime.onMessage.addListener((message, sender, reply) => {
  handle(message, sender).then(reply, error => reply({ ok: false, error: /[\u3400-\u9fff]/.test(error.message || '')
    ? error.message : '浏览器未能完成操作，请检查当前网站的扩展权限，或在普通网页重试。' }));
  return true;
});
chrome.tabs.onRemoved.addListener(tabId => { cancelTab(tabId); tabs.delete(tabId); });
chrome.tabs.onUpdated.addListener((tabId, change) => {
  // Reload/navigation cancels the old document; SPA URL changes keep the same DOM.
  if (change.status === 'loading') { cancelTab(tabId); tabs.delete(tabId); }
});
chrome.permissions.onRemoved.addListener(() => {
  void preferences().then(async prefs => {
    await registerSavedSites();
    for (const [tabId, state] of tabs) if ((prefs.sites.includes(state.origin) || targetFor(state.origin)?.local)
      && !await targetPermitted(targetFor(state.origin))) {
      cancelTab(tabId); await sendTab(tabId, { type: 'stop' }, state.documentId);
    }
  }).catch(() => {});
});
// Permission changes may restore file access after a saved game's registration
// was skipped. Only rebuild registrations for scopes already opted into.
chrome.permissions.onAdded.addListener(() => { void registerSavedSites().catch(() => {}); });
chrome.runtime.onStartup.addListener(() => { void registerSavedSites().catch(() => {}); });
void registerSavedSites().catch(() => {});
