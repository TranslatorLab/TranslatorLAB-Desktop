const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { createRequire } = require('node:module');
const dependencyRequire = createRequire(path.join(process.env.EDGE_TEST_DEPS, 'package.json'));
const { JSDOM } = dependencyRequire('jsdom');
const source = fs.readFileSync(path.join(__dirname, '../../browser/edge/content.js'), 'utf8');
const wait = ms => new Promise(r => setTimeout(r, ms));
async function until(predicate) {
  for (let n = 0; n < 100; n++) { if (predicate()) return; await wait(20); }
  assert.fail('condition not reached');
}
function fixture(html, translate = items => items.map(i => ({ id: i.id, text: `中文:${i.text}` })), url = 'https://example.test/page') {
  const dom = new JSDOM(html, { url, runScripts: 'outside-only', pretendToBeVisual: true });
  const { window } = dom;
  let listener, hidden = false;
  const batches = [], control = [];
  window.chrome = { runtime: { id: 'test-extension', onMessage: { addListener: fn => { listener = fn; } },
    sendMessage: async msg => {
      if (msg.type === 'hello') return { enabled: true, options: { model: 'hy-mt2' } };
      if (msg.type === 'translate') {
        batches.push(msg); const result = await translate(msg.items);
        return Array.isArray(result) ? { ok: true, items: result } : result;
      }
      control.push(msg); return { ok: true };
    },
  } };
  const originalStyle = window.getComputedStyle.bind(window);
  window.getComputedStyle = element => {
    const style = originalStyle(element);
    return { display: style.display, visibility: style.visibility || 'visible', opacity: style.opacity || '1' };
  };
  window.HTMLElement.prototype.getBoundingClientRect = function() {
    const top = Number(this.dataset.top || 0);
    return { top, bottom: top + 25, width: 400, height: 25 };
  };
  Object.defineProperty(window.document, 'hidden', { get: () => hidden });
  window.eval(source);
  return {
    window, document: window.document, batches, control,
    message: msg => listener(msg, { id: 'test-extension' }, () => {}),
    hide(value) { hidden = value; window.document.dispatchEvent(new window.Event('visibilitychange')); },
    close() { listener({ type: 'stop' }, { id: 'test-extension' }, () => {}); dom.window.close(); },
  };
}

test('translates visible text, including Cyrillic; preserves editable, code, hidden and Chinese text', async () => {
  const f = fixture('<p id="english">How are you?</p><p id="russian">Тренировать ловкость</p><p id="chinese">你好</p><pre>Code stays English</pre><textarea>My private draft</textarea><div contenteditable="true">Do not touch</div><div hidden>Invisible words</div><span translate="no">Original name</span>');
  try {
    await until(() => f.document.getElementById('russian').textContent.startsWith('中文:'));
    assert.equal(f.batches.flatMap(x => x.items).length, 2);
    assert.equal(f.document.querySelector('pre').textContent, 'Code stays English');
    assert.equal(f.document.querySelector('textarea').value, 'My private draft');
    assert.equal(f.document.getElementById('chinese').textContent, '你好');
  } finally { f.close(); }
});

test('model output is plain text, never interpreted as executable HTML', async () => {
  const f = fixture('<p>Hello</p>', items => items.map(i => ({ id: i.id, text: '<img src=x onerror="alert(1)">中文' })));
  try {
    await until(() => f.document.querySelector('p').textContent.startsWith('<img'));
    assert.equal(f.document.querySelector('img'), null);
  } finally { f.close(); }
});

test('stop restores only translator-owned values and preserves subsequent site changes', async () => {
  const f = fixture('<p id="a">First sentence</p><p id="b">Second sentence</p>');
  try {
    await until(() => f.document.getElementById('b').textContent.startsWith('中文:'));
    f.document.getElementById('b').firstChild.nodeValue = 'Website updated this';
    f.message({ type: 'stop' });
    assert.equal(f.document.getElementById('a').textContent, 'First sentence');
    assert.equal(f.document.getElementById('b').textContent, 'Website updated this');
    await wait(80); assert.equal(f.batches.length, 1);
  } finally { f.close(); }
});

test('late inference cannot overwrite a new SPA value or a stopped page', async () => {
  let complete;
  const f = fixture('<p>Hello</p>', items => new Promise(resolve => { complete = () => resolve(items.map(i => ({ id: i.id, text: '旧译文' }))); }));
  try {
    await until(() => complete);
    f.document.querySelector('p').firstChild.nodeValue = 'New current page text';
    f.message({ type: 'stop' }); complete();
    await wait(100);
    assert.equal(f.document.querySelector('p').textContent, 'New current page text');
  } finally { f.close(); }
});

test('dynamic insertion and scrolling replenish the visible translation window', async () => {
  const f = fixture('<p>Initial sentence</p><p id="far" data-top="9000">Far away text</p>');
  try {
    await until(() => f.batches.length === 1);
    f.document.body.insertAdjacentHTML('beforeend', '<p id="new">Dynamically added</p>');
    await until(() => f.document.getElementById('new').textContent.startsWith('中文:'));
    assert.equal(f.document.getElementById('far').textContent, 'Far away text');
    f.document.getElementById('far').dataset.top = '100';
    f.window.dispatchEvent(new f.window.Event('scroll'));
    await until(() => f.document.getElementById('far').textContent.startsWith('中文:'));
  } finally { f.close(); }
});

