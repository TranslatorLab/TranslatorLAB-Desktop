// TranslatorLAB · GPL-3.0-only. Local data only. Never evaluate replacements.
(() => {
    "use strict";
    const table = new Map(JSON.parse(document.currentScript.previousElementSibling.textContent));
    const applied = new WeakMap();
    let translated = true;
    const scope = "#passages, #story-caption, #story-menu, #story-subtitle, #story-banner";
    const excluded = "script, style, textarea, input, select, pre, code, template, tw-storydata, [contenteditable], [aria-hidden=true]";
    function replace(node) {
        const parent = node.parentElement;
        const source = node.nodeValue;
        if (!parent || !parent.closest(scope) || parent.closest(excluded)) return;
        const previous = applied.get(node);
        if (previous) {
            if (previous.rendered === source) {
                if (!translated) {
                    applied.delete(node);
                    node.nodeValue = previous.original;
                }
                return;
            }
            // The story rewrote this node between renders. Discard stale text.
            applied.delete(node);
        }
        if (!translated || !source || source.length > 8192) return;
        const key = source.trim().replace(/\s+/gu, " ");
        const value = table.get(key);
        if (typeof value !== "string") return;
        const next = source.slice(0, source.length - source.trimStart().length) +
            value + source.slice(source.trimEnd().length);
        if (next === source) return;
        applied.set(node, {original:source, rendered:next});
        node.nodeValue = next;
    }
    function visit(root) {
        if (root.nodeType === 3) return replace(root);
        if (root.nodeType !== 1 || root.closest(excluded)) return;
        const nodes = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
        for (let current; (current = nodes.nextNode());) replace(current);
    }
    function start() {
        const observer = new MutationObserver(changes => {
            for (const change of changes) {
                if (change.type === "characterData") replace(change.target);
                else for (const node of change.addedNodes) visit(node);
            }
        });
        observer.observe(document.body, {childList: true, subtree: true, characterData: true});
        function refresh() {
            for (const root of document.querySelectorAll(scope)) visit(root);
        }
        document.addEventListener("keydown", event => {
            if (event.defaultPrevented || event.repeat || event.isComposing ||
                !event.ctrlKey || !event.shiftKey || event.altKey || event.metaKey ||
                (event.code !== "KeyL" && event.key?.toLowerCase() !== "l") ||
                event.target?.closest?.("input, textarea, select, [contenteditable]")) return;
            event.preventDefault();
            translated = !translated;
            refresh();
        });
        refresh();
    }
    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start, {once:true});
    else start();
})();
