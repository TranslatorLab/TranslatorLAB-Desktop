// Complete-string UI draws with isolated bitmap ownership, cache, socket and
// timers. The QuestJournal API shape is replayed without loading a game/plugin.
const fs=require('fs'),path=require('path'),vm=require('vm');
function run(request){
  const file=path.join(__dirname,'rpgmaker_screen_fixture.js');
  let fixture=fs.readFileSync(file,'utf8');
  fixture=fixture.replace('    const messageWindow = new context.Window_Message();',String.raw`
    let controlCalls=0,refreshCalls=0,measuredWidth;
    context.Bitmap=function(w=800,h=300){this.width=w;this.height=h;this.fontFace='GameFont';this.fontSize=24;this.draws=[];this.icons=[];};
    context.Bitmap.prototype.clear=function(){this.draws=[];this.icons=[];};
    context.Bitmap.prototype.drawText=function(text,x=0,y=0){if(y>=0&&y<this.height)this.draws.push({text:String(text),x,y});};
    context.Bitmap.prototype.blt=function(bitmap,sx,sy,sw,sh,x,y){if(y>=0&&y<this.height)this.icons.push({id:sx,x,y});};
    context.Bitmap.prototype.fillRect=function(){this.draws.push({text:'[foreign graphic]',x:0,y:0});};
    context.Window_Base.prototype.createContents=function(){this.contents=new context.Bitmap();};
    context.Window_Base.prototype.resetFontSettings=function(){this.contents.fontSize=24;};
    context.Window_Base.prototype.convertEscapeCharacters=function(text){return String(text).replace(/\\/g,'\x1b').replace(/\x1bV\[(\d+)\]/gi,(_,n)=>String(request.variables&&request.variables[n]||0));};
    context.Window_Base.prototype.calcTextHeight=function(){return 32;};
    context.Window_Base.prototype.lineHeight=function(){return 32;};
    context.Window_Base.prototype.processCharacter=function(state){if(state.text[state.index]==='\x1b'){state.index++;const match=/^[A-Za-z]+|^[{}.!|^><$]/.exec(state.text.slice(state.index));const code=match?match[0]:'';state.index+=code.length;const arg=/^\[([^\]]*)\]/.exec(state.text.slice(state.index));if(arg)state.index+=arg[0].length;if(code.toUpperCase()==='I'){this.contents.blt(null,Number(arg[1]),0,32,32,state.x,state.y);state.x+=32;}else if(code.toUpperCase()==='CE')controlCalls++;}else if(state.text[state.index]==='\n'){state.index++;state.y+=32;state.x=state.left;}else{this.contents.drawText(state.text[state.index++],state.x,state.y);state.x+=10;}};
    context.Window_Base.prototype.drawTextEx=function(text,x=0,y=0){const state={index:0,x,y,left:x,text:this.convertEscapeCharacters(text),height:32};while(state.index<state.text.length)this.processCharacter(state);return state.x-x;};
    context.Window_Base.prototype.drawText=function(text,x=0,y=0){this.contents.drawText(text,x,y);return String(text).length*10;};
    context.Window_Command=function(){this._list=[];this.createContents();};context.Window_Command.prototype=Object.create(context.Window_Base.prototype);
    context.Window_Command.prototype.addCommand=function(name,symbol,enabled,ext){this._list.push({name,symbol,enabled,ext});};
    context.Window_QuestData=function(){this.visible=true;this.openness=255;this.origin={x:0,y:48};this._questId=1;this._countdown=9;this.createContents();};
    context.Window_QuestData.prototype=Object.create(context.Window_Base.prototype);context.Window_QuestData.prototype.constructor=context.Window_QuestData;
    context.Window_QuestData.prototype.refresh=function(){refreshCalls++;this.origin.y=0;this._countdown=30;this.createContents();};
    context.Window_QuestData.prototype.drawQuestTextEx=function(text,x,y){if(text){var textState={index:0,x:x,y:y,left:x};textState.text=this.convertEscapeCharacters(text);textState.height=this.calcTextHeight(textState,false);this.resetFontSettings();while(textState.index<textState.text.length){this.processCharacter(textState);}this._allTextHeight=textState.y-y+this.lineHeight();return textState.x-x;}else{return 0;}};
    context.Window_Override=function(){this.visible=true;this.openness=255;this.createContents();};context.Window_Override.prototype=Object.create(context.Window_Base.prototype);
    context.Window_Override.prototype.drawTextEx=function(text,x,y){return context.Window_Base.prototype.drawTextEx.call(this,text,x,y);};
    const uiWindow=new context.Window_QuestData(),overrideWindow=new context.Window_Override(),commandWindow=new context.Window_Command();
    const messageWindow = new context.Window_Message();`);
  fixture=fixture.replace('    connect();', '    connect();uiWindow.createContents();overrideWindow.createContents();context.SceneManager._scene._windowLayer.children.push(uiWindow,overrideWindow);');
  fixture=fixture.replace('        state(operation.label||operation.type);',`
        if(operation.type==='draw')uiWindow[operation.method||'drawQuestTextEx'](operation.text,operation.x||0,operation.y||0);
        if(operation.type==='measure')measuredWidth=uiWindow.drawTextEx(operation.text,0,uiWindow.contents.height);
        if(operation.type==='wordWrapMeasure'){uiWindow._checkWordWrapMode=true;try{uiWindow.drawTextEx(operation.text,0,0);}finally{uiWindow._checkWordWrapMode=false;}}
        if(operation.type==='override')overrideWindow.drawTextEx(operation.text,0,0);
        if(operation.type==='command'){commandWindow.addCommand(operation.text,'category',true,'available');commandWindow.drawTextEx(commandWindow._list[commandWindow._list.length-1].name,0,0);}
        if(operation.type==='clearUi')uiWindow.contents.clear();
        if(operation.type==='replaceBitmap')uiWindow.createContents();
        if(operation.type==='foreignUi')uiWindow.contents.fillRect();
        if(operation.type==='leaveScene')context.SceneManager._scene={_windowLayer:{children:[]}};
        if(operation.type==='hide')uiWindow.visible=false;
        if(operation.type==='setVariable')request.variables[operation.id]=operation.text;
        state(operation.label||operation.type);
        Object.assign(states[states.length-1],{uiPixels:uiWindow.contents.draws.map(d=>d.text).join(''),icons:uiWindow.contents.icons,refreshCalls,controlCalls,measuredWidth,origin:{...uiWindow.origin},countdown:uiWindow._countdown,questId:uiWindow._questId,commandPixels:commandWindow.contents.draws.map(d=>d.text).join(''),commandList:commandWindow._list,overridePixels:overrideWindow.contents.draws.map(d=>d.text).join('')});`);
  const module={exports:{}};vm.runInNewContext(fixture,{require,module,Buffer,console,__dirname},{filename:file});
  return module.exports.runScreenProbe(request);
}
module.exports={run};
if(require.main===module){try{process.stdout.write(JSON.stringify(run(JSON.parse(fs.readFileSync(0,'utf8')))));}catch(error){process.stderr.write(error.stack);process.exitCode=1;}}
