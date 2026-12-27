// Production bridge in an isolated VM: all filesystem/network APIs stay in memory.
const fs = require('fs'), path = require('path'), vm = require('vm'), EventEmitter = require('events');
const bridgePath = path.resolve(__dirname, '../../bridge/rpgmaker/TranslatorLab_RPGMaker.js');
function runProbe(request) {
    request = request || {};
    const root = path.resolve(request.root || './fixtures/virtual-game');
    const cachePath = path.join(root, 'translations.json');
    const files = Object.create(null), intervals = [], timers = [], messages = [], trace = [];
    let revision = 1;
    const normalize = name => path.resolve(String(name)).toLowerCase();
    const cache = {version:5, revision, entries:request.entries || {}, sharedUi:request.sharedUi || {}};
    files[normalize(cachePath)] = Buffer.from(JSON.stringify(cache));
    const fakeFs = {
        statSync(name) {
            const key = normalize(name), buffer = files[key];
            if (buffer) return {size:buffer.length,mtimeMs:revision,isDirectory:()=>false};
            if ([root,path.join(root,'data'),path.join(root,'js')].map(normalize).includes(key))
                return {size:0,mtimeMs:revision,isDirectory:()=>true};
            throw new Error('ENOENT');
        },
        existsSync(name){return !!files[normalize(name)];},
        readFileSync(name,encoding) {const buffer=files[normalize(name)];if(!buffer)throw new Error('ENOENT');return encoding?buffer.toString(encoding):buffer;},
        writeFileSync(name,value){files[normalize(name)]=Buffer.from(value);},
        appendFileSync(name,value){const key=normalize(name);files[key]=Buffer.concat([files[key]||Buffer.alloc(0),Buffer.from(value)]);},
        openSync(name){if(!files[normalize(name)])throw new Error('ENOENT');return normalize(name);},
        readSync(handle,buffer,offset,length,position){return files[handle].copy(buffer,offset,position,position+length);},
        closeSync(){},readdirSync(){return [];}
    };
    class Socket extends EventEmitter {setEncoding(){} write(value){messages.push(JSON.parse(value));}}
    const socket = new Socket();
    const env={EN_CN_LT_PORT:'38123',EN_CN_LT_RPGM_WEB_ROOT:root,EN_CN_LT_SOURCE_LANGUAGE:request.sourceLanguage||'en',
        EN_CN_LT_TARGET_LANGUAGE:request.targetLanguage||'zh-CN',EN_CN_LT_CACHE_PATH:cachePath,EN_CN_LT_DISCOVERY_MODE:'directory',
        EN_CN_LT_FONT_FAMILIES:JSON.stringify(request.fontFamilies||[]),EN_CN_LT_FONT_FAMILY:request.fontFamily||''};
    const context={Buffer,console,process:{pid:123,env},
        require:name=>name==='fs'?fakeFs:name==='net'?{createConnection:()=>socket}:require(name),
        setInterval:callback=>{intervals.push(callback);return {unref(){}};},
        setTimeout:callback=>{timers.push(callback);return 1;},clearTimeout(){},clearInterval(){},
        DataManager:{_databaseFiles:[],onLoad(){},loadMapData(){}},
        Game_Message:function(){this._texts=[];this._choices=[];},Game_Interpreter:function(){},
        Window_Base:function(){},Game_System:function(){}};
    context.Game_Message.prototype.add=function(text){this._texts.push(text);};
    context.Game_Message.prototype.hasText=function(){return this._texts.length>0;};
    context.Game_Message.prototype.setChoices=function(choices,defaultType,cancelType){this._choices=Array.from(choices);this.defaultType=defaultType;this.cancelType=cancelType;};
    context.Game_Interpreter.prototype.command101=function(){while(this._list[this._index+1]&&this._list[this._index+1].code===401){this._index++;context.$gameMessage.add(this._list[this._index].parameters[0]);}};
    context.Game_Interpreter.prototype.command102=function(){const command=this._list[this._index];context.$gameMessage.setChoices(command.parameters[0],command.parameters[1],command.parameters[2]);};
    context.Window_Base.prototype.drawText=function(text){return text;};
    context.Window_Base.prototype.drawTextEx=function(text){return text;};
    if(request.windowDraws) {
        context.Window_Base.prototype.drawActorName=function(actor){return this.drawText(actor.name());};
        context.Window_Base.prototype.drawItemName=function(item){return this.drawText(item.name);};
        context.Window_Command=class extends context.Window_Base {
            addCommand(name,symbol,enabled,ext){return {name,symbol,enabled,ext};}
        };
        context.Window_ChoiceList=class extends context.Window_Command {};
        context.Window_NameBox=class extends context.Window_Base {};
        context.Window_Help=class extends context.Window_Base {};
    }
    context.Window_Base.prototype.standardFontFace=function(){return request.originalFont||'GameFont';};
    context.Game_System.prototype.mainFontFace=function(){return request.originalFont||'GameFont';};
    context.$gameMessage=new context.Game_Message();
    const names={Actors:'$dataActors',Classes:'$dataClasses',Items:'$dataItems',Skills:'$dataSkills',CommonEvents:'$dataCommonEvents',Troops:'$dataTroops',System:'$dataSystem'};
    const documents=JSON.parse(JSON.stringify(request.documents||{}));
    for(const file of Object.keys(documents)) {
        const name=/^Map\d+\.json$/i.test(file)?'$dataMap':names[path.basename(file,'.json')]||'$dataProbe'+context.DataManager._databaseFiles.length;
        context[name]=documents[file];context.DataManager._databaseFiles.push({name,src:file});
    }
    const before=JSON.stringify(documents);
    let source=fs.readFileSync(bridgePath,'utf8');
    source=source.replace('        loadCache();','        root.probeApi={makeEntry,register,addBinding,propertySetter,bindingIsCurrent,applyEntry,translated,cacheKey,buildCacheMaps,reloadCacheIfChanged};\n        loadCache();');
    vm.runInNewContext(source,context,{filename:bridgePath});
    socket.emit('connect');socket.emit('data',JSON.stringify({type:'bridge_reset'})+'\n');
    for(const definition of context.DataManager._databaseFiles) {
        if(/^Map\d+\.json$/i.test(definition.src))context.DataManager.loadMapData(Number(/\d+/.exec(definition.src)[0]));
        context.DataManager.onLoad(context[definition.name]);
    }
    const api=context.probeApi;
    function sampleTrace(sample,index) {
        const kind=sample.kind||'ui',text=sample.text,location=sample.context||'probe:'+index;
        const entry={kind,text,context:location},key=api.cacheKey(kind,text,location),translation=api.translated(entry);
        const legacyKey=api.cacheKey(kind,text,'');
        const candidates=Object.keys(cache.entries).filter(candidate=>{const parts=candidate.split('\x1e');return parts[0]===env.EN_CN_LT_SOURCE_LANGUAGE&&parts[1]===env.EN_CN_LT_TARGET_LANGUAGE&&parts[2]===kind&&parts[parts.length-1]===text;}).map(candidate=>cache.entries[candidate]);
        const distinct=new Set(candidates);
        const disposition=cache.entries[key]?'exact_hit':cache.entries[legacyKey]?'legacy_hit':translation?'unanimous_fallback':distinct.size>1?'ambiguous_miss':'miss';
        const slots=[text],setter=api.propertySetter(slots,0,text,()=>true,kind==='menu'?'choice':kind==='dialogue'?'message':'ordinary');
        const registered=api.register(api.makeEntry(kind,text,location,{},setter));
        const displayed=slots[0];
        slots[0]='__advanced_probe__';
        const lateApplied=setter('__late_translation__');
        const result={index,kind,text,context:location,cacheKey:key,disposition,translation:translation||null,displayed,lateApplied,
            lateBindingRejected:!lateApplied&&slots[0]==='__advanced_probe__',registered:!!registered};
        trace.push(result);return result;
    }
    (request.samples||[]).slice(0,4096).forEach(sampleTrace);
    for(const operation of request.operations||[]) {
        if(operation.type==='message')context.$gameMessage.add(operation.text);
        if(operation.type==='choices')context.$gameMessage.setChoices(operation.choices,operation.defaultType,operation.cancelType);
        if(operation.type==='event') {
            const document=documents[operation.file],list=document.events[operation.eventId].pages[operation.page||0].list;
            const interpreter=new context.Game_Interpreter();interpreter._list=list;interpreter._index=operation.index||0;
            interpreter['command'+list[interpreter._index].code]();
        }
    }
    if(request.nextEntries) {
        cache.entries=request.nextEntries;cache.revision=++revision;files[normalize(cachePath)]=Buffer.from(JSON.stringify(cache));
        intervals.forEach(callback=>callback());
        const pending=timers.splice(0);pending.forEach(callback=>callback());
    }
    const window=new context.Window_Base(),system=new context.Game_System();
    const drawn=(request.drawTexts||[]).map(text=>window.drawText(text));
    const windowDraws=(request.windowDraws||[]).map(({type,text})=>{
        if(type==='actor')return window.drawActorName({name:()=>text});
        if(type==='item')return window.drawItemName({name:text});
        if(type==='help')return new context.Window_Help().drawTextEx(text);
        if(type==='nameBox')return new context.Window_NameBox().drawTextEx(text);
        if(type==='choice' || type==='command') {
            const target=type==='choice'?new context.Window_ChoiceList():new context.Window_Command();
            const row=target.addCommand(text,'original-action',false,71);
            return {...row,drawn:target.drawTextEx(row.name)};
        }
        throw Error('unknown window type');
    });
    const guardSlots=['source'];let active=true;
    const generationGuard=api.propertySetter(guardSlots,0,'source',()=>active,'message');active=false;
    const inactiveApplied=generationGuard('translation');
    return {trace,documentsUnchanged:before===JSON.stringify(documents),documents,texts:context.$gameMessage._texts,
        choices:context.$gameMessage._choices,defaultType:context.$gameMessage.defaultType,cancelType:context.$gameMessage.cancelType,
        drawn,windowDraws,fontFace:window.standardFontFace(),mzFontFace:system.mainFontFace(),inactiveBindingRejected:!inactiveApplied&&guardSlots[0]==='source',
        messages:messages.slice(-1024),network:'in-memory',filesystem:'in-memory',modelInvoked:false};
}
module.exports={runProbe};
if(require.main===module){try{process.stdout.write(JSON.stringify(runProbe(JSON.parse(fs.readFileSync(0,'utf8')))));}catch(error){process.stderr.write(error.stack||String(error));process.exitCode=1;}}
