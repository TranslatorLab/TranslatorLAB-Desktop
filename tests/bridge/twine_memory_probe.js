// Only run TranslatorLAB's fixed renderer, using synthetic nodes and a local table.
"use strict";
const assert=require("node:assert/strict");
const vm=require("node:vm");
const fs=require("node:fs");
const path=require("node:path");
const runtime=fs.readFileSync(path.resolve(__dirname,"../../bridge/twine/captions.js"),"utf8");
let observe,keydown;
function element(visible,excluded=false){
    return {nodeType:1, closest(selector){return selector.includes("#passages")?visible:excluded;},children:[]};
}
function text(root,nodeValue){
    const node={nodeType:3,parentElement:root,nodeValue};
    root.children.push(node);
    return node;
}
const passage=element(true);
const link=element(true);
link.dataset={passage:"Scene-7"};
const action=()=>7;
link.onclick=action;
const label=text(link,"  Move  forward  ");
const line=text(passage,"Hello");
const editor=text(element(true,true),"Hello");
const outside=text(element(false),"Hello");
const unknown=text(passage,"Hello reader");
const table=[["Hello","你好"],["Move forward","前进"],["前进","avoid recursion"],["Other","<b>literal</b>"]];
const document={
    currentScript:{previousElementSibling:{textContent:JSON.stringify(table)}},
    readyState:"complete",body:element(false),
    addEventListener(type,callback){assert.equal(type,"keydown");keydown=callback;},
    querySelectorAll(){return [passage,link];},
    createTreeWalker(root){let i=0;return {nextNode(){return root.children[i++];}};}
};
class MutationObserver{
    constructor(callback){observe=callback;}
    observe(node,options){assert.equal(node,document.body);assert.ok(options.characterData && options.childList && options.subtree);}
}
vm.runInNewContext(runtime,{document,MutationObserver,NodeFilter:{SHOW_TEXT:4}},{timeout:1000});
assert.equal(line.nodeValue,"你好");
assert.equal(label.nodeValue,"  前进  ");
assert.equal(link.dataset.passage,"Scene-7");
assert.equal(link.onclick,action);
assert.equal(unknown.nodeValue,"Hello reader");
observe([{type:"characterData",target:label},{type:"childList",addedNodes:[editor,outside]}]);
assert.equal(label.nodeValue,"  前进  ");
assert.equal(editor.nodeValue,"Hello");
assert.equal(outside.nodeValue,"Hello");
const later=element(true);
const dynamic=text(later,"Hello");
observe([{type:"childList",addedNodes:[later]}]);
assert.equal(dynamic.nodeValue,"你好");
dynamic.nodeValue="Other";
observe([{type:"characterData",target:dynamic}]);
assert.equal(dynamic.nodeValue,"<b>literal</b>");
function toggle(extra={}) {
    let handled=false;
    keydown({code:"KeyL", ctrlKey:true, shiftKey:true, target:passage,
        preventDefault(){handled=true;}, ...extra});
    return handled;
}
for (const opt of [{repeat:true},{altKey:true},{metaKey:true},{isComposing:true},{ctrlKey:false},
    {shiftKey:false},{code:"KeyP"},{defaultPrevented:true},{target:editor.parentElement}]) {
    assert.equal(toggle(opt),false);
}
assert.equal(toggle(),true);
assert.equal(label.nodeValue,"  Move  forward  ");
assert.equal(line.nodeValue,"Hello");
const added=text(passage,"Other");
observe([{type:"childList",addedNodes:[added]},{type:"characterData",target:label}]);
assert.equal(added.nodeValue,"Other");
toggle();
assert.equal(added.nodeValue,"<b>literal</b>");
line.nodeValue="story edit";
toggle();
assert.equal(line.nodeValue,"story edit");
assert.equal(added.nodeValue,"Other");
for(let i=0;i<100;i++){
    toggle();
    assert.equal(label.nodeValue,"  前进  ");
    toggle();
    assert.equal(label.nodeValue,"  Move  forward  ");
    assert.equal(link.dataset.passage,"Scene-7");
    assert.equal(link.onclick,action);
}
console.log("Twine: 100 hotkey cycles, stale nodes, editors and dynamic text OK");
console.log("Twine: initial render, links, controls, observer and inert replacements OK");
