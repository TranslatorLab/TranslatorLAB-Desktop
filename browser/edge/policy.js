// Keep codes and target availability aligned with the native HY language catalog.
export const LANGUAGES = Object.freeze([
  ['zh-CN', '简体中文'], ['zh-TW', '繁体中文'], ['en', '英语'], ['ja', '日语'], ['ru', '俄语'],
  ['ko', '韩语'], ['de', '德语'], ['fr', '法语'], ['es', '西班牙语'], ['it', '意大利语'],
  ['pt', '葡萄牙语'], ['pl', '波兰语'], ['cs', '捷克语'], ['nl', '荷兰语'], ['tr', '土耳其语'],
  ['vi', '越南语'], ['ms', '马来语'], ['id', '印尼语'], ['tl', '菲律宾语'], ['uk', '乌克兰语'],
  ['ar', '阿拉伯语'], ['th', '泰语'], ['hi', '印地语'], ['km', '高棉语'], ['my', '缅甸语'],
  ['fa', '波斯语'], ['gu', '古吉拉特语'], ['ur', '乌尔都语'], ['te', '泰卢固语'], ['mr', '马拉地语'],
  ['he', '希伯来语'], ['bn', '孟加拉语'], ['ta', '泰米尔语'], ['bo', '藏语'], ['kk', '哈萨克语'],
  ['mn', '蒙古语'], ['ug', '维吾尔语'], ['yue', '粤语'],
].map(([code, label], index) => Object.freeze({ code, label, target: index < 20 })));
export function normalizeLanguage(code, allowAuto = false) {
  if (typeof code !== 'string') return null;
  const value = code.trim().replaceAll('_', '-').toLowerCase();
  if (allowAuto && value === 'auto') return 'auto';
  if (['zh', 'zh-cn', 'zh-hans', 'zh-sg'].includes(value)) return 'zh-CN';
  if (['zh-tw', 'zh-hk', 'zh-mo', 'zh-hant'].includes(value)) return 'zh-TW';
  const root = value.split('-')[0] === 'fil' ? 'tl' : value.split('-')[0];
  return LANGUAGES.find(language => language.code === root)?.code ?? null;
}
export const DEFAULTS = Object.freeze({ model: 'hy-mt2', device: 'auto', idleSeconds: 60,
  sourceLanguage: 'auto', targetLanguage: 'zh-CN' });
export function options(value = {}) {
  const target = normalizeLanguage(value.targetLanguage);
  return {
    model: 'hy-mt2',
    device: ['auto', 'cuda', 'cpu'].includes(value.device) ? value.device : 'auto',
    idleSeconds: [30, 60, 120, 300].includes(Number(value.idleSeconds)) ? Number(value.idleSeconds) : 60,
    sourceLanguage: normalizeLanguage(value.sourceLanguage, true) ?? DEFAULTS.sourceLanguage,
    targetLanguage: LANGUAGES.some(language => language.code === target && language.target) ? target : DEFAULTS.targetLanguage,
  };
}
export const FILE_ACCESS_HELP = '请在 Edge 扩展详情中开启“允许访问文件 URL”，再刷新这个本地游戏页面。';
export function targetFor(url) {
  try {
    const u = new URL(url);
    if (['https:', 'http:'].includes(u.protocol))
      return { key: u.origin, label: u.origin, local: false, permission: `${u.origin}/*`, pattern: `${u.origin}/*` };
    if (u.protocol !== 'file:' || u.hostname || !/\.(?:html?|xhtml)$/i.test(u.pathname)) return null;
    // file: origins are all "null". Bind authorization to one HTML path, not
    // that shared opaque origin, a directory, or every local file.
    u.hash = ''; u.search = '';
    u.pathname = u.pathname.replace(/^\/([a-z]):/i, (_, drive) => `/${drive.toUpperCase()}:`);
    const key = u.href.replace(/%[0-9a-f]{2}/gi, value => value.toUpperCase());
    const name = decodeURIComponent(u.pathname.split('/').at(-1));
    return { key, label: `本地游戏 · ${name}`, local: true, permission: 'file:///*', pattern: key };
  } catch { return null; }
}
export function originOf(url) { return targetFor(url)?.key ?? null; }
export function validItems(items) {
  return Array.isArray(items) && items.length > 0 && items.length <= 16
    && new Set(items.map(i => i?.id)).size === items.length
    && items.every(i => i && typeof i.id === 'string' && /^[0-9]+$/.test(i.id) && i.id.length <= 20
      && typeof i.text === 'string' && i.text.trim().length > 0 && i.text.length <= 4000 && !i.text.includes('\0')
      && (i.context === undefined || validContext(i.context)))
    && items.reduce((sum, i) => sum + i.text.length, 0) <= 12000
    && JSON.stringify(items).length * 3 <= 240000;
}
export function validContext(context) {
  if (!context || typeof context !== 'object' || Array.isArray(context)) return false;
  const limits = { title: 256, page: 12000, block: 4000, before: 2000, after: 2000 };
  const fields = [...Object.keys(limits), 'scope', 'kind'];
  return Object.keys(context).length === fields.length && fields.every(field => Object.hasOwn(context, field))
    && Object.entries(limits).every(([field, limit]) => typeof context[field] === 'string'
      && context[field].length <= limit && !/[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F]/.test(context[field]))
    && ['game', 'article', 'comment', 'page'].includes(context.scope)
    && ['prose', 'dialogue', 'choice', 'ui', 'name'].includes(context.kind);
}
export function mayTranslate(sender, state, suspended) {
  return !suspended && sender.frameId === 0 && typeof sender.documentId === 'string'
    && !!state?.enabled && state.documentId === sender.documentId && state.origin === originOf(sender.url);
}