test('background tab sends cancellation and does not accept the old response', async () => {
  let finish;
  const f = fixture('<p>Hello</p>', items => new Promise(resolve => { finish = () => resolve(items.map(i => ({ id: i.id, text: '中文' }))); }));
  try {
    await until(() => finish); f.hide(true); finish();
    await wait(80);
    assert.equal(f.document.querySelector('p').textContent, 'Hello');
    assert.equal(f.control.at(-1).type, 'pause');
    assert.equal(f.batches.length, 1);
  } finally { f.close(); }
});

test('model error stops retries instead of repeatedly loading or spamming the host', async () => {
  const f = fixture('<p>Hello</p>', () => { throw new Error('GPU unavailable'); });
  try {
    await until(() => f.batches.length === 1);
    f.document.body.appendChild(f.document.createTextNode('Another new sentence'));
    await wait(200); assert.equal(f.batches.length, 1);
    assert.equal(f.document.querySelector('p').textContent, 'Hello');
  } finally { f.close(); }
});

test('completed text is not submitted again after own mutations', async () => {
  const f = fixture('<p>Hello</p>');
  try {
    await until(() => f.document.querySelector('p').textContent.startsWith('中文:'));
    for (let i = 0; i < 5; i++) f.window.dispatchEvent(new f.window.Event('scroll'));
    await wait(300); assert.equal(f.batches.length, 1);
  } finally { f.close(); }
});

test('local SugarCube translates rendered choices only and preserves source macros and link actions', async () => {
  const sourceText = '::Secret passage <<set $money += 1>> [[Open the gate->Scene2]]';
  const f = fixture(`<tw-storydata><tw-passagedata>${sourceText.replaceAll('<', '&lt;')}</tw-passagedata></tw-storydata>
    <div id="passages"><div class="passage"><p>How are you?</p><a id="choice" data-passage="Scene2" href="#">Open the gate</a></div></div>`, undefined, 'file:///E:/Games/Secret%20Taboo.html');
  try {
    let clicked = 0; const link = f.document.getElementById('choice'); link.addEventListener('click', () => clicked++);
    await until(() => link.textContent === '中文:Open the gate');
    assert.equal(f.document.querySelector('tw-passagedata').textContent, sourceText);
    assert.equal(link.getAttribute('data-passage'), 'Scene2'); link.click(); assert.equal(clicked, 1);
    assert.equal(f.batches.flatMap(x => x.items).length, 2);
    f.message({ type: 'stop' }); assert.equal(link.textContent, 'Open the gate');
  } finally { f.close(); }
});

test('changing passages rejects old results and resumes with the current passage', async () => {
  let finish;
  const f = fixture('<div id="passages"><div class="passage">Old passage</div></div>', items => {
    if (!finish) return new Promise(resolve => { finish = () => resolve(items.map(i => ({ id: i.id, text: '过期文本' }))); });
    return items.map(i => ({ id: i.id, text: '当前剧情' }));
  });
  try {
    await until(() => finish);
    const old = f.document.querySelector('.passage'); old.classList.add('passage-out');
    f.document.getElementById('passages').insertAdjacentHTML('beforeend', '<div class="passage" id="new">Current passage</div>');
    await until(() => f.control.some(x => x.type === 'contextChanged'));
    finish();
    await until(() => f.document.getElementById('new').textContent === '当前剧情');
    assert.equal(old.textContent, 'Old passage'); assert.equal(f.batches.length, 2);
  } finally { f.close(); }
});

test('text revealed by a parent opacity transition becomes eligible after transitionend', async () => {
  const f = fixture('<div id="panel" style="opacity:0"><p>Revealed text</p></div>');
  try {
    await wait(100); assert.equal(f.batches.length, 0);
    f.document.getElementById('panel').style.opacity = '1';
    f.document.getElementById('panel').dispatchEvent(new f.window.Event('transitionend', { bubbles: true }));
    await until(() => f.document.querySelector('p').textContent === '中文:Revealed text');
  } finally { f.close(); }
});

test('expanded comments restored to the same original reuse their translation', async () => {
  const f = fixture('<p id="comment">This is my comment.</p>');
  try {
    const comment = f.document.getElementById('comment');
    await until(() => comment.textContent === '中文:This is my comment.');
    comment.firstChild.nodeValue = 'This is my comment.';
    await until(() => comment.textContent === '中文:This is my comment.');
    // Also handle frameworks replacing the node during expansion.
    comment.textContent = 'This is my comment.';
    await until(() => comment.textContent === '中文:This is my comment.');
    assert.equal(f.batches.length, 1);
  } finally { f.close(); }
});

test('expanding a changed comment and nested scroll reveals fresh replies', async () => {
  const f = fixture('<div id="scroll"><p id="comment">Short preview.</p><div id="replies" aria-hidden="true">First reply.</div><p id="below" data-top="9000">Second reply.</p></div>');
  try {
    const comment = f.document.getElementById('comment');
    await until(() => comment.textContent.startsWith('中文:'));
    comment.textContent = 'Short preview. Now the rest of the longer comment.';
    f.document.getElementById('replies').setAttribute('aria-hidden', 'false');
    await until(() => comment.textContent.includes('中文:Short preview. Now'));
    await until(() => f.document.getElementById('replies').textContent.startsWith('中文:'));
    f.document.getElementById('below').dataset.top = '0';
    f.document.getElementById('scroll').dispatchEvent(new f.window.Event('scroll'));
    await until(() => f.document.getElementById('below').textContent.startsWith('中文:'));
  } finally { f.close(); }
});

