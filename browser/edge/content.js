(() => {
  if (globalThis.__encnLocalTranslator) return;
  globalThis.__encnLocalTranslator = true;
  const excluded = 'script,style,noscript,code,pre,kbd,samp,textarea,input,select,option,svg,math,canvas,tw-storydata,tw-passagedata,tw-script,tw-style,#store-area,.passage-out,[contenteditable]:not([contenteditable="false"]),[translate="no"],.notranslate,[data-encn-ignore]';
  const pruned = `${excluded},[hidden],[aria-hidden="true"]`;
  const records = new Map();
  const segments = new Map();
  const cache = new Map();
  let cacheSize = 0;
  const byNode = new WeakMap();
  let enabled = false, generation = 0, serial = 0, timer = null, busy = false, config = {}, observer = null;
  let roots = [], walker = null, blocked = false;
  let passage = null;
  let passageKey = '', sceneSerial = 0, scopeSerial = 0;
  let scopeTokens = new WeakMap();
  const completed = [];
  let completedSize = 0;
  const blockDisplays = new Map();
  const blockOwners = new Map();
  let blockDisplaySize = 0, clonedSources = new WeakMap();
  const recoveredNodes = new Map();
  const ownedAttribute = `data-encn-owned-${[...crypto.getRandomValues(new Uint32Array(4))].map(value => value.toString(16).padStart(8, '0')).join('')}`;
  const markedElements = new Set();
  let ownerSerial = 0;
  const semanticRows = new Map();
  let rowSerial = 0, semanticRowsSize = 0;
  let fallbackRows = new WeakMap();
  let snapshots = new WeakMap();
  const contextProfile = 'browser-context-v1';
  const blockSelector = 'p,li,blockquote,h1,h2,h3,h4,h5,h6,figcaption,td,th,button,[role="button"],.crossroads-path,[data-link]';
  const commentSelector = 'ytd-comment-view-model,ytd-comment-renderer';
  const request = value => chrome.runtime.sendMessage(value);
  function foreign(value) {
    if (!/\p{L}/u.test(value)) return false;
    const source = config.sourceLanguage || 'auto', target = config.targetLanguage || 'zh-CN';
    // Mirror the native bypass policy. Han alone cannot distinguish auto-detected
    // Chinese from Japanese, so explicit ja remains eligible for inference.
    if (!target.startsWith('zh') || source.startsWith('zh') || source === 'ja') return true;
    const plain = value.replace(/\{[^{}\r\n]*\}|\[[^\[\]\r\n]*\]|<[^>\r\n]*>/gu, '');
    let han = 0, other = 0;
    for (const character of plain) {
      if (/[\u3040-\u30ff\uac00-\ud7af]/u.test(character)) return true;
      if (/[\u3400-\u9fff]/u.test(character)) han++;
      else if (/\p{L}/u.test(character)) other++;
    }
    return !(han > 0 && (other === 0 || han >= 4 && other <= Math.max(6, han)));
  }
  const youtube = /(^|\.)youtube\.com$/i.test(location.hostname);

  function visible(element) {
    if (!element || element.closest(pruned)) return false;
    const rect = element.getBoundingClientRect();
    // Visible screen plus one screen ahead; scrolling continuously replenishes this window.
    if (!(rect.width > 0 && rect.height > 0 && rect.bottom >= -innerHeight / 2 && rect.top <= innerHeight * 2)) return false;
    for (let parent = element; parent; parent = parent.parentElement) {
      const style = getComputedStyle(parent);
      if (style.display === 'none' || ['hidden', 'collapse'].includes(style.visibility) || Number(style.opacity) === 0) return false;
    }
    return true;
  }
  function chunks(text) {
    const values = [];
    while (text.length) {
      let size = Math.min(1200, text.length);
      if (size < text.length) {
        const prefix = text.slice(0, size);
        const boundary = Math.max(prefix.lastIndexOf('\n'), prefix.lastIndexOf('. '), prefix.lastIndexOf('! '), prefix.lastIndexOf('? '));
        const space = prefix.lastIndexOf(' ');
        if (boundary > 400) size = boundary + 1;
        else if (space > 400) size = space + 1;
        if (/[\uD800-\uDBFF]/.test(text[size - 1])) size--;
      }
      values.push(text.slice(0, size)); text = text.slice(size);
    }
    return values;
  }
  function forget(entry) {
    for (const part of entry.parts || []) segments.delete(part.id);
  }
  function remember(key, translated) {
    if (cache.has(key)) return;
    cache.set(key, translated); cacheSize += key.length + translated.length;
    while (cache.size > 500 || cacheSize > 1_000_000) {
      const [key, value] = cache.entries().next().value;
      cache.delete(key); cacheSize -= key.length + value.length;
    }
  }
  function ignoredIdentity(node, text) {
    if (/^(?:https?:\/\/|www\.)\S+$/i.test(text.trim()) || /^@\S+$/.test(text.trim())) return true;
    return youtube && !!node.parentElement.closest('ytd-comment-view-model #author-text,ytd-comment-renderer #author-text,ytd-comment-view-model #author-comment-badge');
  }
  function bounded(value, limit) {
    value = value.replace(/[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F]/g, ' ');
    if (value.length <= limit) return value;
    const marker = '\n[上下文已节选]';
    let end = limit - marker.length;
    if (/[\uD800-\uDBFF]/.test(value[end - 1])) end--;
    return value.slice(0, end) + marker;
  }
  function scopeFor(node) {
    const element = node.nodeType === Node.ELEMENT_NODE ? node : node.parentElement;
    const comment = youtube && element?.closest(commentSelector);
    if (comment) return { root: comment, scope: 'comment' };
    const game = element?.closest('#passages > .passage:not(.passage-out),tw-story > tw-passage');
    if (game) return { root: game, scope: 'game' };
    const chrome = element?.closest('nav,header,footer,aside');
    if (chrome) return { root: chrome, scope: 'page' };
    const article = element?.closest('article,main,[role="main"]');
    return { root: article || document.body, scope: article ? 'article' : 'page' };
  }
  function blockFor(node, root) {
    const element = node.parentElement;
    const block = element?.closest(blockSelector);
    if (block && root.contains(block)) return block;
    const container = element?.closest('div,section');
    return container && root.contains(container) ? container : root;
  }
  function sourceValue(node) {
    const entry = byNode.get(node);
    if (entry && entry.node === node && records.has(entry.id) && node.nodeValue === entry.translated) return entry.original;
    const owned = clonedSources.get(node);
    return owned && owned.scope === scopeIdentity(node) && node.nodeValue === owned.shown ? owned.source : node.nodeValue || '';
  }
  function contextVisible(element, styleCache) {
    if (!element || element.closest(pruned)) return false;
    for (let parent = element; parent; parent = parent.parentElement) {
      let permitted = styleCache.get(parent);
      if (permitted === undefined) {
        const style = getComputedStyle(parent);
        permitted = style.display !== 'none' && !['hidden', 'collapse'].includes(style.visibility) && Number(style.opacity) !== 0;
        styleCache.set(parent, permitted);
      }
      if (!permitted) return false;
    }
    return true;
  }
  function snapshotFor(node) {
    const { root, scope } = scopeFor(node);
    let snapshot = snapshots.get(root);
    if (snapshot) return snapshot;
    const blocks = [], byText = new WeakMap(), styleCache = new WeakMap();
    const walk = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
      acceptNode(current) {
        if (current.nodeType === Node.TEXT_NODE) return NodeFilter.FILTER_ACCEPT;
        if (scope === 'comment' && current !== root && current.matches(commentSelector)) return NodeFilter.FILTER_REJECT;
        return current.matches(pruned) ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_SKIP;
      },
    });
    let current, count = 0, characters = 0, incomplete = false;
    while ((current = walk.nextNode())) {
      if (++count > 4000 || characters > 60000) { incomplete = true; break; }
      if (current.nodeType !== Node.TEXT_NODE || !contextVisible(current.parentElement, styleCache)) continue;
      const text = sourceValue(current);
      if (!text || ignoredIdentity(current, text)) continue;
      characters += text.length;
      const block = blockFor(current, root);
      let row = blocks.at(-1);
      if (row?.element !== block) { row = { element: block, text: '', index: blocks.length, nodes: [] }; blocks.push(row); }
      const offset = row.text.length;
      row.text += text; row.nodes.push(current); byText.set(current, { row, offset });
    }
    const scopeId = scopeIdentity(node);
    for (const row of blocks) {
      const candidates = (row.element.getAttribute(ownedAttribute) || '').split(',').map(owner => blockOwners.get(owner))
        .filter(memo => memo && memo.scope === scopeId && memo.signature === rowSignature(row.element)
          && memo.source !== row.text && memo.shown === row.text && memo.parts.length === row.nodes.length
          && memo.parts.every((part, index) => row.nodes[index].nodeValue === part.shown));
      if (candidates.length !== 1) continue;
      const memo = candidates[0];
      let offset = 0;
      row.text = memo.source;
      for (let index = 0; index < row.nodes.length; index++) {
        const current = row.nodes[index], part = { ...memo.parts[index], scope: scopeId };
        clonedSources.set(current, part); recoveredNodes.set(current, part);
        byText.set(current, { row, offset }); offset += part.source.length;
      }
      while (recoveredNodes.size > 10000) recoveredNodes.delete(recoveredNodes.keys().next().value);
    }
    identifyRows(scopeId, blocks);
    const page = blocks.map(row => row.text.trim()).join('\n\n') + (incomplete ? '\n[上下文已节选]' : '');
    snapshot = { root, scope, blocks, byText, incomplete, rows: new Map(blocks.map(row => [row.token, row])),
      page: bounded(page, 12000), title: bounded(document.title || '', 256) };
    snapshots.set(root, snapshot);
    return snapshot;
  }
  function contextFor(entry) {
    const snapshot = snapshotFor(entry.node), row = snapshot.byText.get(entry.node)?.row;
    const index = row?.index ?? -1;
    const element = entry.node.parentElement;
    const kind = element?.closest('.speakerName') ? 'name'
      : element?.closest('a,button,[role="button"],.crossroads-path,[data-link]') ? 'choice'
      : element?.closest('[data-speaker],.dialogue,.dialog,.speechText,.speechContent,.chatBubble') ? 'dialogue'
      : snapshot.scope === 'game' ? 'prose' : element?.closest('nav,header,footer,aside') ? 'ui' : 'prose';
    return { title: snapshot.title, scope: snapshot.scope, kind, page: snapshot.page,
      block: bounded(row?.text || entry.original, 4000),
      before: index < 0 ? '' : bounded(snapshot.blocks.slice(Math.max(0, index - 4), index).map(value => value.text.trim()).join('\n'), 2000),
      after: index < 0 ? '' : bounded(snapshot.blocks.slice(index + 1, index + 5).map(value => value.text.trim()).join('\n'), 2000) };
  }
  function identity(original, context) {
    return JSON.stringify([contextProfile, config.sourceLanguage || 'auto', config.targetLanguage || 'zh-CN', context, original]);
  }
  function scopeIdentity(node) {
    const { root, scope } = scopeFor(node);
    if (scope === 'game' && root === passage) return `game:${sceneSerial}`;
    if (!scopeTokens.has(root)) scopeTokens.set(root, ++scopeSerial);
    return `${scope}:${scopeTokens.get(root)}`;
  }
  function displayBlockKey(scope, row) {
    return JSON.stringify([scope, row.token]);
  }
  function rowSignature(element) {
    return JSON.stringify([element.tagName, element.id, element.getAttribute('data-link'),
      element.getAttribute('data-passage'), element.getAttribute('data-sample-id')]);
  }
  function identifyRows(scope, rows) {
    const prior = semanticRows.get(scope), old = prior?.rows || [], used = new Set();
    const byElement = new Map(), oldIndex = new Map();
    for (let index = 0; index < old.length; index++) {
      const row = old[index]; oldIndex.set(row.token, index);
      if (!byElement.has(row.element)) byElement.set(row.element, []);
      byElement.get(row.element).push(row);
    }
    // An existing block keeps its identity even when its original source changes:
    // old results then fail the source check, rather than matching another block.
    for (const row of rows) {
      row.signature = rowSignature(row.element);
      const candidate = byElement.get(row.element)?.shift();
      if (candidate) { row.token = candidate.token; used.add(row.token); }
    }
    // Framework rebuilds may replace the nodes. Recover only unique original
    // block/attribute correspondences in the same logical scope and source order.
    const oldBySource = new Map(), copies = new Map(), nextAnchors = [];
    const matchKey = (signature, source) => JSON.stringify([signature, source]);
    for (const row of old) if (!used.has(row.token)) {
      const key = matchKey(row.signature, row.source);
      if (!oldBySource.has(key)) oldBySource.set(key, []);
      oldBySource.get(key).push(row);
    }
    for (const row of rows) if (!row.token) {
      const key = matchKey(row.signature, row.text); copies.set(key, (copies.get(key) || 0) + 1);
    }
    let next = old.length;
    for (let index = rows.length - 1; index >= 0; index--) {
      nextAnchors[index] = next;
      if (rows[index].token) next = oldIndex.get(rows[index].token);
    }
    let previous = -1;
    for (let index = 0; index < rows.length; index++) {
      const row = rows[index];
      if (row.token) { previous = Math.max(previous, oldIndex.get(row.token)); continue; }
      const key = matchKey(row.signature, row.text), candidates = oldBySource.get(key);
      if (candidates?.length !== 1 || copies.get(key) !== 1) continue;
      const position = oldIndex.get(candidates[0].token);
      if (position <= previous || position >= nextAnchors[index]) continue;
      row.token = candidates[0].token; used.add(row.token); previous = position;
    }
    for (const row of rows) if (!row.token) row.token = String(++rowSerial);
    const value = { rows: rows.map(row => ({ token: row.token, element: row.element, source: row.text, signature: row.signature })) };
    value.size = value.rows.reduce((sum, row) => sum + row.source.length + row.signature.length, 0);
    if (prior) { semanticRowsSize -= prior.size; semanticRows.delete(scope); }
    semanticRows.set(scope, value); semanticRowsSize += value.size;
    while (semanticRows.size > 500 || semanticRowsSize > 2_000_000) {
      const [key, oldValue] = semanticRows.entries().next().value;
      semanticRows.delete(key); semanticRowsSize -= oldValue.size;
    }
  }
  function rememberBlockDisplay(entry) {
    const snapshot = snapshotFor(entry.node), row = snapshot.byText.get(entry.node)?.row;
    if (!row) return;
    const parts = row.nodes.map(node => ({ source: sourceValue(node), shown: node.nodeValue }));
    if (parts.every(part => part.source === part.shown)) return;
    const key = displayBlockKey(scopeIdentity(entry.node), row), old = blockDisplays.get(key);
    const value = { source: row.text, shown: parts.map(part => part.shown).join(''), parts, owner: old?.owner || String(++ownerSerial),
      scope: scopeIdentity(entry.node), signature: rowSignature(row.element) };
    value.size = value.source.length + value.shown.length;
    const owners = new Set((row.element.getAttribute(ownedAttribute) || '').split(',').filter(Boolean));
    owners.add(value.owner); row.element.setAttribute(ownedAttribute, [...owners].join(',')); markedElements.add(row.element);
    while (markedElements.size > 10000) markedElements.delete(markedElements.values().next().value);
    if (old) { blockDisplaySize -= old.size; blockDisplays.delete(key); }
    blockDisplays.set(key, value); blockOwners.set(value.owner, value); blockDisplaySize += value.size;
    while (blockDisplays.size > 500 || blockDisplaySize > 2_000_000) {
      const [oldKey, oldValue] = blockDisplays.entries().next().value;
      blockDisplays.delete(oldKey); blockOwners.delete(oldValue.owner); blockDisplaySize -= oldValue.size;
    }
  }
  function dependencies(entry) {
    const snapshot = snapshotFor(entry.node), location = snapshot.byText.get(entry.node), row = location?.row;
    const rows = snapshot.blocks.filter(value => value.text.trim()), index = rows.indexOf(row);
    const context = contextFor(entry);
    if (!row) {
      // Scope references deliberately stop at 4,000 nodes / 60,000 source
      // characters. A visible target outside that sample still owns a stable
      // node/source identity and must not enter an inference-and-reject loop.
      if (!fallbackRows.has(entry.node)) fallbackRows.set(entry.node, `fallback:${++rowSerial}`);
      const token = fallbackRows.get(entry.node), fallback = { token, text: entry.original, index: 0 };
      return { scope: scopeIdentity(entry.node), kind: context.kind, row: token, source: entry.original, offset: 0,
        before: [], after: [], view: new Map([[token, fallback]]) };
    }
    return { scope: scopeIdentity(entry.node), kind: context.kind, row: row?.token, source: row?.text || entry.original,
      offset: location?.offset || 0,
      before: rows.slice(Math.max(0, index - 4), index).map(value => ({ token: value.token, source: value.text })),
      after: index < 0 ? [] : rows.slice(index + 1, index + 5).map(value => ({ token: value.token, source: value.text })), view: snapshot.rows };
  }
  function captureDependencies({ view, ...value }) {
    // Each request/completed item holds only its own source and up to eight
    // original neighbors. The current row lookup is ephemeral, never cached.
    return value;
  }
  function sameDependencies(old, current) {
    if (!old || old.scope !== current.scope || old.kind !== current.kind || old.row !== current.row
      || old.source !== current.source || old.offset !== current.offset) return false;
    const target = current.view.get(current.row);
    if (!target) return false;
    let previous = -1;
    for (const value of old.before) {
      const row = current.view.get(value.token);
      if (!row || row.text !== value.source || row.index <= previous || row.index >= target.index) return false;
      previous = row.index;
    }
    previous = target.index;
    for (const value of old.after) {
      const row = current.view.get(value.token);
      if (!row || row.text !== value.source || row.index <= previous) return false;
      previous = row.index;
    }
    return true;
  }
  function reuseCompleted(entry, current) {
    for (let index = completed.length - 1; index >= 0; index--) {
      const value = completed[index];
      if (value.original === entry.original && sameDependencies(value.dependencies, current)) return value;
    }
    return null;
  }
  function rememberCompleted(entry) {
    const value = { original: entry.original, translated: entry.translated, dependencies: entry.dependencies };
    // Page references stay in the exact request cache, never duplicated here.
    // Only the bounded nearby source dependencies control display continuity.
    value.size = value.original.length + value.translated.length + value.dependencies.source.length
      + [...value.dependencies.before, ...value.dependencies.after].reduce((sum, row) => sum + row.source.length, 0);
    const previous = completed.findIndex(old => old.original === value.original && old.dependencies.scope === value.dependencies.scope
      && old.dependencies.row === value.dependencies.row && old.dependencies.offset === value.dependencies.offset && old.dependencies.kind === value.dependencies.kind);
    if (previous >= 0) completedSize -= completed.splice(previous, 1)[0].size;
    completed.push(value); completedSize += value.size;
    while (completed.length > 500 || completedSize > 2_000_000) completedSize -= completed.shift().size;
  }
  function referenceEdge(value, limit, keepEnd = false) {
    value = value.replace(/[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F]/g, ' ');
    if (!keepEnd || value.length <= limit) return bounded(value, limit);
    const marker = '[上下文已节选]\n';
    let start = value.length - limit + marker.length;
    if (/[\uDC00-\uDFFF]/.test(value[start])) start++;
    return marker + value.slice(start);
  }
  function partContext(entry, original, start) {
    const context = contextFor(entry), snapshot = snapshotFor(entry.node);
    const location = snapshot.byText.get(entry.node), row = location?.row;
    if (row && start === 0 && original.length === entry.original.length
      && entry.original.trim() === row.text.trim()) return context;
    // A full containing sentence beside a small DOM/long-text fragment can
    // cause the model to translate the whole sentence into each fragment.
    // Exclude that exact DOM row and retain only its source on either side.
    // A sampled-out target was never copied into the bounded page reference.
    // Preserve that explicitly incomplete original background; an otherwise
    // unknown target location stays conservative about duplicated references.
    if (!row) return { ...context, block: '', page: snapshot.incomplete ? snapshot.page : '' };
    const offset = location.offset + start;
    const left = row.text.slice(0, offset).trim(), right = row.text.slice(offset + original.length).trim();
    return { ...context, block: '',
      page: bounded(snapshot.blocks.filter(value => value !== row).map(value => value.text.trim()).join('\n\n'), 12000),
      before: referenceEdge([context.before, left].filter(Boolean).join('\n'), 2000, true),
      after: referenceEdge([right, context.after].filter(Boolean).join('\n'), 2000) };
  }
  function partsFor(entry) {
    let start = 0;
    return chunks(entry.original).map(original => {
      const part = { original, start, context: partContext(entry, original, start) };
      start += original.length;
      return part;
    });
  }
  function prepareEntry(entry) {
    const current = dependencies(entry);
    for (const prior of records.values()) {
      if (prior !== entry && !prior.node.isConnected && prior.original === entry.original
        && prior.parts.some(part => part.pending) && sameDependencies(prior.dependencies, current)) {
        // A known passage may rebuild its DOM during inference. Keep the
        // original part IDs only after exact source/dependency correspondence.
        records.delete(entry.id); prior.node = entry.node; byNode.set(prior.node, prior);
        return;
      }
    }
    if (sameDependencies(entry.dependencies, current) && entry.contextKey) {
      if (entry.translated !== null && entry.node.nodeValue === entry.original) entry.node.nodeValue = entry.translated;
      // Keep the actual request provenance. Newly inserted reference blocks did
      // not produce this translation, so collapsing them must not invalidate it.
      if (entry.translated !== null) rememberBlockDisplay(entry);
      return;
    }
    const reusable = reuseCompleted(entry, current);
    const prepared = partsFor(entry), key = identity(entry.original, [current.scope, prepared.map(part => [part.original, part.context])]);
    if (!reusable && entry.translated !== null && entry.node.nodeValue === entry.translated) entry.node.nodeValue = entry.original;
    forget(entry);
    entry.contextKey = key; entry.dependencies = captureDependencies(current); entry.translated = null; entry.parts = [];
    if (reusable || cache.has(key)) {
      entry.translated = reusable?.translated ?? cache.get(key); entry.node.nodeValue = entry.translated;
      if (reusable) entry.dependencies = reusable.dependencies;
      rememberCompleted(entry); rememberBlockDisplay(entry); return;
    }
    for (const { original, start, context } of prepared) {
      const part = { id: String(++serial), entry, original, start, context, dependencies: entry.dependencies, contextKey: identity(original, context),
        translated: foreign(original) ? null : original, pending: false, failed: false };
      entry.parts.push(part); segments.set(part.id, part);
    }
  }
  function observeNode(node) {
    if (node.isConnected && node.parentElement) snapshotFor(node);
    const text = sourceValue(node);
    if (!node.isConnected || !text || !foreign(text) || text.length > 32000 || ignoredIdentity(node, text) || !visible(node.parentElement)) return;
    let entry = byNode.get(node);
    if (entry?.node !== node) entry = null;
    if (entry && records.has(entry.id)) {
      if (text === entry.translated) return;
      if (text === entry.original) {
        // Expanding a comment can restore its original text on the same node.
        if (entry.translated !== null) node.nodeValue = entry.translated;
        return;
      }
      forget(entry);
    } else {
      entry = { id: String(++serial), node };
      byNode.set(node, entry); records.set(entry.id, entry);
    }
    entry.original = text;
    entry.translated = clonedSources.get(node)?.source === text && node.nodeValue !== text ? node.nodeValue : null;
    entry.parts = []; entry.contextKey = null; entry.dependencies = null;
  }
  function prune() {
    for (const [id, entry] of records) if (!entry.node.isConnected && !entry.parts.some(part => part.pending)) { forget(entry); records.delete(id); }
  }
  function schedule(delay = 50) {
    if (!enabled || blocked || document.hidden || timer !== null) return;
    timer = setTimeout(() => { timer = null; void pump(); }, delay);
  }
  function enqueueRoot(root) {
    if (!root?.isConnected) return;
    if (roots.length >= 64) roots = [document.body];
    else if (!roots.includes(root)) roots.push(root);
  }
  function scan() {
    prune();
    if (records.size >= 10000) { roots = []; walker = null; return; }
    let budget = 400;
    while (budget-- > 0 && records.size < 10000) {
      if (!walker) {
        const root = roots.shift();
        if (!root) break;
        if (!root.isConnected || (root.nodeType === Node.ELEMENT_NODE && root.closest(pruned))) continue;
        if (root.nodeType === Node.TEXT_NODE) { observeNode(root); continue; }
        // Reject whole story/source subtrees, rather than visiting every hidden
        // passage of a multi-megabyte standalone Twine game on each scan.
        walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
          acceptNode(node) {
            if (node.nodeType === Node.TEXT_NODE) return NodeFilter.FILTER_ACCEPT;
            return node.matches(pruned) ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_SKIP;
          },
        });
      }
      const node = walker.nextNode();
      if (!node) { walker = null; continue; }
      observeNode(node);
    }
  }
  function currentPassage() {
    const passages = document.querySelectorAll('#passages > .passage:not(.passage-out),tw-story > tw-passage');
    return passages.length ? passages[passages.length - 1] : null;
  }
  function followPassage() {
    const next = currentPassage();
    const nextKey = next?.getAttribute('data-passage') || next?.getAttribute('name') || next?.id || '';
    if (next === passage && nextKey === passageKey) return;
    const continuation = !!nextKey && nextKey === passageKey && !!passage;
    passage = next;
    passageKey = nextKey;
    if (!continuation) { generation++; sceneSerial++; }
    // A game passage changes without a tab navigation. Discard old results
    // and put the new rendered passage at the front of the same bounded queue.
    if (busy && !continuation) void request({ type: 'contextChanged' }).catch(() => {});
    roots = []; walker = null;
    prune();
    enqueueRoot(document.body);
  }
  function apply(item, expectedGeneration) {
    if (!enabled || generation !== expectedGeneration || typeof item?.text !== 'string' || item.text.length > 16000) return;
    const part = segments.get(item.id), entry = part?.entry;
    if (part?.pending && !entry.node.isConnected) rebindInFlight(entry);
    if (!part?.pending || !entry.node.isConnected || entry.node.nodeValue !== entry.original
      || !sameDependencies(part.dependencies, dependencies(entry))) return;
    part.translated = item.text;
    finishEntry(entry);
  }
  function rebindInFlight(entry) {
    if (!passage || entry.dependencies?.scope !== scopeIdentity(passage)) return;
    const snapshot = snapshotFor(passage), matches = [];
    for (const row of snapshot.blocks) for (const node of row.nodes) {
      if (sourceValue(node) !== entry.original || !visible(node.parentElement)) continue;
      if (sameDependencies(entry.dependencies, dependencies({ node, original: entry.original }))) matches.push(node);
    }
    if (matches.length !== 1) return;
    const node = matches[0], other = byNode.get(node);
    if (other && other !== entry) { forget(other); records.delete(other.id); }
    entry.node = node; byNode.set(node, entry);
  }
  function finishEntry(entry) {
    if (!entry.node.isConnected || entry.node.nodeValue !== entry.original || !visible(entry.node.parentElement)
      || entry.parts.some(p => p.translated === null && !p.failed)) return;
    entry.translated = entry.parts.map(p => p.translated ?? p.original).join('');
    // Never interpret model output as HTML, event handlers, links or executable code.
    entry.node.nodeValue = entry.translated;
    if (entry.parts.every(p => !p.failed)) {
      remember(entry.contextKey, entry.translated); rememberCompleted(entry); rememberBlockDisplay(entry);
    }
  }
  async function pump() {
    if (!enabled || blocked || document.hidden || busy) return;
    scan();
    // Capture original text for the complete rendered scope before applying any
    // translation. Off-screen prose in this passage remains useful reference.
    for (const entry of records.values()) if (entry.node.isConnected && visible(entry.node.parentElement)) prepareEntry(entry);
    const candidates = [...records.values()].filter(e => e.translated === null
      && e.node.isConnected && e.node.nodeValue === e.original && visible(e.node.parentElement))
      .sort((a, b) => a.node.compareDocumentPosition(b.node) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1);
    const batch = [];
    let chars = 0;
    candidateLoop: for (const entry of candidates) {
      finishEntry(entry);
      for (const part of entry.parts) {
        if (part.translated !== null || part.pending || part.failed) continue;
        if (batch.length >= 4 || chars + part.original.length > 12000) break candidateLoop;
        const proposed = [...batch, part].map(value => ({ id: value.id, text: value.original, context: value.context }));
        // A UTF-16 code unit takes at most three UTF-8 bytes. Leave room for
        // native framing/options; a large reference reduces this batch only.
        if (JSON.stringify(proposed).length * 3 > 240000) break candidateLoop;
        batch.push(part); chars += part.original.length;
      }
      if (batch.length >= 4) break;
    }
    if (!batch.length) { if (walker || roots.length) schedule(50); return; }
    const current = generation;
    busy = true;
    for (const part of batch) part.pending = true;
    try {
      const result = await request({ type: 'translate', generation: current, configurationGeneration: config.configurationGeneration,
        items: batch.map(e => ({ id: e.id, text: e.original, context: e.context })) });
      if (current !== generation) return;
      if (!result?.ok) throw new Error(result?.error || '本地翻译未完成。');
      for (const item of result.items || []) apply(item, current);
      for (const part of batch) {
        if (!part.entry.node.isConnected) rebindInFlight(part.entry);
        if (segments.get(part.id) !== part || !part.entry.node.isConnected) continue;
        // Failed or missing items cannot poison the page or retry forever.
        if (!sameDependencies(part.dependencies, dependencies(part.entry))) continue;
        if (part.translated === null) part.failed = true;
        finishEntry(part.entry);
      }
    } catch {
      if (current === generation) {
        // A model/configuration failure must not keep reloading the model in a loop.
        blocked = true;
        for (const part of batch) if (part.translated === null) part.failed = true;
      }
    } finally {
      for (const part of batch) part.pending = false;
      busy = false;
      if (enabled) schedule();
    }
  }
  function stop() {
    enabled = false; blocked = false; generation++;
    clearTimeout(timer); timer = null; observer?.disconnect(); observer = null;
    for (const entry of records.values()) {
      if (entry.translated !== null && entry.node.isConnected && entry.node.nodeValue === entry.translated)
        entry.node.nodeValue = entry.original;
    }
    for (const [node, value] of recoveredNodes) if (node.isConnected && node.nodeValue === value.shown) node.nodeValue = value.source;
    for (const element of document.querySelectorAll(`[${ownedAttribute}]`)) element.removeAttribute(ownedAttribute);
    for (const element of markedElements) element.removeAttribute(ownedAttribute);
    markedElements.clear();
    records.clear(); segments.clear(); roots = []; walker = null; passage = null; snapshots = new WeakMap();
    passageKey = ''; scopeTokens = new WeakMap(); sceneSerial++; completed.length = 0; completedSize = 0;
    blockDisplays.clear(); blockOwners.clear(); blockDisplaySize = 0; clonedSources = new WeakMap(); recoveredNodes.clear();
    semanticRows.clear(); semanticRowsSize = 0;
    fallbackRows = new WeakMap();
    cache.clear(); cacheSize = 0;
  }
  async function start() {
    stop();
    const current = generation;
    const permission = await request({ type: 'hello' });
    if (generation !== current || !permission?.enabled) return;
    config = { ...permission.options, configurationGeneration: permission.configurationGeneration }; enabled = true;
    passage = currentPassage();
    passageKey = passage?.getAttribute('data-passage') || passage?.getAttribute('name') || passage?.id || '';
    observer = new MutationObserver(changes => {
      if (changes.some(change => change.type === 'childList' || ['class', 'data-passage', 'name', 'id'].includes(change.attributeName))) followPassage();
      for (const change of changes) {
        if (change.type === 'characterData') {
          const entry = byNode.get(change.target);
          if (entry?.translated === change.target.nodeValue) continue;
          if (entry && entry.translated === null && entry.original === change.target.nodeValue) continue;
          snapshots.delete(scopeFor(change.target).root);
          enqueueRoot(change.target);
        } else if (change.type === 'childList') {
          snapshots.delete(scopeFor(change.target).root);
          for (const node of change.addedNodes) enqueueRoot(node);
        } else { snapshots.delete(scopeFor(change.target).root); enqueueRoot(change.target); }
      }
      schedule();
    });
    observer.observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true,
      attributeFilter: ['class', 'style', 'hidden', 'aria-hidden', 'aria-expanded', 'collapsed', 'expanded', 'is-expanded', 'open', 'max-number-of-lines', 'data-passage', 'name', 'id'] });
    enqueueRoot(document.body); schedule(0);
  }
  chrome.runtime.onMessage.addListener((msg, sender, reply) => {
    if (sender.id !== chrome.runtime.id) return;
    if (msg.type === 'start') { void start(); reply({ ok: true }); }
    if (msg.type === 'stop') { stop(); reply({ ok: true }); }
    if (msg.type === 'partial') { apply(msg.item, msg.generation); reply({ ok: true }); }
  });
  let scrollTimer = null;
  addEventListener('scroll', () => {
    if (scrollTimer !== null) return;
    scrollTimer = setTimeout(() => { scrollTimer = null; if (enabled) { snapshots = new WeakMap(); enqueueRoot(document.body); schedule(); } }, 150);
  }, { passive: true, capture: true });
  let refreshTimer = null;
  for (const event of ['click', 'resize']) addEventListener(event, () => {
    if (!enabled || refreshTimer !== null) return;
    // Read-more/reply widgets may change only custom attributes or layout.
    refreshTimer = setTimeout(() => {
      refreshTimer = null;
      if (enabled) { snapshots = new WeakMap(); enqueueRoot(document.body); schedule(); }
    }, 150);
  }, { passive: true, capture: true });
  for (const event of ['transitionend', 'animationend']) addEventListener(event, change => {
    if (enabled) { snapshots = new WeakMap(); enqueueRoot(change.target); schedule(); }
  }, { passive: true });
  document.addEventListener('visibilitychange', () => {
    if (!enabled) return;
    if (document.hidden) {
      generation++; blocked = false;
      void request({ type: 'pause' }).catch(() => {});
    } else {
      blocked = false;
      void request({ type: 'resume' }).then(() => { if (enabled) { enqueueRoot(document.body); schedule(); } }).catch(() => {});
    }
  });
  addEventListener('pagehide', () => { if (enabled) void request({ type: 'pause' }).catch(() => {}); });
  void start();
})();
