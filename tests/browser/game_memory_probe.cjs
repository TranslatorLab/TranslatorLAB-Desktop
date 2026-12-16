// Replays real HY results through the actual content script without starting a
// game, browser, model or network request. Input: translation rows as JSON on stdin.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { createRequire } = require('node:module');

const TARGETS = ['zh-CN', 'zh-TW', 'en', 'ja', 'ru', 'ko', 'de', 'fr', 'es', 'it', 'pt', 'pl', 'cs', 'nl', 'tr', 'vi', 'ms', 'id', 'tl', 'uk'];
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(predicate, label) {
  for (let i = 0; i < 150; i++) { if (predicate()) return; await wait(10); }
  throw new Error(`Timed out waiting for ${label}`);
}
function normalize(row) {
  const sample = row.sample ?? row.Sample ?? {};
  return {
    title: row.title ?? row.Title, engine: row.engine ?? row.Engine,
    target: row.target ?? row.Target, sourceLanguage: row.sourceLanguage ?? row.SourceLanguage ?? 'auto',
    sample: { text: sample.text ?? sample.Text, source: sample.source ?? sample.Source,
      context: sample.context ?? sample.Context, node: sample.node ?? sample.Node, kind: sample.kind ?? sample.Kind },
    translation: row.translation ?? row.Translation, status: row.status ?? row.Status,
    device: row.device ?? row.Device, error: row.error ?? row.Error,
  };
}
function latestHtmlRows(input) {
  const rows = Array.isArray(input) ? input : input.rows;
  if (!Array.isArray(rows)) throw new Error('stdin must contain translation rows as a JSON array');
  const latest = new Map();
  for (const raw of rows) {
    const row = normalize(raw);
    if (row.engine !== 'HTML') continue;
    if (typeof row.title !== 'string' || typeof row.target !== 'string' || typeof row.sample.text !== 'string')
      throw new Error('HTML row is missing title, target or sample.text');
    latest.set(JSON.stringify([row.title, row.target, row.sample.text]), row);
  }
  return [...latest.values()];
}
function fixture(rows, contentSource, JSDOM, hold = false) {
  const dom = new JSDOM('<!doctype html><html><body><div id="passages"></div></body></html>', {
    url: `file:///E:/translator-memory-probe/${encodeURIComponent(rows[0].title)}.html`,
    runScripts: 'outside-only', pretendToBeVisual: true,
  });
  const { window } = dom, { document } = window;
  const values = new Map(rows.map(row => [row.sample.text, row.translation]));
  const options = Object.freeze({ model: 'hy-mt2', device: 'auto', idleSeconds: 60,
    sourceLanguage: rows[0].sourceLanguage, targetLanguage: rows[0].target });
  const requests = [], controls = [], held = [], hello = [];
  const configurationGeneration = 1;
  let listener, returned = 0;
  function passage(texts) {
    const element = document.createElement('section'); element.className = 'passage';
    for (const text of texts) { const p = document.createElement('p'); p.textContent = text; element.append(p); }
    return element;
  }
  document.getElementById('passages').append(passage(rows.map(row => row.sample.text)));
  const story = document.createElement('tw-storydata'); story.hidden = true;
  for (const row of rows) {
    const source = document.createElement('tw-passagedata');
    source.setAttribute('name', row.sample.node || row.sample.context || 'original-source');
    source.textContent = row.sample.text; story.append(source);
  }
  document.body.append(story);
  const hiddenOriginal = story.textContent;
  const realResponse = msg => msg.items.map(item => {
    if (!values.has(item.text)) throw new Error('content script requested a text absent from the real HY data');
    return { id: item.id, text: values.get(item.text) };
  });
  window.chrome = { runtime: { id: 'memory-probe', onMessage: { addListener: fn => listener = fn },
    sendMessage: async msg => {
      if (msg.type === 'hello') { hello.push(options); return { ok: true, enabled: true, options, configurationGeneration }; }
      if (msg.type === 'translate') {
        requests.push(msg);
        if (msg.configurationGeneration !== configurationGeneration) throw new Error('wrong configuration generation');
        const items = realResponse(msg);
        if (hold) return new Promise(resolve => held.push({ msg, items, finish: () => { returned++; resolve({ ok: true, items }); } }));
        returned++;
        return { ok: true, items };
      }
      controls.push(msg); return { ok: true };
    } } };
  const getStyle = window.getComputedStyle.bind(window);
  window.getComputedStyle = element => {
    const style = getStyle(element);
    return { display: style.display, visibility: style.visibility || 'visible', opacity: style.opacity || '1' };
  };
  // Geometry is supplied only to make the sampled passage visible. jsdom does
  // not measure fonts, rasterize glyphs, or execute the game's rendering engine.
  window.HTMLElement.prototype.getBoundingClientRect = () => ({ top: 0, bottom: 25, width: 500, height: 25 });
  window.eval(contentSource);
  const message = msg => listener(msg, { id: 'memory-probe' }, () => {});
  return { window, document, options, hello, requests, controls, held, story, hiddenOriginal, message, get returned() { return returned; },
    visible: () => [...document.querySelectorAll('#passages > .passage p')],
    replaceScene(text) {
      // Recycle the same text node into another passage with the same source.
      // Source-value equality alone must not authorize an old scene's result.
      const existing = [...document.querySelectorAll('#passages > .passage p')].find(node => node.textContent === text);
      const next = passage([]);
      if (existing) next.append(existing);
      else { const p = document.createElement('p'); p.textContent = text; next.append(p); }
      document.getElementById('passages').replaceChildren(next);
      return existing;
    },
    close() { message({ type: 'stop' }); for (const job of held) job.finish(); window.close(); } };
}
async function probeGroup(rows, contentSource, JSDOM) {
  const evidence = {
    title: rows[0].title, target: rows[0].target, sourceLanguage: rows[0].sourceLanguage,
    sampleCount: rows.length, optionsPassed: false, exactDomTranslations: false,
    hiddenStorySourcePreserved: false, hiddenStoryNeverSubmitted: false,
    stopRestoredOriginals: false, latePartialRejected: false, lateFinalRejected: false,
    sameSourceNodeReused: false, nextSceneTranslated: false, nextSceneStopRestored: false, passed: false, error: '',
    samples: rows.map(row => ({ text: row.sample.text, translation: row.translation, source: row.sample.source,
      context: row.sample.context, status: row.status, device: row.device })),
  };
  let active, stale;
  try {
    if (rows.some(row => row.status !== 'returned' || typeof row.translation !== 'string' || !row.translation.length))
      throw new Error('latest real HY row did not return a translation');
    if (rows.some(row => row.sourceLanguage !== rows[0].sourceLanguage)) throw new Error('sample source language differs within one target group');
    active = fixture(rows, contentSource, JSDOM);
    await until(() => active.returned > 0 && active.requests.flatMap(request => Array.from(request.items)).length >= rows.length
      && active.visible().every((node, index) => node.textContent === rows[index].translation), 'exact HY output in the visible passage');
    evidence.exactDomTranslations = active.visible().every((node, index) => node.textContent === rows[index].translation);
    evidence.optionsPassed = active.hello.length > 0 && active.hello.every(options => options.sourceLanguage === rows[0].sourceLanguage
      && options.targetLanguage === rows[0].target && options.model === 'hy-mt2');
    evidence.hiddenStorySourcePreserved = active.story.textContent === active.hiddenOriginal;
    const submitted = active.requests.flatMap(request => Array.from(request.items, item => item.text));
    evidence.hiddenStoryNeverSubmitted = submitted.length === rows.length
      && [...submitted].sort().every((text, index) => text === rows.map(row => row.sample.text).sort()[index]);
    active.message({ type: 'stop' });
    evidence.stopRestoredOriginals = active.visible().every((node, index) => node.textContent === rows[index].sample.text);

    stale = fixture(rows, contentSource, JSDOM, true);
    await until(() => stale.held.length === 1, 'the old passage request');
    const old = stale.held[0], next = rows.at(-1);
    const recycled = stale.replaceScene(next.sample.text);
    evidence.sameSourceNodeReused = !!recycled && stale.visible()[0] === recycled;
    await until(() => stale.controls.some(message => message.type === 'contextChanged'), 'passage generation change');
    for (const item of old.items) stale.message({ type: 'partial', generation: old.msg.generation, item });
    evidence.latePartialRejected = stale.visible()[0].textContent === next.sample.text;
    old.finish();
    await until(() => stale.held.length === 2, 'the new scene request after draining the old response');
    evidence.lateFinalRejected = stale.visible()[0].textContent === next.sample.text
      && stale.held[1].msg.generation > old.msg.generation;
    stale.held[1].finish();
    await wait(0);
    await until(() => stale.visible()[0].textContent === next.translation, 'real HY output in the new scene');
    evidence.nextSceneTranslated = stale.visible()[0].textContent === next.translation;
    evidence.hiddenStorySourcePreserved &&= stale.story.textContent === stale.hiddenOriginal;
    stale.message({ type: 'stop' });
    evidence.nextSceneStopRestored = stale.visible()[0].textContent === next.sample.text;
    evidence.passed = ['optionsPassed', 'exactDomTranslations', 'hiddenStorySourcePreserved', 'hiddenStoryNeverSubmitted',
      'stopRestoredOriginals', 'latePartialRejected', 'lateFinalRejected', 'sameSourceNodeReused', 'nextSceneTranslated', 'nextSceneStopRestored']
      .every(key => evidence[key]);
    if (!evidence.passed) evidence.error = 'One or more DOM ownership checks failed';
  } catch (error) { evidence.error = error.message; }
  finally { active?.close(); stale?.close(); }
  return evidence;
}
async function run(input) {
  if (!process.env.EDGE_TEST_DEPS) throw new Error('EDGE_TEST_DEPS must point to the existing jsdom dependency package');
  const { JSDOM } = createRequire(path.join(process.env.EDGE_TEST_DEPS, 'package.json'))('jsdom');
  const contentPath = path.resolve(__dirname, '../../browser/edge/content.js');
  const contentSource = fs.readFileSync(contentPath, 'utf8');
  const rows = latestHtmlRows(input), groups = new Map();
  for (const row of rows) {
    const key = JSON.stringify([row.title, row.target]);
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(row);
  }
  const titles = [...new Set(rows.map(row => row.title))].sort();
  const coverage = titles.map(title => ({ title, targets: [...new Set(rows.filter(row => row.title === title).map(row => row.target))],
    missingTargets: TARGETS.filter(target => !rows.some(row => row.title === title && row.target === target)) }));
  const checks = [];
  for (const group of groups.values()) checks.push(await probeGroup(group, contentSource, JSDOM));
  const coverageComplete = titles.length === 3 && coverage.every(game => game.missingTargets.length === 0 && game.targets.length === 20);
  return { mode: 'real-HY-results-in-memory-DOM', gameStarted: false, modelStartedByProbe: false,
    browserInstalledOrOpened: false, screenshotsTaken: false, inputRowCount: Array.isArray(input) ? input.length : input.rows.length,
    latestHtmlSampleRows: rows.length, gameCount: titles.length, targetCount: TARGETS.length,
    groupCount: checks.length, passedGroups: checks.filter(check => check.passed).length,
    contentScript: contentPath, contentSha256: crypto.createHash('sha256').update(contentSource).digest('hex'),
    coverageComplete, passed: coverageComplete && checks.every(check => check.passed), coverage, checks,
    scope: 'Actual content.js ownership and text DOM behavior using sampled real game text and real HY results. Geometry is supplied; game rendering, browser permissions and font rasterization are not exercised.' };
}
module.exports = { latestHtmlRows, run };
if (require.main === module) {
  (async () => {
    try {
      const input = JSON.parse(fs.readFileSync(0, 'utf8').replace(/^\uFEFF/u, ''));
      const evidence = await run(input);
      process.stdout.write(JSON.stringify(evidence, null, 2) + '\n');
      process.exitCode = evidence.passed ? 0 : 1;
    } catch (error) {
      process.stdout.write(JSON.stringify({ passed: false, error: error.message, gameStarted: false, modelStartedByProbe: false }) + '\n');
      process.exitCode = 1;
    }
  })();
}