test('long comments are completely split and reassembled without altering links or line breaks', async () => {
  const original = ('This is a long comment about the scenery.\n').repeat(150) + 'THE END';
  const f = fixture('<p id="comment"></p><a id="link" href="https://example.test/">Read more</a>',
    items => items.map(i => ({ id: i.id, text: i.text.replaceAll('This is', '这是').replace('THE END', '结尾') })));
  try {
    f.document.getElementById('comment').textContent = original;
    await until(() => f.document.getElementById('comment').textContent.endsWith('结尾'));
    const sent = f.batches.flatMap(x => x.items).filter(i => i.text !== 'Read more');
    assert.ok(sent.length > 4); assert.ok(sent.every(i => i.text.length <= 1200));
    assert.equal(sent.map(i => i.text).join(''), original);
    assert.equal(f.document.getElementById('comment').textContent.split('\n').length, original.split('\n').length);
    assert.equal(f.document.getElementById('link').href, 'https://example.test/');
    f.message({ type: 'stop' }); assert.equal(f.document.getElementById('comment').textContent, original);
  } finally { f.close(); }
});

test('a failed fragment retains original without retrying merely because another paragraph was appended', async () => {
  const f = fixture('<p id="bad">Неизменное имя</p><p id="good">A normal comment.</p>', items => ({ ok: true,
    items: items.filter(i => !i.text.includes('Неизменное')).map(i => ({ id: i.id, text: '有效译文' })),
    failures: items.filter(i => i.text.includes('Неизменное')).map(i => ({ id: i.id, code: 'OFFLINE_TARGET_LANGUAGE' })),
  }));
  try {
    await until(() => f.document.getElementById('good').textContent === '有效译文');
    assert.equal(f.document.getElementById('bad').textContent, 'Неизменное имя');
    f.document.body.insertAdjacentHTML('beforeend', '<p id="next">Next reply.</p>');
    await until(() => f.document.getElementById('next').textContent === '有效译文');
    f.window.dispatchEvent(new f.window.Event('scroll')); await wait(220);
    const attempts = f.batches.flatMap(x => x.items).filter(i => i.text.includes('Неизменное'));
    assert.equal(attempts.length, 1);
  } finally { f.close(); }
});

test('SugarCube reference includes all rendered passage prose off screen and excludes hidden source and editable values', async () => {
  const f = fixture('<title>Context game</title><tw-storydata><tw-passagedata>Secret future plot</tw-passagedata></tw-storydata>'
    + '<div id="passages"><div class="passage"><p>A bottle of wine stood beside her.</p><p id="current">She asked for another shot.</p>'
    + '<p data-top="9000">The bartender poured a small glass.</p><p hidden>Hidden branch spoiler</p>'
    + '<textarea>Private player input</textarea><div class="crossroads-path" data-link="next">Ask her what she wants</div></div></div>');
  try {
    await until(() => f.document.getElementById('current').textContent.startsWith('中文:'));
    const items = f.batches.flatMap(value => value.items);
    const current = items.find(item => item.text === 'She asked for another shot.');
    assert.equal(current.context.scope, 'game');
    assert.equal(current.context.title, 'Context game');
    assert.match(current.context.page, /The bartender poured a small glass/);
    for (const excluded of ['Secret future plot', 'Hidden branch spoiler', 'Private player input', '中文:'])
      assert.ok(!current.context.page.includes(excluded));
    assert.equal(items.find(item => item.text === 'Ask her what she wants').context.kind, 'choice');
    assert.ok(!items.some(item => item.text.includes('bartender')));
  } finally { f.close(); }
});

test('inline fragments receive adjacent source instead of a duplicated complete target block; later reference stays original', async () => {
  const f = fixture('<article><p>She lifted <b>the glass</b> and took a sip.</p><p>First continuation.</p><p>Second continuation.</p>'
    + '<p>Third continuation.</p><p>Fourth continuation.</p></article><nav>Unrelated navigation</nav>');
  try {
    await until(() => f.document.querySelector('article').textContent.includes('中文:Fourth'));
    const items = f.batches.flatMap(value => value.items).filter(item => item.context.scope === 'article');
    const inline = items.find(item => item.text === 'the glass').context;
    assert.equal(inline.block, ''); assert.match(inline.before, /She lifted$/); assert.match(inline.after, /^and took a sip/);
    assert.ok(!inline.page.includes('She lifted the glass and took a sip.'));
    assert.ok(items.every(item => !item.context.page.includes('中文:') && !item.context.page.includes('Unrelated navigation')));
    assert.equal(new Set(items.map(item => item.context.page)).size, 2);
    assert.ok(f.batches.length >= 2);
  } finally { f.close(); }
});

test('YouTube comment references remain independent of sibling and nested comments', async () => {
  const f = fixture('<ytd-comment-view-model><p id="first">The river bank looks beautiful.</p>'
    + '<ytd-comment-view-model><p id="reply">A reply about the scenery.</p></ytd-comment-view-model></ytd-comment-view-model>'
    + '<ytd-comment-view-model><p id="second">I opened a bank account.</p></ytd-comment-view-model>', undefined,
    'https://www.youtube.com/watch?v=context');
  try {
    await until(() => f.document.getElementById('second').textContent.startsWith('中文:'));
    const items = f.batches.flatMap(value => value.items);
    for (const item of items) { assert.equal(item.context.scope, 'comment'); assert.equal(item.context.page, item.text); }
    assert.equal(items.length, 3);
  } finally { f.close(); }
});

