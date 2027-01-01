// SPDX-License-Identifier: GPL-3.0-only
// Inject at document creation. Only data crosses the WebView2 boundary.
(() => {
  'use strict';
  if (window !== window.top || location.origin !== __TL_ORIGIN__) return;
  const bridge = window.chrome?.webview;
  if (!bridge?.postMessage || !bridge?.addEventListener) return;
  const send = bridge.postMessage.bind(bridge);
  const exact = new Map(), templates = new Map(), numbers = new Map();
  const displayed = new WeakMap(), pending = new Set(), failed = new Map();
  const roots = new Set(), batch = new Set();
  const attributes = ['title', 'aria-label', 'aria-description', 'placeholder', 'label'];
  const blocked = [
    'head,script,style,noscript,template,code,pre,kbd,samp,svg,math,canvas,picture,img,audio,video,iframe,embed,object',
    '[contenteditable],[role="textbox"],[role="searchbox"],[data-private],[data-sensitive],[translate="no"],.notranslate',
    'input[type="hidden"],input[type="password"],input[type="file"],[autocomplete*="password" i],[autocomplete="one-time-code"]',
    'datalist,[autocomplete="username"],[autocomplete="email"],[autocomplete*="cc-" i]',
    '#imgInfo,#sceneSel,#videoFile,#lineText,#storyLineText,#shotKey,#sceneKey,#youStatus > .dim',
    '[id*="prompt" i],[id*="secret" i],[id*="password" i],[id*="apikey" i],[id*="api-key" i]'
  ].join(',');
  const hidden = '[hidden],[inert],[aria-hidden="true" i]';
  const normalize = s => s.trim().replace(/\s+/gu, ' ');
  const tag = /\{(?:#?\d{1,2}|[a-z][a-z0-9_:.]{0,31})\}/gi;
  const digit = /\d+(?:[,.]\d+)*/g;
  const numericKey = s => s.replace(digit, '\x01');
  const words = s => s.match(/[A-Za-z]+/g) || [];
  const unsafe = /[\x00-\x08\x0b\x0c\x0e-\x1f]|(?:https?|file|data|blob):|[a-z]:[\\/]|[\w.+-]+@[\w.-]+\.\w+|\b(?:bearer\s|sk-|AIza|api[_ -]?key\s*[:=]|password\s*[:=])|[A-Za-z0-9_+/=-]{40}/i;
  let ready = false, enabled = true, scheduled = false;

  // An exact value wins. Infer numeric variants only if the translation
  // preserved every number in the same order. Conflicting examples opt out.
  function remember(pair) {
    if (!Array.isArray(pair) || pair.length !== 2) return;
    const [from, to] = pair;
    if (typeof from !== 'string' || !from || from.length > 8192) return;
    const source = normalize(from);
    pending.delete(source);
    if (typeof to !== 'string' || !to.trim() || to.length > 16384 || to.includes('\0')) {
      if (failed.size > 4096) failed.clear();
      failed.set(source, Date.now() + 30000);
      return;
    }
    const target = to.trim();
    if (!source || exact.get(source) === target) return;
    exact.set(source, target);
    const fields = source.match(tag);
    if (!fields) {
      const digits = source.match(digit);
      if (!digits || digits.length > 8 || !/[a-z]{2}/i.test(source)) return;
      const key = numericKey(source);
      const value = digits.join('|') === (target.match(digit) || []).join('|') ? numericKey(target) : null;
      numbers.set(key, !numbers.has(key) || numbers.get(key) === value ? value : null);
      return;
    }

    // A bounded literal matcher prevents translated or game-supplied strings
    // from becoming executable patterns. Reject adjacent and ambiguous fields.
    if (fields.length > 10 || fields.slice().sort().join() !== (target.match(tag) || []).sort().join()) return;
    const parts = source.split(tag);
    if (parts.slice(1, -1).includes('')) return;
    const literal = parts.join(' ');
    const anchor = words(literal).sort((a, b) => b.length - a.length)[0];
    if (!anchor || anchor.length < 2 || words(literal).join('').length < 3) return;
    const list = templates.get(anchor) || [];
    list.push({ source, parts, fields, score: literal.length });
    templates.set(anchor, list);
  }

  function fill(rule, text) {
    const { source, parts, fields } = rule;
    if (!text.startsWith(parts[0]) || !text.endsWith(parts[fields.length])) return;
    let start = parts[0].length;
    const values = new Map();
    for (let i = 0; i < fields.length; i++) {
      const next = parts[i + 1], field = fields[i];
      const end = i + 1 === fields.length ? text.length - next.length : text.indexOf(next, start);
      if (end <= start || end - start > 100) return;
      const value = text.slice(start, end);
      if (/[\x00-\x1f<>{}]/.test(value) || value !== value.trim() ||
          (values.has(field) && values.get(field) !== value)) return;
      if (/^\{(?:he|him|his|their|them|they)\}$/i.test(field) &&
          !/^(?:he|she|him|her|his|hers|they|them|their|theirs)$/i.test(value)) return;
      values.set(field, value);
      start = end + next.length;
    }
    return exact.get(source).replace(tag, key => exact.get(values.get(key)) || values.get(key));
  }

  function translation(source) {
    if (exact.has(source)) return exact.get(source);
    const digits = source.match(digit);
    if (digits) {
      const pattern = numbers.get(numericKey(source));
      let i = 0;
      if (pattern) return pattern.replace(/\x01/g, () => digits[i++]);
    }
    let best = 0, result, budget = 256;
    for (const word of new Set(words(source))) {
      const rules = templates.get(word);
      if (!rules) continue;
      for (const rule of rules) {
        if (rule.score < best) continue;
        if (--budget < 0) return;
        const value = fill(rule, source);
        if (value === undefined) continue;
        if (rule.score === best && value !== result) result = undefined;
        else result = value;
        best = rule.score;
      }
    }
    if (best) return result;
    // Split only numeric UI counters, never arbitrary sentences or words.
    const counter = /^(.{1,80}?)(\s*[:·×]?\s*[+-]?\d[\d,./ %]*)$/.exec(source);
    if (counter && exact.has(counter[1])) return exact.get(counter[1]) + counter[2];
  }

  function visible(element) {
    if (!element || element.closest(hidden)) return false;
    if (element.matches('option,optgroup')) {
      if (element.matches('option:not([value])') || getComputedStyle(element).display === 'none') return false;
      element = element.closest('select');
      if (!element) return false;
    }
    while (element && getComputedStyle(element).display === 'contents') element = element.parentElement;
    if (!element) return false;
    if (element.checkVisibility)
      return element.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true, contentVisibilityAuto: true });
    const style = getComputedStyle(element);
    return style.visibility === 'visible' && style.opacity !== '0' && element.getClientRects().length > 0;
  }

  function request(source) {
    if (pending.has(source) || failed.get(source) > Date.now() || batch.has(source)) return;
    if (batch.size >= 32) flush();
    if (pending.size + batch.size < 1024) batch.add(source);
  }

  function flush() {
    if (!batch.size) return;
    const texts = Array.from(batch);
    batch.clear();
    for (const text of texts) pending.add(text);
    send({ type: 'tl-request', texts });
  }

  // Keep the exact DOM node and original whitespace. A framework reusing the
  // same node with different data supersedes any previous translation.
  function visit(node, attribute) {
    const fields = displayed.get(node);
    const previous = fields?.get(attribute);
    if (!enabled && !previous) return;
    const current = attribute ? node.getAttribute(attribute) : node.data;
    const original = previous && previous.shown === current ? previous.original : current;
    if (!original || original.length > 2048) {
      fields?.delete(attribute);
      return;
    }
    let output = original;
    if (enabled) {
      const source = normalize(original);
      if (!/[a-z]/i.test(source) || unsafe.test(source)) {
        fields?.delete(attribute);
        return;
      }
      const target = translation(source);
      if (target !== undefined) {
        output = original.slice(0, original.length - original.trimStart().length) +
          target + original.slice(original.trimEnd().length);
      } else if (!/[\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af]/u.test(source)) {
        request(source);
      }
    }
    if (current === output) {
      if (output === original) fields?.delete(attribute);
      return;
    }
    if (output !== original) {
      const state = fields || new Map();
      state.set(attribute, { original, shown: output });
      if (!fields) displayed.set(node, state);
    } else fields?.delete(attribute);
    // Defer the writes until after all visibility reads in this frame.
    changes.push([node, attribute, current, output]);
  }

  const changes = [];
  function scanNode(node) {
    if (!node.isConnected || node.ownerDocument !== document) return;
    if (node.nodeType === Node.TEXT_NODE) {
      const el = node.parentElement;
      if (!el || el.closest('textarea,input') || el.closest('select') && !el.closest('option[value]') ||
          enabled && (!visible(el) || el.isContentEditable)) return;
      visit(node, '');
    } else if (node.nodeType === Node.ELEMENT_NODE) {
      if (!attributes.some(key => node.hasAttribute(key)) || enabled && !visible(node)) return;
      for (const key of attributes) {
        if (key === 'label' && !node.matches('option,optgroup')) continue;
        if (key === 'placeholder' && !node.matches('input:not([type]),input[type="text"],input[type="search"],textarea')) continue;
        if (node.hasAttribute(key)) visit(node, key);
      }
    }
  }

  function scan(root) {
    if (!root.isConnected || !document.body?.contains(root)) return;
    const parent = root.nodeType === Node.ELEMENT_NODE ? root : root.parentElement;
    if (!parent || parent.closest(blocked)) return;
    scanNode(root);
    if (root.nodeType !== Node.ELEMENT_NODE) return;
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
      acceptNode(node) {
        if (node.nodeType === Node.ELEMENT_NODE && (node.matches(blocked) || enabled && node.matches(hidden)))
          return NodeFilter.FILTER_REJECT;
        return NodeFilter.FILTER_ACCEPT;
      }
    });
    while (walker.nextNode()) scanNode(walker.currentNode);
  }

  function schedule(root) {
    if (!ready || !root || ![Node.ELEMENT_NODE, Node.TEXT_NODE].includes(root.nodeType)) return;
    if (roots.has(document.body)) return;
    if (root === document.body || roots.size >= 128) {
      roots.clear();
      root = document.body;
    }
    if (root) roots.add(root);
    if (scheduled) return;
    scheduled = true;
    requestAnimationFrame(() => {
      scheduled = false;
      const work = Array.from(roots).filter(item => {
        for (let p = item.parentElement; p; p = p.parentElement) if (roots.has(p)) return false;
        return true;
      });
      roots.clear();
      for (const item of work) scan(item);
      for (const [node, attribute, current, output] of changes.splice(0)) {
        if (!node.isConnected) continue;
        if (attribute) {
          if (node.getAttribute(attribute) === current) node.setAttribute(attribute, output);
        } else if (node.data === current) node.data = output;
      }
      flush();
    });
  }

  const observer = new MutationObserver(changes => {
    for (const change of changes) {
      if (change.type === 'childList') {
        for (const node of change.addedNodes) schedule(node);
      } else schedule(change.target);
    }
  });

  function toggle(value) {
    if (value === enabled) return;
    enabled = value;
    schedule(document.body);
    send({ type: 'tl-state', enabled });
  }

  bridge.addEventListener('message', event => {
    const data = event.data;
    if (data?.type === 'tl-toggle' && typeof data.enabled === 'boolean') return toggle(data.enabled);
    if ((data?.type !== 'tl-load' && data?.type !== 'tl-result') || !Array.isArray(data.entries)) return;
    for (const pair of data.entries) remember(pair);
    if (data.type === 'tl-load' && data.done === true) ready = true;
    if (ready && enabled) schedule(document.body);
  });

  window.addEventListener('keydown', event => {
    if (event.ctrlKey && event.shiftKey && !event.altKey && !event.metaKey &&
        !event.isComposing && event.code === 'KeyL') {
      event.preventDefault();
      event.stopPropagation();
      if (!event.repeat) toggle(!enabled);
    }
  }, true);

  function start() {
    observer.observe(document, {
      subtree: true, childList: true, characterData: true, attributes: true,
      attributeFilter: [...attributes, 'class', 'style', 'hidden', 'inert', 'aria-hidden', 'open', 'translate']
    });
    send({ type: 'tl-ready', v: 1 });
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start, { once: true });
  else start();
})();
