// SPDX-License-Identifier: GPL-3.0-only
// Standalone, synthetic DOM test. Requires Playwright and a local Chromium.
// No remote requests, game scripts, real game assets or user profiles.
const { chromium } = require('playwright');
const fs = require('node:fs');
const assert = require('node:assert/strict');
const path = require('node:path');

const origin = 'https://g-0123456789abcdef.translatorlab.invalid';
const script = fs.readFileSync(path.join(__dirname, 'web-bridge.js'), 'utf8')
  .replace('__TL_ORIGIN__', JSON.stringify(origin));
const mock =
  '(' + function () {
    const listeners = [];
    window.out = [];
    window.chrome ??= {};
    window.chrome.webview = {
      postMessage: m => out.push(JSON.parse(JSON.stringify(m))),
      addEventListener: (type, handler) => { if (type === 'message') listeners.push(handler); }
    };
    window.deliver = data => listeners.forEach(f => f({ data }));
  }.toString() + ')();';
const html = '<!doctype html>' + [
  '<html><head><title>Private title</title></head><body>',
  '<button id="b" title="Open map" aria-label="Town">  Buy  <span>Gold: 43</span></button>',
  '<div id="day">Day 27</div><div id="name">Welcome, Robin!</div>',
  '<div id="both">Rae owes Lin 42 gold</div><div id="price">Cost: 12 / 25</div>',
  '<div id="full" style="display:contents">Town</div>',
  '<select id="town"><option value="saved">Town</option><option>Implicit value</option></select>',
  '<input id="search" placeholder="Search" value="Unsent typed value">',
  '<input type="password" title="Private credential" value="Unsent secret">',
  '<input type="file" aria-label="Unsent path"><input type="hidden" title="Session key">',
  '<textarea placeholder="Search">Unsent memo</textarea><div contenteditable>Unsent user data</div>',
  '<div role="textbox">Unsent draft</div><img alt="Private portrait" title="Private image">',
  '<code>Private code</code><pre>Private debug</pre><svg><text>Private vector</text></svg>',
  '<div id="prompt">Private prompt</div><div data-private>Private history</div>',
  '<div style="display:none">Hidden panel</div><div style="opacity:0">Hidden opacity</div>',
  '<div style="visibility:hidden">Hidden visible</div><div aria-hidden="true">Hidden aria</div>',
  '<div hidden id="hidden">Hidden option</div><div>secret@example.test</div>',
  '<div>https://example.test/a</div><div>API key: secret</div><div>123,456</div>',
  '<div id="d1">Missing phrase</div><div id="d2">Missing phrase</div>',
  '<iframe srcdoc="<p>Private frame</p>"></iframe></body></html>'
].join('');