test('identical words in different passages never reuse a translation from a different source context', async () => {
  const f = fixture('<div id="passages"><div class="passage"><p>They walked along the river.</p><p id="word">The bank.</p></div></div>',
    items => items.map(item => ({ id: item.id, text: item.context.page.includes('river') ? '河岸' : '银行' })));
  try {
    await until(() => f.document.getElementById('word').textContent === '河岸');
    f.document.getElementById('passages').innerHTML = '<div class="passage"><p>She deposited some money.</p><p id="word">The bank.</p></div>';
    await until(() => f.document.getElementById('word').textContent === '银行');
    const repeats = f.batches.flatMap(value => value.items).filter(item => item.text === 'The bank.');
    assert.equal(repeats.length, 2); assert.notEqual(repeats[0].context.page, repeats[1].context.page);
  } finally { f.close(); }
});

test('changed neighboring prose rejects an in-flight result and rebuilds a pure source context', async () => {
  let finish;
  const f = fixture('<article><p id="reference">She walked by the river.</p><p id="word">The bank.</p></article>', items => {
    if (!finish) return new Promise(resolve => { finish = () => resolve(items.map(item => ({ id: item.id, text: '过期河岸' }))); });
    return items.map(item => ({ id: item.id, text: item.text === 'The bank.' ? '银行' : '存款' }));
  });
  try {
    await until(() => finish);
    f.document.getElementById('reference').textContent = 'She deposited money.';
    await wait(20); finish();
    await until(() => f.document.getElementById('word').textContent === '银行');
    assert.ok(!f.document.body.textContent.includes('过期河岸'));
    const current = f.batches.flatMap(value => value.items).filter(item => item.text === 'The bank.').at(-1);
    assert.match(current.context.page, /deposited money/); assert.ok(!current.context.page.includes('过期河岸'));
  } finally { f.close(); }
});

test('context size remains bounded and explicitly identifies incomplete long-page references', async () => {
  const original = ('A long visible paragraph about the mountain. ').repeat(400);
  const f = fixture('<article><p id="long"></p></article>');
  try {
    f.document.getElementById('long').textContent = original;
    await until(() => f.batches.length > 0);
    const context = f.batches[0].items[0].context;
    assert.ok(context.page.length <= 12000); assert.ok(context.block.length <= 4000);
    assert.equal(context.page, ''); assert.equal(context.block, '');
    assert.match(context.after, /上下文已节选/);
  } finally { f.close(); }
});

test('Blue Swallow dialogue and crossroads use typed context while text-only replacement preserves interaction attributes', async () => {
  const f = fixture('<div id="passages"><div class="passage"><div class="chatBubble"><div class="speechContent">'
    + '<div class="speakerName">Alice:</div><div class="speechText">Your teammate is watching the house.</div></div></div>'
    + '<div class="chatBubble playerSpeech"><div class="speechContent"><div class="speechText">Time isn\'t up?</div></div></div>'
    + '<div class="crossroads-path" id="choice" data-link="case-next">Wait and watch.<span hidden>Blocked variable $name</span></div></div></div>');
  try {
    await until(() => f.document.getElementById('choice').firstChild.nodeValue.startsWith('中文:'));
    const items = f.batches.flatMap(value => value.items);
    assert.equal(items.find(item => item.text === 'Alice:').context.kind, 'name');
    assert.equal(items.find(item => item.text === "Time isn't up?").context.kind, 'dialogue');
    assert.equal(items.find(item => item.text === 'Wait and watch.').context.kind, 'choice');
    assert.ok(items.every(item => !item.context.page.includes('$name')));
    assert.equal(f.document.getElementById('choice').dataset.link, 'case-next');
    assert.equal(f.document.querySelector('[hidden]').textContent, 'Blocked variable $name');
  } finally { f.close(); }
});

test('context preserves whitespace around inline siblings and DOM order of separate root prose', async () => {
  const f = fixture('<article>Before the paragraph.<p><b>She</b> <i>left</i> now.</p>After the paragraph.</article>');
  try {
    await until(() => f.batches.length > 0);
    const items = f.batches.flatMap(value => value.items), first = items[0].context;
    assert.ok(first.page.indexOf('Before') < first.page.indexOf('She left now.'));
    assert.ok(first.page.indexOf('She left now.') < first.page.indexOf('After'));
    const current = items.find(item => item.text === 'left').context;
    assert.equal(current.block, ''); assert.match(current.before, /She$/); assert.match(current.after, /^now\./);
  } finally { f.close(); }
});

