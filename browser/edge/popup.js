import { LANGUAGES } from './policy.js';
const $ = id => document.getElementById(id);
const languageLabel = code => code === 'auto' ? '自动识别' : LANGUAGES.find(language => language.code === code)?.label || code;
for (const language of [{ code: 'auto', label: '自动识别' }, ...LANGUAGES])
  $('source-language').add(new Option(language.label, language.code));
for (const language of LANGUAGES.filter(language => language.target))
  $('target-language').add(new Option(language.label, language.code));
let ui = null, loadedOptions = false, refreshing = false, operating = false;
const errorText = error => /[\u3400-\u9fff]/.test(error.message || '') ? error.message : '浏览器未能完成操作，请检查扩展权限后重试。';
async function call(type, data = {}) {
  const result = await chrome.runtime.sendMessage({ type, ...data });
  if (!result?.ok) throw new Error(result?.error || '操作未完成，请重试。');
  return result;
}
async function refresh() {
  if (refreshing) return;
  refreshing = true;
  try {
    ui = await call('ui');
    const s = ui.status;
    $('state').textContent = { disconnected: '本机服务未连接', unloaded: '模型未加载 · 不占模型显存', loading: '正在加载模型', translating: '正在翻译', idle: '模型已就绪 · 空闲驻留', unloading: '正在停止并释放模型', error: '模型运行失败' }[s.state] || '状态未知';
    $('dot').className = ['loading', 'translating', 'idle'].includes(s.state) ? 'active' : '';
    $('detail').textContent = s.state === 'idle' ? `${s.device || '本地模型'} · ${s.idleSecondsRemaining} 秒后释放`
      : (s.device ? `${s.device} · ` : '') + (ui.page?.count ? `本页已完成 ${ui.page.count} 个文本片段` : '首次翻译时才加载模型');
    $('site').textContent = ui.target?.label || '此页面不支持翻译';
    $('site').title = ui.origin || '';
    $('automatic-label').textContent = ui.target?.local ? '此本地游戏自动翻译' : '此网站自动翻译';
    $('file-access').hidden = !ui.target?.local || ui.fileAccessAllowed;
    $('automatic').checked = ui.sites.includes(ui.origin);
    $('language-pair').textContent = `HY-MT2 / ${languageLabel(ui.options.sourceLanguage)} → ${languageLabel(ui.options.targetLanguage)}`;
    $('start').disabled = $('automatic').disabled = operating || !ui.origin || (ui.target?.local && !ui.fileAccessAllowed);
    if (!loadedOptions) {
      $('model').value = ui.options.model; $('device').value = ui.options.device;
      $('idle').value = String(ui.options.idleSeconds); loadedOptions = true;
      $('source-language').value = ui.options.sourceLanguage; $('target-language').value = ui.options.targetLanguage;
    }
    $('error').textContent = ui.page?.error || s.error || ui.page?.warning || '';
  } catch (e) { $('error').textContent = errorText(e); }
  finally { refreshing = false; }
}
async function action(type, data) {
  if (operating) return;
  operating = true;
  document.querySelectorAll('button').forEach(button => { button.disabled = true; });
  $('error').textContent = '';
  try { await call(type, data); await refresh(); }
  catch (e) { $('error').textContent = errorText(e); }
  finally {
    operating = false;
    document.querySelectorAll('button').forEach(button => { button.disabled = false; });
    $('start').disabled = $('automatic').disabled = !ui?.origin || (ui.target?.local && !ui.fileAccessAllowed);
  }
}
$('start').onclick = async () => {
  try {
    if (ui.target?.local && !await chrome.permissions.request({ origins: [ui.target.permission] })) return;
    await action('start', { tabId: ui.tabId });
  } catch (e) { $('error').textContent = errorText(e); }
};
$('restore').onclick = () => action('stopPage', { tabId: ui.tabId });
$('release').onclick = () => action('stopAll');
$('save').onclick = () => action('save', { options: { model: $('model').value, device: $('device').value,
  idleSeconds: Number($('idle').value), sourceLanguage: $('source-language').value, targetLanguage: $('target-language').value } });
$('check').onclick = () => action('check');
$('automatic').onchange = async () => {
  const enabled = $('automatic').checked;
  try {
    // Request directly inside the click handler to retain the browser's user gesture.
    if (enabled && !await chrome.permissions.request({ origins: [ui.target.permission] })) {
      $('automatic').checked = false; return;
    }
    await action('site', { tabId: ui.tabId, enabled });
    // File permission is shared by multiple individually opted-in games;
    // disabling one game must not revoke permission for all the others.
    if (!enabled && !ui.target.local) await chrome.permissions.remove({ origins: [ui.target.permission] });
  } catch (e) { $('error').textContent = errorText(e); }
};
void refresh();
setInterval(refresh, 1000);