(async () => {
  const browser = await chromium.launch({headless:true, executablePath:process.env.BRIDGE_CHROMIUM || undefined,
    args:['--disable-background-networking','--disable-extensions']});
  try {
    const context = await browser.newContext({serviceWorkers:'block'});
    const page = await context.newPage();
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.route('**/*', route => route.request().resourceType() === 'document'
      ? route.fulfill({contentType:'text/html;charset=UTF-8',body:html}) : route.abort());
    await page.addInitScript({content:mock + '\n' + script});
    const deliver = msg => page.evaluate(msg => deliver(msg), msg);
    const out = () => page.evaluate(() => out);
    const requested = () => page.evaluate(() => out.flatMap(m => m.texts || []));
    const frames = () => page.evaluate(() => new Promise(done => requestAnimationFrame(() =>
      requestAnimationFrame(() => requestAnimationFrame(() => done())))));
    const text = s => page.locator(s).textContent();

    await page.goto('https://other.translatorlab.invalid/index.html');
    assert.deepEqual(await out(), []);
    await page.goto(origin + '/index.html');
    assert.deepEqual(await out(), [{type:'tl-ready', v:1}]);
    assert.deepEqual(await page.frames()[1].evaluate(() => out), []);
    await page.evaluate(() => {
      window.original = document.querySelector('#b').firstChild;
      window.clicks = 0;
      document.querySelector('#b').onclick = () => clicks++;
    });
    await deliver({type:'tl-load', entries:[['Buy','购买'],['Open map','打开地图'],['Town','村庄'],
      ['Search','搜索'],['Gold','金币'],['Day 1','第1天']], done:false});
    await frames();
    assert.deepEqual(await requested(), []);
    assert.equal(await text('#b'), '  Buy  Gold: 43');
    await deliver({type:'tl-load', entries:[['Welcome, {name}!','欢迎，{name}！'],
      ['{w} owes {p} {#0} gold', '{p}借给{w} {#0} 金币'],['Cost: 1 / 2','价格：1 / 2']], done:true});
    await frames();
    assert.deepEqual(await requested(), ['Missing phrase']);
    assert.equal(await text('#b'), '  购买  金币: 43');
    assert.equal(await text('#both'), 'Lin借给Rae 42 金币');
    assert.equal(await text('#price'), '价格：12 / 25');
    assert.equal(await text('#day'), '第27天');
    assert.equal(await text('#name'), '欢迎，Robin！');
    assert.equal(await text('#full'), '村庄');
    assert.equal(await page.locator('#b').getAttribute('title'), '打开地图');
    assert.equal(await page.locator('#b').getAttribute('aria-label'), '村庄');
    assert.equal(await page.locator('#search').getAttribute('placeholder'), '搜索');
    assert.equal(await page.locator('#search').inputValue(), 'Unsent typed value');
    assert.equal(await page.locator('textarea').inputValue(), 'Unsent memo');
    assert.deepEqual(await page.locator('#town').evaluate(el => Array.from(el.options, x => [x.text,x.value])),
      [['村庄','saved'],['Implicit value','Implicit value']]);
    await page.locator('#b').click();
    assert.equal(await page.evaluate(() => clicks === 1 && original === document.querySelector('#b').firstChild), true);

    // A framework reuses a text node while a translation is still in flight.
    await page.evaluate(() => {
      document.querySelector('#d1').firstChild.data = 'New event';
      document.querySelector('#b').setAttribute('title','Town');
      document.querySelector('#hidden').hidden = false;
      document.querySelector('#day').firstChild.data = 'Day 28';
    });
    await frames();
    assert.deepEqual((await requested()).sort(), ['Missing phrase','Hidden option','New event'].sort());
    await deliver({type:'tl-result',entries:[['Missing phrase','延迟返回'],['New event','新事件'],
      ['Hidden option','显示的选项']]});
    await frames();
    assert.equal(await text('#d1'), '新事件');
    assert.equal(await text('#d2'), '延迟返回');
    assert.equal(await text('#day'), '第28天');
    assert.equal(await text('#hidden'), '显示的选项');
    assert.equal(await page.locator('#b').getAttribute('title'), '村庄');
    assert.equal((await requested()).length, 3);
    await page.evaluate(() => { document.querySelector('#hidden').hidden = true; });
    await page.keyboard.press('Control+Shift+l');
    await frames();
    assert.equal((await out()).at(-1).enabled, false);
    assert.equal(await text('#d1'), 'New event');
    assert.equal(await text('#b'), '  Buy  Gold: 43');
    assert.equal(await text('#hidden'), 'Hidden option');
    assert.equal(await page.locator('#b').getAttribute('title'), 'Town');
    assert.equal(await page.locator('#search').getAttribute('placeholder'), 'Search');
    await page.evaluate(() => {
      document.querySelector('#d1').textContent = 'New choice';
      document.querySelector('#d2').firstChild.data = 'Town';
      document.querySelector('code').firstChild.data = 'Never send this';
      const node = document.createElement('p');
      node.textContent = 'Removed before display';
      document.body.append(node);
      node.remove();
    });
    await frames();
    assert.equal((await requested()).length, 3);
    await deliver({type:'tl-toggle',enabled:true});
    await frames();
    assert.equal((await requested()).at(-1), 'New choice');
    assert.equal(await text('#d2'), '村庄');
    await deliver({type:'tl-result', entries:[['New choice','<em>纯文本</em>']]});
    await frames();
    assert.equal(await text('#d1'), '<em>纯文本</em>');
    assert.equal(await page.locator('#d1 em').count(), 0);
    assert.equal((await requested()).length, 4);
    await page.evaluate(() => {
      const items = document.createDocumentFragment();
      for (let i = 0; i < 73; i++) {
        const b = document.createElement('button');
        b.textContent = 'Extra choice ' + i;
        items.appendChild(b);
      }
      document.body.appendChild(items);
    });
    await frames();
    assert.deepEqual((await out()).filter(m => m.type === 'tl-request').slice(-3).map(m => m.texts.length), [32,32,9]);
    assert.equal((await requested()).length, 77);
    assert.deepEqual(errors, []);
    console.log('PASS: isolated origins, preloading, dynamic text, placeholders, counters, attributes, privacy, toggle, batching and node identity.');
  } finally { await browser.close(); }
})().catch(err => { console.error(err); process.exitCode=1; });