test('long text parts keep their own source offsets and exclude the complete target block from every reference', async () => {
  const original = ('They were watching the building, waiting for the signal. ').repeat(65);
  const f = fixture('<article><p>A surveillance operation began.</p><p id="long"></p><p>Their handler called.</p></article>',
    items => items.map(item => ({ id: item.id, text: item.text.replaceAll('They were', '他们正在') })));
  try {
    f.document.getElementById('long').textContent = original;
    await until(() => f.document.getElementById('long').textContent.startsWith('他们正在'));
    const parts = f.batches.flatMap(batch => batch.items).filter(item => item.text.includes('watching the building'));
    assert.ok(parts.length > 2); assert.equal(parts.map(item => item.text).join(''), original);
    assert.ok(parts.every(item => item.context.block === '' && !item.context.page.includes('watching the building')));
    assert.ok(parts.every(item => item.context.page.includes('surveillance operation') && item.context.page.includes('handler called')));
    assert.ok(parts[0].context.after.startsWith(parts[1].text.trim().slice(0, 50)));
    assert.ok(parts[1].context.before.endsWith(parts[0].text.trim().slice(-50)));
    assert.equal(new Set(parts.map(item => JSON.stringify(item.context))).size, parts.length);
  } finally { f.close(); }
});

test('identical inline words keep different neighboring-source identities when a framework recreates their nodes', async () => {
  const f = fixture('<article><p>She deposited money at the <b id="finance">bank</b> before walking along the river <b id="river">bank</b>.</p></article>',
    items => items.map(item => ({ id: item.id, text: item.text === 'bank'
      ? item.context.before.includes('river') ? '河岸' : '银行' : `中文:${item.text}` })));
  try {
    await until(() => f.document.getElementById('finance').textContent === '银行' && f.document.getElementById('river').textContent === '河岸');
    const originalCount = f.batches.flatMap(batch => batch.items).filter(item => item.text === 'bank').length;
    f.document.getElementById('finance').textContent = 'bank'; f.document.getElementById('river').textContent = 'bank';
    await until(() => f.document.getElementById('finance').textContent === '银行' && f.document.getElementById('river').textContent === '河岸');
    assert.equal(f.batches.flatMap(batch => batch.items).filter(item => item.text === 'bank').length, originalCount);
    const words = f.batches.flatMap(batch => batch.items).filter(item => item.text === 'bank');
    assert.notEqual(JSON.stringify(words[0].context), JSON.stringify(words[1].context));
  } finally { f.close(); }
});

test('a late inline result cannot survive a change to its surrounding sentence on the same DOM nodes', async () => {
  let finish;
  const f = fixture('<article><p><span id="lead">They sat beside the river </span><b id="word">bank</b>.</p></article>', items => {
    if (!finish) return new Promise(resolve => { finish = () => resolve(items.map(item => ({ id: item.id, text: '过期河岸' }))); });
    return items.map(item => ({ id: item.id, text: item.text === 'bank' ? '银行' : `中文:${item.text}` }));
  });
  try {
    await until(() => finish);
    f.document.getElementById('lead').firstChild.nodeValue = 'They deposited money at the ';
    await wait(20); finish();
    await until(() => f.document.getElementById('word').textContent === '银行');
    assert.ok(!f.document.body.textContent.includes('过期河岸'));
    const words = f.batches.flatMap(batch => batch.items).filter(item => item.text === 'bank');
    assert.equal(words.length, 2); assert.notEqual(words[0].context.before, words[1].context.before);
  } finally { f.close(); }
});

test('YouTube author handles are preserved while their comments are translated', async () => {
  const f = fixture('<ytd-comment-view-model><a id="author-text">Сергей</a><p>Hello viewers.</p><a>@another-user</a><a>https://example.test/</a></ytd-comment-view-model>', undefined, 'https://www.youtube.com/watch?v=fixture');
  try {
    await until(() => f.document.querySelector('p').textContent.startsWith('中文:'));
    assert.equal(f.document.getElementById('author-text').textContent, 'Сергей');
    assert.equal(f.batches.flatMap(x => x.items).length, 1);
  } finally { f.close(); }
});

test('in-flight scrolling preserves completed translations for when the user scrolls back', async () => {
  let finish;
  const f = fixture('<p id="comment">A comment</p>', items => new Promise(resolve => { finish = () => resolve(items.map(i => ({ id: i.id, text: '一条评论' }))); }));
  try {
    await until(() => finish); const comment = f.document.getElementById('comment'); comment.dataset.top = '9000';
    finish(); await wait(100); assert.equal(comment.textContent, 'A comment');
    comment.dataset.top = '0'; f.window.dispatchEvent(new f.window.Event('scroll'));
    await until(() => comment.textContent === '一条评论'); assert.equal(f.batches.length, 1);
  } finally { f.close(); }
});

test('appending a continuation leaves completed passage text translated without resubmitting it', async () => {
  let finishTail;
  const f = fixture('<div id="passages"><div class="passage" data-passage="Hall"><p id="first">First completed line.</p><p id="second">Second completed line.</p></div></div>', items => {
    if (items.some(item => item.text === 'A new continuation.')) return new Promise(resolve => {
      finishTail = () => resolve(items.map(item => ({ id: item.id, text: `中文:${item.text}` })));
    });
    return items.map(item => ({ id: item.id, text: `中文:${item.text}` }));
  });
  try {
    await until(() => f.document.getElementById('second').textContent.startsWith('中文:'));
    const before = f.batches.flatMap(batch => batch.items).filter(item => item.text.includes('completed line')).length;
    f.document.querySelector('.passage').insertAdjacentHTML('beforeend', '<p id="tail">A new continuation.</p>');
    await until(() => finishTail);
    assert.equal(f.document.getElementById('first').textContent, '中文:First completed line.');
    assert.equal(f.document.getElementById('second').textContent, '中文:Second completed line.');
    assert.equal(f.batches.flatMap(batch => batch.items).filter(item => item.text.includes('completed line')).length, before);
    finishTail(); await until(() => f.document.getElementById('tail').textContent.startsWith('中文:'));
  } finally { if (finishTail) finishTail(); f.close(); }
});

