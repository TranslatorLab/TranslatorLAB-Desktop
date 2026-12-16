// Local x64 carrier for the installed community worker's v1 shared-resource IPC.
// The helper owns/starts/reaps the worker and verifies its NR evidence separately.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi1_4.h>
#include <GL/gl.h>
#include <atomic>
#include <thread>
#include <mutex>
#include <string>
#include <sstream>
#include <stdexcept>
#include <algorithm>
#include <cstring>
#include "feed_gl.h"
#include "feed_ipc_v1.h"
#include "gpu_transport.h"
#include "gpu_shader.h"

namespace {
void require(bool ok,const char* message){if(!ok)throw std::runtime_error(message);}
void checked(HRESULT hr,const char* message){if(FAILED(hr)){char code[32];snprintf(code,sizeof(code)," (0x%08lx)",(unsigned long)hr);throw std::runtime_error(std::string(message)+code);}}
template<class T>void release(T*& value){if(value){value->Release();value=nullptr;}}
void copy_text(char* out,uint32_t cap,const std::string& text){if(out&&cap){size_t n=std::min<size_t>(cap-1,text.size());memcpy(out,text.data(),n);out[n]=0;}}
std::string json_text(const std::string& in){std::string out;for(unsigned char c:in){if(c=='"'||c=='\\'){out+='\\';out+=c;}else if(c>=32)out+=c;else out+=' ';}return out;}
uint64_t luid_value(LUID id){return (uint64_t(uint32_t(id.HighPart))<<32)|id.LowPart;}
ID3D12Device* make_device(uint64_t wanted){
 IDXGIFactory4* factory=nullptr;IDXGIAdapter1* adapter=nullptr;ID3D12Device* dev=nullptr;
 checked(CreateDXGIFactory1(__uuidof(IDXGIFactory4),(void**)&factory),"DXGI factory");LUID id{DWORD(wanted),LONG(wanted>>32)};
 HRESULT r=factory->EnumAdapterByLuid(id,__uuidof(IDXGIAdapter1),(void**)&adapter);factory->Release();checked(r,"matching GPU adapter");r=D3D12CreateDevice(adapter,D3D_FEATURE_LEVEL_11_0,__uuidof(ID3D12Device),(void**)&dev);adapter->Release();checked(r,"D3D12 device");return dev;
}
struct Session {
 enum {Failed=-1,Connecting=0,Idle=1,Queued=2,Working=3,Complete=4,Stopped=5};
 FeedGl gl{};GpuShader shader;HGLRC context=nullptr;DWORD thread=0,worker_pid=0;
 uint32_t width=0,height=0,timeout=20000;uint64_t adapter_luid=0;
 ID3D12Device* dev=nullptr;ID3D12Resource* resource[4]{};ID3D12Fence *input=nullptr,*output=nullptr;
 HANDLE shared[4]{},hin=nullptr,hout=nullptr,stop=nullptr,job=nullptr;
 std::atomic<HANDLE> pipe{INVALID_HANDLE_VALUE};std::wstring pipe_name;std::thread worker;
 GLuint texture[4]{},memory[4]{},sem_in=0,sem_out=0,fbo=0;
 std::atomic<int> state{Connecting};std::atomic<uint64_t> submitted{0},completed{0},fence_value{0},sequence{0};
 GLuint last_source=0,history[2]{};uint32_t reset=1,temporal_flags=0;bool history_valid=false;
 std::atomic<uint64_t> process_us{0};uint64_t queued_at=0;std::mutex error_lock;std::string error;
 GLenum inherited_gl_error=GL_NO_ERROR;uint64_t inherited_gl_errors=0;
 std::atomic<uint64_t> observed_output{0};std::atomic<long> removed_reason{S_OK};
 ~Session(){shutdown();}
 bool current()const{return thread==GetCurrentThreadId()&&context&&context==wglGetCurrentContext();}
 void fail(const std::string& message){std::lock_guard<std::mutex> lock(error_lock);if(error.empty())error=message;state.store(Failed,std::memory_order_release);if(stop)SetEvent(stop);}
 std::string error_text(){std::lock_guard<std::mutex> lock(error_lock);return error;}
 uint64_t completion(const char* stage){
  // One snapshot: never compare two independently sampled fence values.
  const uint64_t value=output->GetCompletedValue();observed_output.store(value);
  const HRESULT reason=dev->GetDeviceRemovedReason();removed_reason.store(reason);
  if(value==UINT64_MAX||FAILED(reason)){
   char detail[192];snprintf(detail,sizeof(detail),"%s: GPU device unavailable (0x%08lx), fence=%llu expected=%llu",stage,(unsigned long)reason,(unsigned long long)value,(unsigned long long)fence_value.load());
   throw std::runtime_error(detail);
  }
  return value;
 }
 void begin_gl_operation(){
  // The GL context also belongs to Ren'Py. Keep pre-existing errors separate
  // from this carrier's stage checks instead of misreporting them as copy errors.
  GLenum previous=FeedGlDrainErrors(&gl);if(previous!=GL_NO_ERROR){inherited_gl_error=previous;++inherited_gl_errors;}
 }
 void check_texture(GLuint name,const char* stage){
  require(name&&glIsTexture(name),"engine texture was released before GPU transfer");
  GLint old=0,w=0,h=0;glGetIntegerv(GL_TEXTURE_BINDING_2D,&old);glBindTexture(GL_TEXTURE_2D,name);
  glGetTexLevelParameteriv(GL_TEXTURE_2D,0,GL_TEXTURE_WIDTH,&w);glGetTexLevelParameteriv(GL_TEXTURE_2D,0,GL_TEXTURE_HEIGHT,&h);glBindTexture(GL_TEXTURE_2D,old);
  GpuGlCheck(gl,stage);if(w!=int(width)||h!=int(height)){std::ostringstream detail;detail<<stage<<": texture "<<name<<" is "<<w<<"x"<<h<<", expected "<<width<<"x"<<height;throw std::runtime_error(detail.str());}
 }
 void init(const wchar_t* name,DWORD expected,uint32_t w,uint32_t h,uint32_t ms){
  context=wglGetCurrentContext();thread=GetCurrentThreadId();require(context,"a current WGL context is required");require(expected!=0,"expected worker PID is required");
  require(w>=16&&h>=16&&w<=8192&&h<=8192&&uint64_t(w)*h<=16777216,"texture dimensions exceed the bounded GPU budget");
  std::wstring wanted=L"\\\\.\\pipe\\dlss5-feed."+std::to_wstring(GetCurrentProcessId());require(name&&wanted==name,"pipe must belong to this authenticated client PID");
  worker_pid=expected;pipe_name=name;width=w;height=h;timeout=std::clamp(ms,1000u,30000u);
  require(FeedGlLoad(&gl),gl.missing);using GetLuid=void(APIENTRY*)(GLenum,GLubyte*);auto get_luid=reinterpret_cast<GetLuid>(wglGetProcAddress("glGetUnsignedBytevEXT"));require(get_luid,"GL device LUID query unavailable");
  LUID id{};get_luid(0x9599,reinterpret_cast<GLubyte*>(&id));require(FeedGlDrainErrors(&gl)==0,"GL device LUID query failed");adapter_luid=luid_value(id);dev=make_device(adapter_luid);
  const DXGI_FORMAT dx[4]={DXGI_FORMAT_R8G8B8A8_UNORM,DXGI_FORMAT_R8G8B8A8_UNORM,DXGI_FORMAT_R32_FLOAT,DXGI_FORMAT_R16G16_FLOAT};
  const GLenum gf[4]={GL_RGBA8,GL_RGBA8,GL_R32F,GL_RG16F};
  for(int i=0;i<4;i++){
   D3D12_HEAP_PROPERTIES hp{};hp.Type=D3D12_HEAP_TYPE_DEFAULT;D3D12_RESOURCE_DESC d{};d.Dimension=D3D12_RESOURCE_DIMENSION_TEXTURE2D;d.Width=w;d.Height=h;d.DepthOrArraySize=1;d.MipLevels=1;d.Format=dx[i];d.SampleDesc.Count=1;d.Flags=D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS|D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET|(i==1?D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS:D3D12_RESOURCE_FLAG_NONE);
   checked(dev->CreateCommittedResource(&hp,D3D12_HEAP_FLAG_SHARED,&d,D3D12_RESOURCE_STATE_COMMON,nullptr,__uuidof(ID3D12Resource),(void**)&resource[i]),"shared GPU texture");checked(dev->CreateSharedHandle(resource[i],nullptr,GENERIC_ALL,nullptr,&shared[i]),"texture shared handle");
   // Khronos EXT_external_objects_win32 rev10: dedicated resource size is ignored.
   require(FeedGlImportImage(&gl,shared[i],0,w,h,gf[i],&texture[i],&memory[i]),"D3D12 texture import into GL");
  }
  gl.GenFramebuffers(1,&fbo);shader.init();
  // Two bounded local textures: straight source and premultiplied enhanced
  // output. They belong to this context and are released with the carrier.
  {GLint old=0,unpack=0;auto bindBuffer=reinterpret_cast<PFNGLBINDBUFFERPROC>(wglGetProcAddress("glBindBuffer"));require(bindBuffer,"missing GL buffer binding");glGetIntegerv(GL_TEXTURE_BINDING_2D,&old);glGetIntegerv(GL_PIXEL_UNPACK_BUFFER_BINDING,&unpack);bindBuffer(GL_PIXEL_UNPACK_BUFFER,0);gl.GenTextures(2,history);
   for(GLuint t:history){glBindTexture(GL_TEXTURE_2D,t);glTexParameteri(GL_TEXTURE_2D,GL_TEXTURE_MIN_FILTER,GL_NEAREST);glTexParameteri(GL_TEXTURE_2D,GL_TEXTURE_MAG_FILTER,GL_NEAREST);glTexParameteri(GL_TEXTURE_2D,GL_TEXTURE_WRAP_S,GL_CLAMP_TO_EDGE);glTexParameteri(GL_TEXTURE_2D,GL_TEXTURE_WRAP_T,GL_CLAMP_TO_EDGE);glTexImage2D(GL_TEXTURE_2D,0,GL_RGBA8,w,h,0,GL_RGBA,GL_UNSIGNED_BYTE,nullptr);}glBindTexture(GL_TEXTURE_2D,old);bindBuffer(GL_PIXEL_UNPACK_BUFFER,unpack);}
  {FeedGlStateGuard guard(&gl);struct ClearState{GLfloat color[4];GLboolean mask[4];ClearState(){glGetFloatv(GL_COLOR_CLEAR_VALUE,color);glGetBooleanv(GL_COLOR_WRITEMASK,mask);}~ClearState(){glClearColor(color[0],color[1],color[2],color[3]);glColorMask(mask[0],mask[1],mask[2],mask[3]);}} clearState;glColorMask(GL_TRUE,GL_TRUE,GL_TRUE,GL_TRUE);
   for(int i=0;i<4;i++){gl.BindFramebuffer(GL_DRAW_FRAMEBUFFER,fbo);gl.FramebufferTexture2D(GL_DRAW_FRAMEBUFFER,GL_COLOR_ATTACHMENT0,GL_TEXTURE_2D,texture[i],0);gl.DrawBuffer(GL_COLOR_ATTACHMENT0);require(gl.CheckFramebufferStatus(GL_DRAW_FRAMEBUFFER)==GL_FRAMEBUFFER_COMPLETE,"guide framebuffer incomplete");glClearColor(i==2?1.f:0.f,0,0,0);glClear(GL_COLOR_BUFFER_BIT);}}
  require(FeedGlDrainErrors(&gl)==0,"GL resource initialization failed");stop=CreateEventW(nullptr,TRUE,FALSE,nullptr);job=CreateEventW(nullptr,FALSE,FALSE,nullptr);require(stop&&job,"worker events");worker=std::thread([this]{run();});
 }
 bool stopping()const{return stop&&WaitForSingleObject(stop,0)==WAIT_OBJECT_0;}
 void transfer(void* bytes,DWORD size,bool write){
  OVERLAPPED ov{};ov.hEvent=CreateEventW(nullptr,TRUE,FALSE,nullptr);require(ov.hEvent,"IPC event");HANDLE p=pipe.load();DWORD done=0;BOOL ok=write?WriteFile(p,bytes,size,&done,&ov):ReadFile(p,bytes,size,&done,&ov);
  if(!ok&&GetLastError()==ERROR_IO_PENDING){HANDLE events[2]={stop,ov.hEvent};DWORD wait=WaitForMultipleObjects(2,events,FALSE,timeout);if(wait==WAIT_OBJECT_0+1)ok=GetOverlappedResult(p,&ov,&done,FALSE);else{CancelIoEx(p,&ov);GetOverlappedResult(p,&ov,&done,TRUE);CloseHandle(ov.hEvent);throw std::runtime_error(wait==WAIT_TIMEOUT?"native IPC timeout":"native IPC cancelled");}}
  CloseHandle(ov.hEvent);require(ok&&done==size,write?"native IPC write failed":"native IPC read failed");
 }
 void run(){try{
  auto end=GetTickCount64()+timeout;while(!stopping()&&GetTickCount64()<end){HANDLE p=CreateFileW(pipe_name.c_str(),GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,FILE_FLAG_OVERLAPPED,nullptr);if(p!=INVALID_HANDLE_VALUE){pipe.store(p);break;}WaitForSingleObject(stop,10);}require(pipe.load()!=INVALID_HANDLE_VALUE,"native worker pipe unavailable");
  ULONG actual=0;require(GetNamedPipeServerProcessId(pipe.load(),&actual)&&actual==worker_pid,"native worker PID mismatch");FeedHello hello{FEED_IPC_MAGIC,1,GetCurrentProcessId()};transfer(&hello,sizeof(hello),true);FeedHelloAck ha{};transfer(&ha,sizeof(ha),false);require(ha.magic==FEED_IPC_MAGIC&&ha.version==1,"native worker protocol is not v1");
  FeedBuild b{};b.width=width;b.height=height;b.color_fmt=b.output_fmt=DXGI_FORMAT_R8G8B8A8_UNORM;b.flags_override=-1;b.mv_scale_x=b.mv_scale_y=1;for(int i=0;i<4;i++)b.tex[i]=uintptr_t(shared[i]);unsigned char message[1+sizeof(b)];message[0]='B';memcpy(message+1,&b,sizeof(b));transfer(message,sizeof(message),true);FeedBuildAck ack{};transfer(&ack,sizeof(ack),false);hin=(HANDLE)(uintptr_t)ack.fence_in;hout=(HANDLE)(uintptr_t)ack.fence_out;require(ack.ok==1&&ack.ngx_result==1,"native feature build failed");
  checked(dev->OpenSharedHandle(hin,__uuidof(ID3D12Fence),(void**)&input),"input shared fence");checked(dev->OpenSharedHandle(hout,__uuidof(ID3D12Fence),(void**)&output),"output shared fence");require(!stopping(),"native initialization cancelled");state.store(Idle,std::memory_order_release);
  while(!stopping()){
   HANDLE events[2]={stop,job};if(WaitForMultipleObjects(2,events,FALSE,INFINITE)!=WAIT_OBJECT_0+1)break;if(state.load(std::memory_order_acquire)!=Queued)continue;state.store(Working,std::memory_order_release);
   FeedFrameMsg frame{fence_value.load(),reset};unsigned char msg[1+sizeof(frame)];msg[0]='F';memcpy(msg+1,&frame,sizeof(frame));transfer(msg,sizeof(msg),true);end=GetTickCount64()+timeout;
   while(!stopping()&&completion("GPU completion")<frame.n&&GetTickCount64()<end)WaitForSingleObject(stop,1);
   if(stopping())break;require(completion("GPU completion")>=frame.n,"native GPU frame timeout");process_us.store((GetTickCount64()-queued_at)*1000);completed.fetch_add(1);int expected=Working;state.compare_exchange_strong(expected,Complete,std::memory_order_release);
  }
 }catch(const std::exception& e){if(!stopping())fail(e.what());}catch(...){if(!stopping())fail("native worker unexpected failure");}
 }
 bool import_fences(){if(sem_in&&sem_out)return true;sem_in=FeedGlImportFence(&gl,hin);sem_out=FeedGlImportFence(&gl,hout);return sem_in&&sem_out;}
 int submit(GLuint src,uint64_t seq,uint32_t reset_value){
  require(current(),"submit called from a different GL context/thread");int s=state.load(std::memory_order_acquire);if(s==Failed)return -1;if(s!=Idle)return 0;begin_gl_operation();require(src&&src!=texture[0]&&seq>sequence.load(),"source texture or sequence invalid");require(import_fences(),"GL fence import failed");GpuGlCheck(gl,"importing GPU fences");
  check_texture(src,"validating source texture");
  require((reset_value&~3u)==0,"unknown temporal submit flags");temporal_flags=reset_value;if((reset_value&1u)||!(reset_value&2u))history_valid=false;
  shader.draw(gl,fbo,src,src,texture[0],width,height,1);GpuGlCheck(gl,"premultiplied input pass");uint64_t n=fence_value.load()+1;FeedGlSignal(&gl,sem_in,n,texture,4);GpuGlCheck(gl,"signalling input fence");last_source=src;sequence.store(seq);fence_value.store(n);reset=1;queued_at=GetTickCount64();submitted.fetch_add(1);state.store(Queued,std::memory_order_release);SetEvent(job);return 1;
 }
 int poll(GLuint dst,uint64_t* seq){
  require(current(),"poll called from a different GL context/thread");int s=state.load(std::memory_order_acquire);if(s==Failed)return -1;if(s!=Complete)return 0;begin_gl_operation();uint64_t n=fence_value.load();
  if(completion("GPU result copy")<n){require(GetTickCount64()-queued_at<timeout,"completed fence regressed or timed out");return 0;}
  FeedGlWait(&gl,sem_out,n,texture,4);GpuGlCheck(gl,"waiting output fence");if(dst){require(dst!=texture[0]&&dst!=texture[1]&&dst!=last_source&&dst!=history[0]&&dst!=history[1],"destination cannot alias source/shared resources");check_texture(dst,"validating destination texture");
   shader.draw(gl,fbo,texture[1],texture[0],dst,width,height,(temporal_flags&2u)&&history_valid?3:0,history[0],history[1]);
   if(temporal_flags&2u){shader.draw(gl,fbo,texture[0],texture[0],history[0],width,height,2);shader.draw(gl,fbo,dst,dst,history[1],width,height,2);history_valid=true;}
  }else history_valid=false;GpuGlCheck(gl,"premultiplied output pass");if(seq)*seq=sequence.load();state.store(Idle,std::memory_order_release);return 1;
 }
 void shutdown(){
  if(stop)SetEvent(stop);HANDLE p=pipe.load();if(p!=INVALID_HANDLE_VALUE)CancelIoEx(p,nullptr);if(worker.joinable())worker.join();p=pipe.exchange(INVALID_HANDLE_VALUE);if(p!=INVALID_HANDLE_VALUE)CloseHandle(p);
  if(current()&&gl.ok){shader.close();if(sem_in)gl.DeleteSemaphoresEXT(1,&sem_in);if(sem_out)gl.DeleteSemaphoresEXT(1,&sem_out);if(fbo)gl.DeleteFramebuffers(1,&fbo);gl.DeleteTextures(4,texture);gl.DeleteTextures(2,history);gl.DeleteMemoryObjectsEXT(4,memory);}sem_in=sem_out=fbo=0;memset(texture,0,sizeof(texture));memset(memory,0,sizeof(memory));memset(history,0,sizeof(history));history_valid=false;
  release(input);release(output);for(int i=0;i<4;i++){release(resource[i]);if(shared[i])CloseHandle(shared[i]);shared[i]=nullptr;}release(dev);if(hin)CloseHandle(hin);if(hout)CloseHandle(hout);hin=hout=nullptr;if(stop)CloseHandle(stop);if(job)CloseHandle(job);stop=job=nullptr;
 }
};
struct Verifier{ID3D12Device* dev=nullptr;ID3D12Fence* fence=nullptr;~Verifier(){release(fence);release(dev);}};
}
uint32_t dlss5_gpu_abi_version(){return 2;}
void* dlss5_gpu_create(const wchar_t* pipe,uint32_t pid,uint32_t w,uint32_t h,uint32_t ms,char* error,uint32_t capacity){Session* s=nullptr;try{s=new Session;s->init(pipe,pid,w,h,ms);copy_text(error,capacity,"");return s;}catch(const std::exception&e){copy_text(error,capacity,e.what());delete s;return nullptr;}catch(...){copy_text(error,capacity,"native initialization failed");delete s;return nullptr;}}
int dlss5_gpu_submit(void* handle,uint32_t src,uint64_t seq,uint32_t reset){if(!handle)return -1;auto*s=(Session*)handle;try{return s->submit(src,seq,reset);}catch(const std::exception&e){s->fail(e.what());return -1;}catch(...){s->fail("native submit failed");return -1;}}
int dlss5_gpu_poll(void* handle,uint32_t dst,uint64_t* seq){if(!handle)return -1;auto*s=(Session*)handle;try{return s->poll(dst,seq);}catch(const std::exception&e){s->fail(e.what());return -1;}catch(...){s->fail("native poll failed");return -1;}}
int dlss5_gpu_status(void* handle,char* json,uint32_t capacity){
 if(!handle)return -1;auto*s=(Session*)handle;
 try{
  int state=s->state.load(std::memory_order_acquire);std::ostringstream o;
  o<<"{\"abiVersion\":2,\"state\":"<<state<<",\"ready\":"<<(state>=1&&state<=4?"true":"false")
   <<",\"workerPid\":"<<s->worker_pid<<",\"clientPid\":"<<GetCurrentProcessId()
   <<",\"width\":"<<s->width<<",\"height\":"<<s->height<<",\"submitted\":"<<s->submitted.load()
   <<",\"completed\":"<<s->completed.load()<<",\"processUs\":"<<s->process_us.load()
   <<",\"temporalHistoryBytes\":"<<(uint64_t(s->width)*s->height*8)<<",\"temporalCorrection\":true"
   <<",\"lastSequence\":"<<s->sequence.load()<<",\"internalFenceValue\":"<<s->fence_value.load()
   <<",\"fenceValue\":"<<s->fence_value.load()<<",\"fenceOutHandle\":"<<(state>=1?uintptr_t(s->hout):0)
   <<",\"adapterLuid\":"<<s->adapter_luid<<",\"cpuPixelReadbacks\":0,\"premultipliedAlpha\":true"
   <<",\"inheritedGlErrors\":"<<s->inherited_gl_errors<<",\"lastInheritedGlError\":"<<s->inherited_gl_error
   <<",\"observedOutputFence\":"<<s->observed_output.load()<<",\"deviceRemovedReason\":"<<s->removed_reason.load()
   <<",\"error\":\""<<json_text(s->error_text())<<"\"}";
  std::string text=o.str();copy_text(json,capacity,text);return capacity>text.size()?1:0;
 }catch(...){return -1;}
}
int dlss5_gpu_destroy(void* handle){if(!handle)return 0;auto*s=(Session*)handle;int result=s->current()?0:2;delete s;return result;}
void* dlss5_gpu_verifier_create(uint32_t pid,uint64_t fence,uint64_t adapter,char* error,uint32_t capacity){Verifier*v=nullptr;HANDLE process=nullptr,local=nullptr;try{require(pid&&fence,"verifier PID and fence required");process=OpenProcess(PROCESS_DUP_HANDLE,FALSE,pid);require(process,"verifier cannot open authenticated client");require(DuplicateHandle(process,(HANDLE)(uintptr_t)fence,GetCurrentProcess(),&local,0,FALSE,DUPLICATE_SAME_ACCESS),"verifier cannot duplicate fence");CloseHandle(process);process=nullptr;v=new Verifier;v->dev=make_device(adapter);checked(v->dev->OpenSharedHandle(local,__uuidof(ID3D12Fence),(void**)&v->fence),"verifier cannot open D3D12 fence");CloseHandle(local);copy_text(error,capacity,"");return v;}catch(const std::exception&e){copy_text(error,capacity,e.what());if(local)CloseHandle(local);if(process)CloseHandle(process);delete v;return nullptr;}catch(...){copy_text(error,capacity,"verifier initialization failed");if(local)CloseHandle(local);if(process)CloseHandle(process);delete v;return nullptr;}}
uint64_t dlss5_gpu_verifier_completed(void* handle){if(!handle)return UINT64_MAX;return ((Verifier*)handle)->fence->GetCompletedValue();}
void dlss5_gpu_verifier_destroy(void* handle){delete (Verifier*)handle;}
