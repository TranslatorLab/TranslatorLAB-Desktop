// Full production bridge with in-memory presentation-only engine surfaces.
const fs=require('fs'),path=require('path'),vm=require('vm');
function run(request){
  const file=path.join(__dirname,'rpgmaker_screen_fixture.js');
  let fixture=fs.readFileSync(file,'utf8');
  fixture=fixture.replace('Window_Base:function(){},Window_Message:function(){}',
    "Window_Base:function(){this._windowContentsSprite={bitmap:null};this._windowskin={getPixel:(x,y)=>'pixel:'+x+','+y};},Window_Message:function(){context.Window_Base.call(this);}");
  fixture=fixture.replace('    const messageWindow = new context.Window_Message();',`
    const contentsAccess={nativeSets:0,uninitializedSets:0},paletteReads=[];
    // MV Window.contents is an inherited accessor, not a plain data field.
    // Object.create(Window_Base.prototype) has no initialized contents sprite.
    Object.defineProperty(context.Window_Base.prototype,'contents',{get:function(){return this._windowContentsSprite.bitmap;},set:function(value){if(!this._windowContentsSprite)contentsAccess.uninitializedSets++;else contentsAccess.nativeSets++;this._windowContentsSprite.bitmap=value;},configurable:true});
    Object.defineProperty(context.Window_Base.prototype,'windowskin',{get:function(){return this._windowskin;},configurable:true});
    context.Bitmap=function(){this.fontSize=22;this.fontFace='GameFont';this.textColor='white';this.outlineWidth=4;this.outlineColor='black';this.width=800;this.height=300;this.drawn='';this.drawCalls=[];};
    context.Bitmap.prototype.clear=function(){this.drawn='';this.drawCalls=[];};
    context.Bitmap.prototype.drawText=function(text){this.drawn+=text;this.drawCalls.push({text,textColor:this.textColor,outlineColor:this.outlineColor});};
    context.Bitmap.prototype.fillRect=function(){this.drawn+='[foreign graphic]';};
    context.Window_Base.prototype.convertEscapeCharacters=function(text){return String(text).replace(/\\\\/g,'\\x1b').replace(/\\x1bV\\[(\\d+)\\]/gi,(_,n)=>String(variables[n]||0)).replace(/\\x1bN\\[(\\d+)\\]/gi,()=> 'Iroha');};
    context.Window_Base.prototype.drawTextEx=function(text){const value=this.convertEscapeCharacters(text);this.contents.drawText(value);return value;};
    context.Window_Base.prototype.processCharacter=function(state){if(state.text[state.index]==='\\x1b'){state.index++;const match=/^[A-Za-z]+|^[{}.!|^><$]/.exec(state.text.slice(state.index));const code=match?match[0]:'';state.index+=code.length;this.processEscapeCharacter(code,state);}else if(state.text[state.index]==='\\n'){this.processNewLine(state);}else{this.contents.drawText(state.text[state.index++]);}};
    context.Window_Base.prototype.processNewLine=function(state){state.index++;state.x=state.left;state.y+=state.height;};
    context.Window_Base.prototype.processEscapeCharacter=function(code,state){const match=/^\\[[^\\]]*\\]/.exec(state.text.slice(state.index));if(match)state.index+=match[0].length;if(code==='CE')controlCalls++;};
    context.Window_Base.prototype.calcTextHeight=()=>30;
    context.Window_Base.prototype.textColor=function(n){const px=96+(n%8)*12+6,py=144+Math.floor(n/8)*12+6;paletteReads.push([px,py]);return this.windowskin.getPixel(px,py);};
    context.Window_Message.prototype=Object.create(context.Window_Base.prototype);
    if(request.engine==='mz'){
      context.Window_Base.prototype.createTextBuffer=function(rtl){return rtl?'RTL:':'';};
      context.Window_Base.prototype.flushTextState=function(state){
        if(state.drawing&&state.buffer)this.contents.drawText(state.buffer);
        state.outputWidth=Math.max(state.outputWidth,state.buffer.length);
        state.buffer=this.createTextBuffer(state.rtl);
      };
      context.Window_Base.prototype.processCharacter=function(state){
        const c=state.text[state.index++];
        if(c==='\\n'){this.flushTextState(state);state.x=state.startX;state.y+=state.height;}
        else state.buffer+=c;
      };
      context.Window_Message.prototype.newLineX=function(state){
        if(!(state.width>0)||state.startY!==0||state.outputHeight!==0||state.outputWidth!==0)
          throw Error('invalid MZ text state');
        return state.rtl?state.width-4:4;
      };
    }
    const variables={20:request.variable||'Learn'};let controlCalls=0;
    const uiWindow=new context.Window_Base();uiWindow.contents=new context.Bitmap();
    context.Sprite_Picture=function(){};
    context.Sprite_Picture.prototype._processText=function(){};
    context.Sprite_Picture.prototype._processCharacter=function(){};
    context.Sprite_Picture.prototype.makeDynamicBitmap=function(){this.renders=(this.renders||0)+1;this.rendered=this.dTextInfo.value;this.bitmap=new context.Bitmap();this.bitmap.drawText(this.dTextInfo.value);};
    const picture={_name:'picture1',dTextInfo:{value:'Energy used: 2',size:24,align:0,realTime:true,usingVariables:[162]}};
    let currentPicture=picture;const sprite=new context.Sprite_Picture();sprite.visible=true;sprite.picture=()=>currentPicture;sprite.dTextInfo=picture.dTextInfo;
    context.probe={uiWindow,sprite,picture,variables,controlCalls:()=>controlCalls,setPicture:value=>{currentPicture=value;sprite.dTextInfo=value.dTextInfo;}};
    const messageWindow = new context.Window_Message();messageWindow.contents=new context.Bitmap();messageWindow.pause=true;
    const nativeMessageBitmap=messageWindow.contents,nativeContentsSprite=messageWindow._windowContentsSprite,nativeWindowskin=messageWindow.windowskin;
    context.Window_Message.prototype.updateMessage=function(){if(!this._textState||this._textState.index>=this._textState.text.length)return false;this._textState.index=this._textState.text.length;this.processEscapeCharacter('CE',{text:'[7]',index:0});return true;};
    context.Window_Message.prototype.startInput=function(){this.inputCalls=(this.inputCalls||0)+1;this.inputActive=context.$gameMessage._choices.length>0;return this.inputActive;};
    context.Window_Message.prototype.startPause=function(){this.pause=true;this._waitCount=10;};
    context.Window_Message.prototype.onEndOfText=function(){if(!this.startInput())this.startPause();this._textState=null;};`);
  fixture=fixture.replace("context.Window_Message.prototype.startMessage=function(){this.starts++;this._textState={text:context.$gameMessage.allText(),index:0};};", "context.Window_Message.prototype.startMessage=function(){this.starts++;this.contents.clear();this._textState={text:this.convertEscapeCharacters(context.$gameMessage.allText()),index:7};};");
  fixture=fixture.replace("if(operation.type==='ui')new context.Window_Base().drawText(operation.text);", "if(operation.type==='ui')uiWindow.drawTextEx(operation.text);");
  fixture=fixture.replace("        state(operation.label||operation.type);",`
        if(operation.type==='replaceText'){context.$gameMessage._texts=Array.from(operation.texts);messageWindow.startMessage();}
        if(operation.type==='replaceSlot'){context.$gameMessage._texts[operation.index]=operation.text;messageWindow.startMessage();}
        if(operation.type==='replaceChoices'){context.$gameMessage._choices=Array.from(operation.choices);messageWindow.startMessage();}
        if(operation.type==='clearUi')uiWindow.contents.clear();
        if(operation.type==='foreignUi')uiWindow.contents.fillRect();
        if(operation.type==='nativeUpdate')messageWindow.updateMessage();
        if(operation.type==='nativeEnd'){messageWindow._textState.index=messageWindow._textState.text.length;messageWindow.onEndOfText();}
        if(operation.type==='nullCursor')messageWindow._textState=null;
        if(operation.type==='clearMessageBitmap')messageWindow.contents.clear();
        if(operation.type==='editTextWithoutStart')context.$gameMessage._texts[operation.index]=operation.text;
        if(operation.type==='variable')variables[20]=operation.text;
        if(operation.type==='dynamic')sprite.makeDynamicBitmap();
        if(operation.type==='changePicture')context.probe.setPicture({_name:'picture2',dTextInfo:{value:operation.text,originalValue:operation.originalValue,size:24}});
        state(operation.label||operation.type);
        Object.assign(states[states.length-1],{messagePixels:messageWindow.contents.drawn,messageDrawCalls:messageWindow.contents.drawCalls.map(call=>({...call})),messageFont:{fontFace:messageWindow.contents.fontFace,fontSize:messageWindow.contents.fontSize,textColor:messageWindow.contents.textColor,outlineWidth:messageWindow.contents.outlineWidth,outlineColor:messageWindow.contents.outlineColor},messageNativeText:messageWindow._textState&&messageWindow._textState.text,messageIndex:messageWindow._textState&&messageWindow._textState.index,pause:messageWindow.pause,wait:messageWindow._waitCount,inputCalls:messageWindow.inputCalls||0,inputActive:messageWindow.inputActive,controlCalls,uiPixels:uiWindow.contents.drawn,picturePixels:sprite.rendered,pictureRenders:sprite.renders||0});`);
  fixture=fixture.replace('    return {states,texts:', '    return {probeContents:{...contentsAccess,sameBitmap:messageWindow.contents===nativeMessageBitmap,sameSprite:messageWindow._windowContentsSprite===nativeContentsSprite,sameWindowskin:messageWindow.windowskin===nativeWindowskin},probePaletteReads:paletteReads,probeGamePicture:JSON.parse(JSON.stringify(picture)),currentPictureSource:currentPicture.dTextInfo.value,probeVariable20:variables[20],states,texts:');
  const module={exports:{}};
  vm.runInNewContext(fixture,{require,module,Buffer,console,__dirname},{filename:file});
  return module.exports.runScreenProbe(request);
}
module.exports={run};
if(require.main===module){try{process.stdout.write(JSON.stringify(run(JSON.parse(fs.readFileSync(0,'utf8')))));}catch(error){process.stderr.write(error.stack);process.exitCode=1;}}