test('same logical passage rebuilding original nodes plus a continuation reuses completed contextual translations', async () => {
  const lines = '<p id="first">First completed line.</p><p id="second">Second completed line.</p>';
  const f = fixture(`<div id="passages"><div class="passage" data-passage="Hall">${lines}</div></div>`);
  try {
    await until(() => f.document.getElementById('second').textContent.startsWith('中文:'));
    f.document.getElementById('passages').innerHTML = `<div class="passage" data-passage="Hall">${lines}<p id="tail">A new continuation.</p></div>`;
    await until(() => f.document.getElementById('tail').textContent.startsWith('中文:'));
    assert.equal(f.document.getElementById('first').textContent, '中文:First completed line.');
    assert.equal(f.batches.flatMap(batch => batch.items).filter(item => item.text.includes('completed line')).length, 2);
    f.message({ type: 'stop' }); assert.equal(f.document.getElementById('first').textContent, 'First completed line.');
    assert.equal(f.document.getElementById('tail').textContent, 'A new continuation.');
  } finally { f.close(); }
});

test('a continuation arriving during inference does not reject otherwise current earlier results', async () => {
  let finish;
  const f = fixture('<div id="passages"><div class="passage" data-passage="Hall"><p id="first">First pending line.</p><p id="second">Second pending line.</p></div></div>', items => {
    if (!finish) return new Promise(resolve => { finish = () => resolve(items.map(item => ({ id: item.id, text: `中文:${item.text}` }))); });
    return items.map(item => ({ id: item.id, text: `中文:${item.text}` }));
  });
  try {
    await until(() => finish);
    f.document.querySelector('.passage').insertAdjacentHTML('beforeend', '<p id="tail">A new continuation.</p>');
    await wait(20); finish();
    await until(() => f.document.getElementById('tail').textContent.startsWith('中文:'));
    assert.equal(f.document.getElementById('first').textContent, '中文:First pending line.');
    assert.equal(f.batches.flatMap(batch => batch.items).filter(item => item.text.includes('pending line')).length, 2);
  } finally { if (finish) finish(); f.close(); }
});

test('same source and context in a different explicitly identified scene do not borrow prior display cache', async () => {
  let round = 0;
  const f = fixture('<div id="passages"><div class="passage" data-passage="First"><p id="word">The bank.</p></div></div>',
    items => { round++; return items.map(item => ({ id: item.id, text: round === 1 ? '河岸' : '银行' })); });
  try {
    await until(() => f.document.getElementById('word').textContent === '河岸');
    f.document.getElementById('passages').innerHTML = '<div class="passage" data-passage="Second"><p id="word">The bank.</p></div>';
    await until(() => f.document.getElementById('word').textContent === '银行');
    assert.equal(f.batches.flatMap(batch => batch.items).filter(item => item.text === 'The bank.').length, 2);
  } finally { f.close(); }
});

test('inserting a continuation between existing passage blocks preserves all completed text', async () => {
  let finishTail;
  const f = fixture('<div id="passages"><div class="passage" data-passage="Hall"><p id="first">First completed line.</p><p id="second">Second completed line.</p><div data-link="next" id="choice">Continue walking.</div></div></div>', items => {
    if (items.some(item => item.text === 'A new continuation.')) return new Promise(resolve => {
      finishTail = () => resolve(items.map(item => ({ id: item.id, text: `中文:${item.text}` })));
    });
    return items.map(item => ({ id: item.id, text: `中文:${item.text}` }));
  });
  try {
    await until(() => f.document.getElementById('choice').textContent.startsWith('中文:'));
    f.document.getElementById('second').insertAdjacentHTML('beforebegin', '<p id="tail">A new continuation.</p>');
    await until(() => finishTail);
    for (const [id, source] of [['first', 'First completed line.'], ['second', 'Second completed line.'], ['choice', 'Continue walking.']])
      assert.equal(f.document.getElementById(id).textContent, `中文:${source}`);
    assert.equal(f.batches.flatMap(batch => batch.items).length, 4);
    finishTail(); await until(() => f.document.getElementById('tail').textContent.startsWith('中文:'));
  } finally { if (finishTail) finishTail(); f.close(); }
});

test('a same-scene DOM rebuild during inference rebinds unchanged targets without submitting them again', async () => {
  let finish;
  const lines = '<p id="first">First pending line.</p><p id="second">Second pending line.</p>';
  const f = fixture(`<div id="passages"><div class="passage" data-passage="Hall">${lines}</div></div>`, items => {
    if (!finish) return new Promise(resolve => { finish = () => resolve(items.map(item => ({ id: item.id, text: `中文:${item.text}` }))); });
    return items.map(item => ({ id: item.id, text: `中文:${item.text}` }));
  });
  try {
    await until(() => finish);
    f.document.getElementById('passages').innerHTML = `<div class="passage" data-passage="Hall">${lines}<p id="tail">A new continuation.</p></div>`;
    await wait(20); finish();
    await until(() => f.document.getElementById('tail').textContent.startsWith('中文:'));
    assert.equal(f.document.getElementById('first').textContent, '中文:First pending line.');
    assert.equal(f.batches.flatMap(batch => batch.items).filter(item => item.text.includes('pending line')).length, 2);
  } finally { if (finish) finish(); f.close(); }
});

