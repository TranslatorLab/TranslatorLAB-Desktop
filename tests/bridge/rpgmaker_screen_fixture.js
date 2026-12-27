// Production bridge in a VM. Only the bridge source is read from disk; every
// game file, telemetry write, timer and socket used by it is isolated in memory.
const fs = require('fs'), path = require('path'), vm = require('vm');
const {EventEmitter} = require('events');

function packetBudgetProbe(bridge) {
    // This is a protocol-shaped synthetic metadata boundary, not a claim that
    // a real native page or slot layout can attain this exact maximum size.
    const source = fs.readFileSync(bridge, 'utf8'), limit = 384 * 1024;
    const entries = Array.from({length:64}, (_, index) => ({kind:'dialogue',text:'文'.repeat(700),
        context:'界'.repeat(1200),location:'rpgm:budget:'+index,speaker_key:'',speaker_display:''}));
    const payload = {screen_id:'rpgm:budget:1',screen_revision:1,entries};
    let remaining = limit - Buffer.byteLength(JSON.stringify(payload),'utf8');
    if (remaining < 0) throw new Error('Synthetic starting payload must be below the boundary');
    for (const entry of entries) {const count=Math.min(remaining,2048-entry.context.length);entry.context+='X'.repeat(count);remaining-=count;}
    if (remaining !== 0) throw new Error('Synthetic context budget must fit the exact boundary');
    const screen = {id:payload.screen_id,dirty:true,timer:null,textEntries:entries.map(entry=>({
        entry:{...entry,node_id:entry.location},setter:()=>true})),choiceEntries:[]};
    const packets=[],statuses=[],rows=[];
    const context = {Buffer,MAX_SCREEN_ENTRIES:64,MAX_SCREEN_TEXT_LENGTH:50000,MAX_SCREEN_JSON_BYTES:limit,
        MAX_RUNTIME_PROGRESS_BYTES:4*1024*1024,messageSnapshotRevision:0,sequence:0,
        root:{$gameMessage:{}},directoryMode:true,runtimeProgressPath:'virtual',
        ensureMessageScreen:()=>screen,bindingIsCurrent:()=>true,clearTimeout(){},
        reconcileMessageScreen(){},
        progressField(value,maximum,rejectControls){value=String(value||'').trim();return value.length>maximum||value.includes('\0')||rejectControls&&/[\x00-\x1f\x7f-\x9f]/.test(value)?null:value;},
        status:value=>statuses.push(value),send:value=>{packets.push(value);return true;},
        fs:{existsSync:()=>false,appendFileSync(name,value){rows.push(value);}}};
    const start=source.indexOf('    function flushMessageScreen(force) {');
    const end=source.indexOf('\n    function pruneUiProgressState',start);
    if(start<0||end<0)throw new Error('Production flush function not found');
    vm.runInNewContext(source.slice(start,end)+'\nflushMessageScreen(false);',context,{filename:bridge});
    return {syntheticProtocolMetadata:true,actualNativePageMaximumValidated:false,
        payloadBytes:Buffer.byteLength(JSON.stringify(payload),'utf8'),
        completeFrameBytes:Buffer.byteLength(JSON.stringify({type:'capture_screen',id:'1',...payload}),'utf8'),
        limit,packet:packets[0],emittedFrameBytes:Buffer.byteLength(JSON.stringify(packets[0]),'utf8'),
        fileSnapshot:JSON.parse(Buffer.from(rows[0].trim().split('\t')[2],'base64').toString('utf8')),
        statuses,filesystem:'in-memory',network:'in-memory',modelInvoked:false};
}

