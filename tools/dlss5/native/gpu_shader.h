#pragma once
#include <GL/glext.h>
#include <stdexcept>
#include <cstdio>

inline void GpuGlCheck(FeedGl& gl,const char* stage){
 const GLenum error=FeedGlDrainErrors(&gl);
 if(error!=GL_NO_ERROR){char code[32];snprintf(code,sizeof(code)," (GL 0x%04X)",unsigned(error));throw std::runtime_error(std::string(stage)+code);}
}
struct GpuShader {
 PFNGLCREATESHADERPROC CreateShader{}; PFNGLSHADERSOURCEPROC ShaderSource{}; PFNGLCOMPILESHADERPROC CompileShader{};
 PFNGLGETSHADERIVPROC GetShaderiv{}; PFNGLGETSHADERINFOLOGPROC GetShaderInfoLog{}; PFNGLDELETESHADERPROC DeleteShader{};
 PFNGLCREATEPROGRAMPROC CreateProgram{}; PFNGLATTACHSHADERPROC AttachShader{}; PFNGLLINKPROGRAMPROC LinkProgram{};
 PFNGLGETPROGRAMIVPROC GetProgramiv{}; PFNGLGETPROGRAMINFOLOGPROC GetProgramInfoLog{}; PFNGLDELETEPROGRAMPROC DeleteProgram{};
 PFNGLUSEPROGRAMPROC UseProgram{}; PFNGLGETUNIFORMLOCATIONPROC GetUniformLocation{}; PFNGLUNIFORM1IPROC Uniform1i{};
 PFNGLGENVERTEXARRAYSPROC GenVertexArrays{}; PFNGLBINDVERTEXARRAYPROC BindVertexArray{}; PFNGLDELETEVERTEXARRAYSPROC DeleteVertexArrays{};
 PFNGLACTIVETEXTUREPROC ActiveTexture{}; PFNGLGENSAMPLERSPROC GenSamplers{}; PFNGLBINDSAMPLERPROC BindSampler{};
 PFNGLSAMPLERPARAMETERIPROC SamplerParameteri{}; PFNGLDELETESAMPLERSPROC DeleteSamplers{};
 GLuint program=0,vao=0,sampler=0; GLint mode=-1;
 void init(){
#define LOAD(name) name=reinterpret_cast<decltype(name)>(wglGetProcAddress("gl" #name));if(!name)throw std::runtime_error("missing gl" #name)
  LOAD(CreateShader);LOAD(ShaderSource);LOAD(CompileShader);LOAD(GetShaderiv);LOAD(GetShaderInfoLog);LOAD(DeleteShader);
  LOAD(CreateProgram);LOAD(AttachShader);LOAD(LinkProgram);LOAD(GetProgramiv);LOAD(GetProgramInfoLog);LOAD(DeleteProgram);
  LOAD(UseProgram);LOAD(GetUniformLocation);LOAD(Uniform1i);LOAD(GenVertexArrays);LOAD(BindVertexArray);LOAD(DeleteVertexArrays);
  LOAD(ActiveTexture);LOAD(GenSamplers);LOAD(BindSampler);LOAD(SamplerParameteri);LOAD(DeleteSamplers);
#undef LOAD
  const char* vs="#version 330 core\nout vec2 uv; void main(){ vec2 p=vec2((gl_VertexID<<1)&2,gl_VertexID&2); uv=p; gl_Position=vec4(p*2.0-1.0,0.0,1.0);}";
  // Stabilize the enhancement residual only where the original source and its
  // neighbours are stable. Do not blend old RGB across moving silhouettes.
  // NR itself still resets: zero motion guides are not real motion vectors.
  const char* fs=R"GLSL(#version 330 core
in vec2 uv; out vec4 value;
uniform sampler2D rgbTex; uniform sampler2D alphaTex;
uniform sampler2D previousSource; uniform sampler2D previousOutput;
uniform int toStraight;
float difference(vec4 a,vec4 b){return max(max(abs(a.r-b.r),abs(a.g-b.g)),max(abs(a.b-b.b),abs(a.a-b.a)));}
void main(){
 vec4 c=texture(rgbTex,uv);
 if(toStraight==2){value=c;return;}
 if(toStraight==1){value=vec4(c.a>0.0?clamp(c.rgb/c.a,0.0,1.0):vec3(0.0),c.a);return;}
 vec4 source=texture(alphaTex,uv);vec3 color=c.rgb;
 if(toStraight==3){
  vec4 priorSource=texture(previousSource,uv),priorOutput=texture(previousOutput,uv);
  vec2 stepUV=1.0/vec2(textureSize(alphaTex,0));
  float delta=difference(source,priorSource);
  for(int i=0;i<4;i++){
   vec2 d=(i==0?vec2(2,0):i==1?vec2(-2,0):i==2?vec2(0,2):vec2(0,-2))*stepUV;
   delta=max(delta,difference(texture(alphaTex,uv+d),texture(previousSource,uv+d)));
  }
  float confidence=(1.0-smoothstep(0.012,0.065,delta))*step(0.98,priorOutput.a)*step(0.98,source.a);
  vec3 priorColor=priorOutput.rgb/max(priorOutput.a,0.001);
  vec3 residual=color-source.rgb,oldResidual=priorColor-priorSource.rgb;
  // Bounded residual correction damps NR brightness drift while retaining
  // actual source lighting changes. Cut/reset clears history at submission.
  color=clamp(color+clamp(oldResidual-residual,vec3(-0.10),vec3(0.10))*confidence*0.82,0.0,1.0);
 }
 value=vec4(color*source.a,source.a);
})GLSL";
  auto compile=[&](GLenum type,const char* text){GLuint s=CreateShader(type);ShaderSource(s,1,&text,nullptr);CompileShader(s);GLint ok=0;GetShaderiv(s,GL_COMPILE_STATUS,&ok);if(!ok){char log[512]{};GetShaderInfoLog(s,sizeof(log),nullptr,log);DeleteShader(s);throw std::runtime_error(std::string("shader compile: ")+log);}return s;};
  GLuint v=compile(GL_VERTEX_SHADER,vs),f=0;try{f=compile(GL_FRAGMENT_SHADER,fs);}catch(...){DeleteShader(v);throw;}
  program=CreateProgram();AttachShader(program,v);AttachShader(program,f);LinkProgram(program);DeleteShader(v);DeleteShader(f);GLint ok=0;GetProgramiv(program,GL_LINK_STATUS,&ok);if(!ok)throw std::runtime_error("shader link");
  GLint old=0;glGetIntegerv(GL_CURRENT_PROGRAM,&old);UseProgram(program);Uniform1i(GetUniformLocation(program,"rgbTex"),0);Uniform1i(GetUniformLocation(program,"alphaTex"),1);Uniform1i(GetUniformLocation(program,"previousSource"),2);Uniform1i(GetUniformLocation(program,"previousOutput"),3);mode=GetUniformLocation(program,"toStraight");UseProgram(old);
  GenVertexArrays(1,&vao);GenSamplers(1,&sampler);SamplerParameteri(sampler,GL_TEXTURE_MIN_FILTER,GL_NEAREST);SamplerParameteri(sampler,GL_TEXTURE_MAG_FILTER,GL_NEAREST);SamplerParameteri(sampler,GL_TEXTURE_WRAP_S,GL_CLAMP_TO_EDGE);SamplerParameteri(sampler,GL_TEXTURE_WRAP_T,GL_CLAMP_TO_EDGE);
 }
 void close(){if(program&&DeleteProgram)DeleteProgram(program);if(vao&&DeleteVertexArrays)DeleteVertexArrays(1,&vao);if(sampler&&DeleteSamplers)DeleteSamplers(1,&sampler);program=vao=sampler=0;}
 void draw(FeedGl& gl,GLuint fbo,GLuint src,GLuint alpha,GLuint dst,int w,int h,int operation,GLuint previousSource=0,GLuint previousOutput=0){
  // Every exit must restore the game's GL state, including a failed draw. The
  // engine caches these bindings and does not rebind all of them every frame.
  {
  FeedGlStateGuard fg(&gl);GLint oldProgram=0,oldVao=0,active=0,viewport[4]{},tex[4]{},samp[4]{},polygon[2]{};GLboolean mask[4]{};
  glGetIntegerv(GL_CURRENT_PROGRAM,&oldProgram);glGetIntegerv(GL_VERTEX_ARRAY_BINDING,&oldVao);glGetIntegerv(GL_ACTIVE_TEXTURE,&active);glGetIntegerv(GL_VIEWPORT,viewport);glGetIntegerv(GL_POLYGON_MODE,polygon);glGetBooleanv(GL_COLOR_WRITEMASK,mask);
  const GLenum caps[]={GL_BLEND,GL_DEPTH_TEST,GL_STENCIL_TEST,GL_CULL_FACE,GL_DITHER,GL_RASTERIZER_DISCARD,GL_COLOR_LOGIC_OP,GL_SAMPLE_ALPHA_TO_COVERAGE,GL_SAMPLE_COVERAGE};
  GLboolean enabled[9];for(int i=0;i<9;i++)enabled[i]=glIsEnabled(caps[i]);
  for(int i=0;i<4;i++){ActiveTexture(GL_TEXTURE0+i);glGetIntegerv(GL_TEXTURE_BINDING_2D,&tex[i]);glGetIntegerv(GL_SAMPLER_BINDING,&samp[i]);}ActiveTexture(active);
  GpuGlCheck(gl,"saving game shader state");
  auto restore=[&]{BindVertexArray(oldVao);UseProgram(oldProgram);for(int i=0;i<4;i++){ActiveTexture(GL_TEXTURE0+i);glBindTexture(GL_TEXTURE_2D,tex[i]);BindSampler(i,samp[i]);}ActiveTexture(active);glViewport(viewport[0],viewport[1],viewport[2],viewport[3]);glColorMask(mask[0],mask[1],mask[2],mask[3]);glPolygonMode(GL_FRONT_AND_BACK,polygon[0]);for(int i=0;i<9;i++){if(enabled[i])glEnable(caps[i]);else glDisable(caps[i]);}};
  try{
  for(int i=0;i<9;i++)glDisable(caps[i]);
  const GLuint sources[4]={src,alpha,previousSource?previousSource:alpha,previousOutput?previousOutput:src};
  for(int i=0;i<4;i++){if(sources[i]==dst)throw std::runtime_error("shader destination aliases sampled texture");ActiveTexture(GL_TEXTURE0+i);BindSampler(i,sampler);glBindTexture(GL_TEXTURE_2D,sources[i]);}
  GpuGlCheck(gl,"binding enhancement textures");
  gl.BindFramebuffer(GL_DRAW_FRAMEBUFFER,fbo);gl.FramebufferTexture2D(GL_DRAW_FRAMEBUFFER,GL_COLOR_ATTACHMENT0,GL_TEXTURE_2D,dst,0);gl.DrawBuffer(GL_COLOR_ATTACHMENT0);
  GLenum completeness=gl.CheckFramebufferStatus(GL_DRAW_FRAMEBUFFER);GpuGlCheck(gl,"attaching enhancement destination");
  if(completeness!=GL_FRAMEBUFFER_COMPLETE){char detail[64];snprintf(detail,sizeof(detail),"destination framebuffer incomplete (0x%04X)",unsigned(completeness));throw std::runtime_error(detail);}
  glViewport(0,0,w,h);glColorMask(GL_TRUE,GL_TRUE,GL_TRUE,GL_TRUE);glPolygonMode(GL_FRONT_AND_BACK,GL_FILL);UseProgram(program);Uniform1i(mode,operation);BindVertexArray(vao);glDrawArrays(GL_TRIANGLES,0,3);
  GpuGlCheck(gl,"drawing enhancement destination");
  // Do not leave an engine-owned texture attached to a long-lived private FBO.
  gl.FramebufferTexture2D(GL_DRAW_FRAMEBUFFER,GL_COLOR_ATTACHMENT0,GL_TEXTURE_2D,0,0);
  }catch(...){gl.BindFramebuffer(GL_DRAW_FRAMEBUFFER,fbo);gl.FramebufferTexture2D(GL_DRAW_FRAMEBUFFER,GL_COLOR_ATTACHMENT0,GL_TEXTURE_2D,0,0);restore();throw;}
  restore();GpuGlCheck(gl,"restoring game shader state");
  }
  GpuGlCheck(gl,"restoring game framebuffer state");
 }
};