test('same-scene cloning owned translated DOM recovers original references without treating native Chinese as owned', async () => {
  const f = fixture('<div id="passages"><div class="passage" data-passage="Hall"><p id="first">First completed line.</p><p id="second">Second completed line.</p><p id="native">原生中文保留</p><div data-link="next" id="choice">Continue walking.</div></div></div>');
  try {
    await until(() => f.document.getElementById('choice').textContent.startsWith('中文:'));
    const translated = f.document.querySelector('.passage').innerHTML;
    f.document.getElementById('passages').innerHTML = `<div class="passage" data-passage="Hall">${translated}<p id="tail">A new continuation.</p></div>`;
    const choice = f.document.getElementById('choice'); let clicked = 0;
    choice.addEventListener('click', () => clicked++);
    await until(() => f.document.getElementById('tail').textContent.startsWith('中文:'));
    assert.equal(f.batches.flatMap(batch => batch.items).length, 4);
    const tail = f.batches.flatMap(batch => batch.items).find(item => item.text === 'A new continuation.');
    assert.match(tail.context.page, /First completed line/); assert.match(tail.context.page, /原生中文保留/);
    assert.ok(!tail.context.page.includes('中文:'));
    assert.strictEqual(f.document.getElementById('choice'), choice);
    choice.dispatchEvent(new f.window.Event('click')); assert.equal(clicked, 1);
    f.message({ type: 'stop' });
    assert.equal(f.document.getElementById('first').textContent, 'First completed line.');
    assert.equal(f.document.getElementById('native').textContent, '原生中文保留');
    assert.equal(choice.textContent, 'Continue walking.'); assert.equal(choice.dataset.link, 'next');
  } finally { f.close(); }
});

test('changing or deleting a completed nearby source dependency still requires a fresh contextual translation', async () => {
  const f = fixture('<div id="passages"><div class="passage" data-passage="Hall"><p id="reference">She walked by the river.</p><p id="word">The bank.</p></div></div>',
    items => items.map(item => ({ id: item.id, text: item.text === 'The bank.' ? item.context.page.includes('river') ? '河岸' : '银行' : `中文:${item.text}` })));
  try {
    await until(() => f.document.getElementById('word').textContent === '河岸');
    f.document.getElementById('reference').firstChild.nodeValue = 'She deposited money.';
    await until(() => f.document.getElementById('word').textContent === '银行');
    assert.equal(f.batches.flatMap(batch => batch.items).filter(item => item.text === 'The bank.').length, 2);
    f.document.getElementById('reference').remove();
    await until(() => f.batches.flatMap(batch => batch.items).filter(item => item.text === 'The bank.').length === 3);
  } finally { f.close(); }
});

test('expanding and collapsing only new blocks does not add them to already completed inference provenance', async () => {
  const f = fixture('<div id="passages"><div class="passage" data-passage="Hall"><p id="first">First completed line.</p><p id="second">Second completed line.</p><div data-link="next" id="choice">Continue walking.</div></div></div>');
  try {
    await until(() => f.document.getElementById('choice').textContent.startsWith('中文:'));
    f.document.getElementById('second').insertAdjacentHTML('beforebegin', '<p id="tail">A new continuation.</p>');
    await until(() => f.document.getElementById('tail').textContent.startsWith('中文:'));
    f.document.getElementById('tail').remove();
    await wait(160);
    for (const [id, original] of [['first', 'First completed line.'], ['second', 'Second completed line.'], ['choice', 'Continue walking.']])
      assert.equal(f.document.getElementById(id).textContent, `中文:${original}`);
    assert.equal(f.batches.flatMap(batch => batch.items).length, 4);
  } finally { f.close(); }
});

test('unmarked native Chinese equal to a previous translation is never reverse mapped to English', async () => {
  const f = fixture('<div id="passages"><div class="passage" data-passage="Hall"><p id="first">First completed line.</p></div></div>',
    items => items.map(item => ({ id: item.id, text: item.text === 'First completed line.' ? '第一句完成了' : '新的后文' })));
  try {
    await until(() => f.document.getElementById('first').textContent === '第一句完成了');
    f.document.getElementById('passages').innerHTML = '<div class="passage" data-passage="Hall"><p id="first">第一句完成了</p><p id="tail">A new continuation.</p></div>';
    await until(() => f.document.getElementById('tail').textContent === '新的后文');
    const tail = f.batches.flatMap(batch => batch.items).find(item => item.text === 'A new continuation.');
    assert.match(tail.context.page, /第一句完成了/); assert.ok(!tail.context.page.includes('First completed line.'));
    f.message({ type: 'stop' });
    assert.equal(f.document.getElementById('first').textContent, '第一句完成了');
    assert.equal(f.batches.flatMap(batch => batch.items).filter(item => item.text === 'First completed line.').length, 1);
  } finally { f.close(); }
});