function runScreenProbe(request) {
    request = request || {};
    const bridge = request.bridgePath || path.resolve(__dirname, '../../bridge/rpgmaker/TranslatorLab_RPGMaker.js');
    if (request.packetBudgetProbe) return packetBudgetProbe(bridge);
    const root = path.resolve('./fixtures/virtual-game');
    const cachePath = path.join(root, 'translations.json');
    const files = new Map(), timers = new Map(), intervals = [], messages = [], states = [];
    const key = value => path.resolve(String(value)).toLowerCase();
    let revision = 1, nextTimer = 0, currentSocket, addCalls = 0, clearCalls = 0;
    let appendFails = !!request.appendFails;
    function installCache(entries) {
        revision++;
        files.set(key(cachePath), Buffer.from(JSON.stringify({version:5,revision,entries:entries || {},sharedUi:{}})));
    }
    installCache(request.entries);
    const fakeFs = {
        statSync(name) {
            const bytes = files.get(key(name));
            if (bytes) return {size:bytes.length,mtimeMs:revision,isDirectory:()=>false};
            if ([root,path.join(root,'data'),path.join(root,'js')].some(item=>key(item)===key(name)))
                return {size:0,mtimeMs:revision,isDirectory:()=>true};
            throw new Error('ENOENT');
        },
        existsSync:name=>files.has(key(name)),
        readFileSync(name, encoding) {const bytes=files.get(key(name));if(!bytes)throw new Error('ENOENT');return encoding?bytes.toString(encoding):bytes;},
        appendFileSync(name,value) {if(appendFails)throw new Error('controlled append failure');const p=key(name);files.set(p,Buffer.concat([files.get(p)||Buffer.alloc(0),Buffer.from(value)]));},
        truncateSync(name,size) {files.set(key(name),(files.get(key(name))||Buffer.alloc(0)).slice(0,size));},
        openSync(name) {if(!files.has(key(name)))throw new Error('ENOENT');return key(name);},
        readSync(handle,buffer,offset,length,position) {return files.get(handle).copy(buffer,offset,position,position+length);},
        closeSync(){}, readdirSync(){return [];}
    };
    class Socket extends EventEmitter {
        setEncoding(){}
        write(value) {messages.push(JSON.parse(value));}
    }
    const context = {
        Buffer,console,process:{pid:123,env:{EN_CN_LT_PORT:'38123',EN_CN_LT_RPGM_WEB_ROOT:root,
            EN_CN_LT_SOURCE_LANGUAGE:request.sourceLanguage||'en',EN_CN_LT_TARGET_LANGUAGE:'zh-CN',
            EN_CN_LT_CACHE_PATH:cachePath,EN_CN_LT_DISCOVERY_MODE:'directory'}},
        require:name=>name==='fs'?fakeFs:name==='net'?{createConnection(){currentSocket=new Socket();return currentSocket;}}:require(name),
        setTimeout(callback) {timers.set(++nextTimer,callback);return nextTimer;},
        clearTimeout:id=>timers.delete(id),setInterval(callback){intervals.push(callback);return{unref(){}};},clearInterval(){},
        DataManager:{_databaseFiles:[],onLoad(){},loadMapData(){}},
        Game_Message:function(){this.clear();},Game_Interpreter:function(){this._branch={};},
        Window_Base:function(){},Window_Message:function(){},Window_ScrollText:function(){}
    };
    const message = context.Game_Message.prototype;
    message.clear=function(){clearCalls++;this._texts=[];this._choices=[];this._scrollMode=false;this._scrollSpeed=2;this._scrollNoFast=false;return 'native-clear';};
    message.add=function(text){addCalls++;this._texts.push(text);return 'native-add';};
    message.addText=function(text){this.add(request.wordWrap?'<WordWrap>'+text:text);};
    message.allText=function(){return this._texts.join('\n');};
    message.hasText=function(){return this._texts.length>0;};
    message.setChoices=function(choices,defaultType,cancelType){this._choices=Array.from(choices);this.defaultType=defaultType;this.cancelType=cancelType;return 'native-choices';};
    message.setChoiceCallback=function(callback){this._choiceCallback=callback;};
    message.setScroll=function(speed,noFast){this._scrollMode=true;this._scrollSpeed=speed;this._scrollNoFast=noFast;};
    message.scrollMode=function(){return this._scrollMode;};
    const interpreter = context.Game_Interpreter.prototype;
    interpreter.nextEventCode=function(){const command=this._list[this._index+1];return command?command.code:0;};
    interpreter.currentCommand=function(){return this._list[this._index];};
    interpreter.setupChoices=function(params){context.$gameMessage.setChoices(Array.from(params[0]),params[2]||0,params[1]);context.$gameMessage.setChoiceCallback(value=>this._branch[0]=value);};
    interpreter.command101=function(){
        while(this.nextEventCode()===401 || request.engine==='yep' && (request.rows||4)>4 && this.nextEventCode()===101){
            this._index++;
            if(this.currentCommand().code===401)context.$gameMessage.addText(this.currentCommand().parameters[0]);
            if(request.engine==='yep' && context.$gameMessage._texts.length>=(request.rows||4))break;
        }
        if(this.nextEventCode()===102){this._index++;this.setupChoices(this.currentCommand().parameters);}
        this._index++;return false;
    };
    interpreter.command102=function(){this.setupChoices(this.currentCommand().parameters);this._index++;return false;};
    interpreter.command105=function(){
        const params=this.currentCommand().parameters;context.$gameMessage.setScroll(params[0],params[1]);
        while(this.nextEventCode()===405){this._index++;context.$gameMessage.add(this.currentCommand().parameters[0]);}
        this._index++;return false;
    };
    context.Window_Base.prototype.drawText=function(text){return text;};
    context.Window_Base.prototype.drawTextEx=function(text){return text;};
    const messageWindow = new context.Window_Message();
    messageWindow.starts=0;
    context.Window_Message.prototype.startMessage=function(){this.starts++;this._textState={text:context.$gameMessage.allText(),index:0};};
    const choiceWindow={refreshes:0,refresh(){this.refreshes++;}};
    messageWindow._choiceWindow=choiceWindow;
    const scrollWindow = new context.Window_ScrollText();
    Object.assign(scrollWindow,{_text:null,origin:{x:0,y:0},height:400,starts:0,refreshes:0});
    context.Window_ScrollText.prototype.startMessage=function(){this.starts++;this._text=context.$gameMessage.allText();this.refresh();};
    context.Window_ScrollText.prototype.refresh=function(){this.refreshes++;this.origin.y=-this.height;};
    context.SceneManager={_scene:{_messageWindow:messageWindow,_scrollTextWindow:scrollWindow,
        _windowLayer:{children:[messageWindow,choiceWindow,scrollWindow]}}};
    if(request.engine==='mz') {
        delete messageWindow._choiceWindow;
        context.SceneManager._scene._choiceListWindow=choiceWindow;
    }
    context.$gameMessage=new context.Game_Message();
    const documents=JSON.parse(JSON.stringify(request.documents||{})), originalDocuments=JSON.stringify(documents);
    vm.runInNewContext(fs.readFileSync(bridge,'utf8'),context,{filename:bridge});
    function connect(){currentSocket.emit('connect');currentSocket.emit('data',JSON.stringify({type:'bridge_reset'})+'\n');}
    connect();
    function drain(){let count=0;while(timers.size){const pending=Array.from(timers);timers.clear();for(const [,callback]of pending)callback();if(++count>20)throw new Error('unbounded timer queue');}}
    function load(file){context.$dataMap=documents[file];context.DataManager.loadMapData(Number(/\d+/.exec(file)[0]));context.DataManager.onLoad(context.$dataMap);}
    function state(label){states.push({label,texts:Array.from(context.$gameMessage._texts),choices:Array.from(context.$gameMessage._choices),
        captures:messages.filter(item=>item.type==='capture_screen').map(item=>JSON.parse(JSON.stringify(item))),
        rendered:messageWindow._textState&&messageWindow._textState.text,scrollText:scrollWindow._text,scrollOrigin:{...scrollWindow.origin},
        scrollStarts:scrollWindow.starts,scrollRefreshes:scrollWindow.refreshes,messageStarts:messageWindow.starts,
        choiceRefreshes:choiceWindow.refreshes,
        defaultType:context.$gameMessage.defaultType,cancelType:context.$gameMessage.cancelType});}
    for(const operation of request.operations||[]){
        if(operation.type==='event'){
            load(operation.file);const item=new context.Game_Interpreter();item._list=documents[operation.file].events[operation.eventId].pages[operation.page||0].list;item._index=operation.index||0;
            item['command'+item.currentCommand().code]();context.lastInterpreter=item;
        }
        if(operation.type==='add')context.$gameMessage.add(operation.text);
        if(operation.type==='choices')context.$gameMessage.setChoices(operation.choices,operation.defaultType,operation.cancelType);
        if(operation.type==='clear')context.$gameMessage.clear();
        if(operation.type==='start')messageWindow.startMessage();
        if(operation.type==='startScroll')scrollWindow.startMessage();
        if(operation.type==='scrollPosition')Object.assign(scrollWindow.origin,operation.origin);
        if(operation.type==='drain')drain();
        if(operation.type==='cache'){installCache(operation.entries);intervals.forEach(callback=>callback());if(operation.drain!==false)drain();}
        if(operation.type==='appendFailure')appendFails=operation.value;
        if(operation.type==='reconnect'){currentSocket.destroyed=true;currentSocket.emit('close');drain();connect();}
        if(operation.type==='ui')new context.Window_Base().drawText(operation.text);
        if(operation.type==='choiceCallback')context.$gameMessage._choiceCallback(operation.value);
        state(operation.label||operation.type);
    }
    if(request.drainAtEnd!==false)drain();
    const progress=(files.get(key(path.join(root,'runtime-progress.tsv')))||Buffer.alloc(0)).toString('utf8').split('\n').filter(Boolean);
    return {states,texts:Array.from(context.$gameMessage._texts),choices:Array.from(context.$gameMessage._choices),messages,progress,
        snapshots:progress.filter(line=>line.startsWith('v2\tscreen\t')).map(line=>JSON.parse(Buffer.from(line.split('\t')[2],'base64').toString('utf8'))),
        documentsUnchanged:originalDocuments===JSON.stringify(documents),messageOwnFields:Object.keys(context.$gameMessage),
        addCalls,clearCalls,choiceBranch:context.lastInterpreter&&context.lastInterpreter._branch,
        scroll:{text:scrollWindow._text,origin:scrollWindow.origin,starts:scrollWindow.starts,refreshes:scrollWindow.refreshes},
        rendered:messageWindow._textState&&messageWindow._textState.text,filesystem:'in-memory',network:'in-memory',modelInvoked:false};
}
module.exports={runScreenProbe};
if(require.main===module){try{process.stdout.write(JSON.stringify(runScreenProbe(JSON.parse(fs.readFileSync(0,'utf8')))));}catch(error){process.stderr.write(error.stack||String(error));process.exitCode=1;}}