test('owned translated DOM cloned with a middle insertion retains pure source and old translations', async () => {
  const f = fixture('<div id="passages"><div class="passage" data-passage="Hall"><p id="first">First completed line.</p><p id="second">Second completed line.</p><p id="native">原生中文保留</p><div data-link="next" id="choice">Continue walking.</div></div></div>');
  try {
    await until(() => f.document.getElementById('choice').textContent.startsWith('中文:'));
    const clone = f.document.querySelector('.passage').cloneNode(true);
    clone.querySelector('#second').insertAdjacentHTML('beforebegin', '<p id="tail">A new continuation.</p>');
    f.document.querySelector('.passage').replaceWith(clone);
    await until(() => f.document.getElementById('tail').textContent.startsWith('中文:'));
    assert.equal(f.batches.flatMap(batch => batch.items).length, 4);
    const tail = f.batches.flatMap(batch => batch.items).find(item => item.text === 'A new continuation.');
    assert.match(tail.context.page, /Second completed line/); assert.match(tail.context.page, /Continue walking/);
    assert.match(tail.context.page, /原生中文保留/); assert.ok(!tail.context.page.includes('中文:'));
    f.message({ type: 'stop' });
    assert.equal(f.document.getElementById('second').textContent, 'Second completed line.');
    assert.equal(f.document.getElementById('native').textContent, '原生中文保留');
    for (const element of f.document.querySelectorAll('*'))
      assert.ok(!element.getAttributeNames().some(name => name.startsWith('data-encn-owned-')));
  } finally { f.close(); }
});

test('a large completed passage rebuild reuses memo after exact page-context cache exceeds its character budget', async () => {
  const originals = Array.from({ length: 100 }, (_, index) => `Paragraph ${index}: ${'The observer watched the street and recorded each passing visitor. '.repeat(4)}`);
  const html = originals.map((text, index) => `<p id="paragraph-${index}">${text}</p>`).join('');
  const f = fixture(`<div id="passages"><div class="passage" data-passage="LongHall">${html}</div></div>`);
  try {
    await until(() => f.document.getElementById('paragraph-99').textContent.startsWith('中文:'));
    assert.equal(f.batches.flatMap(batch => batch.items).length, 100);
    const approximateExactKeyCharacters = f.batches.flatMap(batch => batch.items).reduce((sum, item) => sum
      + JSON.stringify(['browser-context-v1', 'auto', 'zh-CN', ['game:1', [[item.text, item.context]]], item.text]).length + `中文:${item.text}`.length, 0);
    assert.ok(approximateExactKeyCharacters > 1_000_000);
    f.document.getElementById('passages').innerHTML = `<div class="passage" data-passage="LongHall">${html}<p id="tail">Only one new continuation.</p></div>`;
    await until(() => f.document.getElementById('tail').textContent.startsWith('中文:'));
    assert.equal(f.batches.flatMap(batch => batch.items).length, 101);
    for (let index = 0; index < originals.length; index++)
      assert.equal(f.document.getElementById(`paragraph-${index}`).textContent, `中文:${originals[index]}`);
  } finally { f.close(); }
});

for (const event of ['click', 'resize', 'scroll', 'transitionend', 'animationend']) test(`${event} refresh captures existing text revealed by an unobserved CSS attribute`, async () => {
  const f = fixture('<style>[data-open="no"] #revealed { display: none; }</style><article id="section" data-open="no"><p id="old">An already visible paragraph.</p><p id="revealed">Newly revealed existing text.</p></article>');
  try {
    await until(() => f.document.getElementById('old').textContent.startsWith('中文:'));
    f.document.getElementById('section').dataset.open = 'yes';
    f.document.getElementById('section').dispatchEvent(new f.window.Event(event, { bubbles: true }));
    await until(() => f.document.getElementById('revealed').textContent.startsWith('中文:'));
    await wait(100);
    const items = f.batches.flatMap(batch => batch.items);
    assert.equal(items.filter(item => item.text === 'An already visible paragraph.').length, 1);
    assert.equal(items.filter(item => item.text === 'Newly revealed existing text.').length, 1);
    const revealed = items.find(item => item.text === 'Newly revealed existing text.');
    assert.match(revealed.context.page, /An already visible paragraph/); assert.ok(!revealed.context.page.includes('中文:'));
  } finally { f.close(); }
});

for (const limit of ['nodes', 'characters']) test(`a visible target beyond the scope reference ${limit} limit translates once instead of rejecting forever`, async () => {
  const count = limit === 'nodes' ? 4005 : 405;
  const reference = limit === 'nodes' ? 'A.' : 'A source reference sentence. '.repeat(6);
  const f = fixture(`<article>${Array.from({ length: count }, () => `<p data-top="9000">${reference}</p>`).join('')}<p id="outside">Visible source outside reference sample.</p></article>`);
  try {
    await until(() => f.document.getElementById('outside').textContent.startsWith('中文:'));
    f.window.dispatchEvent(new f.window.Event('scroll')); await wait(220);
    const items = f.batches.flatMap(batch => batch.items);
    assert.equal(items.length, 1); assert.equal(items[0].text, 'Visible source outside reference sample.');
    assert.match(items[0].context.page, /上下文已节选/);
    assert.ok(items[0].context.page.includes(reference.slice(0, 20)));
    assert.ok(!items[0].context.page.includes('Visible source outside reference sample.'));
    assert.equal(items[0].context.block, '');
    f.message({ type: 'stop' });
    assert.equal(f.document.getElementById('outside').textContent, 'Visible source outside reference sample.');
  } finally { f.close(); }
});
