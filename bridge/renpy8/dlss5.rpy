# Predictive scene enhancement; complete scenes commit together with native UI.
init 999 python hide:
    # Legacy hide blocks execute with different globals and locals. Keep all
    # imports and runtime state in a closure with private function globals.
    import types as _en_cn_scope_types
    import sys as _en_cn_scope_sys
    # Python 2 can also ship a third-party builtins module without __import__.
    if _en_cn_scope_sys.version_info[0] == 2:
        import __builtin__ as _en_cn_scope_builtins
    else:
        import builtins as _en_cn_scope_builtins

    def _en_cn_dlss5_initialize():
        import os as _f_os
        import sys as _f_sys
        import json as _f_json
        import time as _f_time
        import threading as _f_thread
        import socket as _f_socket
        import struct as _f_struct
        import hashlib as _f_hash
        import ctypes as _f_ctypes
        import traceback as _f_traceback
        if _f_sys.version_info[0] == 2:
            import __builtin__ as _f_builtins
        else:
            import builtins as _f_builtins

        import collections as _f_collections
        import weakref as _f_weakref
        _f_compat = getattr(renpy, "_en_cn_dlss5_compat", None)

        class _DlssGpuTransport(object):
            """Native resource ownership stays with Ren'Py; no pixel data enters Python."""
            def __init__(self,descriptor,width,height):
                if (descriptor.get("abiVersion")!=2 or descriptor.get("opaqueOnly") is not False
                        or not _f_os.path.isabs(descriptor.get("dllPath",""))):
                    raise ValueError("Unsupported GPU transport")
                self.dll=_f_ctypes.CDLL(descriptor["dllPath"])
                c=_f_ctypes
                signatures={"abi_version":(c.c_uint32,[]),"create":(c.c_void_p,[c.c_wchar_p,c.c_uint32,c.c_uint32,c.c_uint32,c.c_uint32,c.c_char_p,c.c_uint32]),
                    "submit":(c.c_int,[c.c_void_p,c.c_uint32,c.c_uint64,c.c_uint32]),"poll":(c.c_int,[c.c_void_p,c.c_uint32,c.POINTER(c.c_uint64)]),
                    "status":(c.c_int,[c.c_void_p,c.c_char_p,c.c_uint32]),"destroy":(c.c_int,[c.c_void_p])}
                for name,(result,args) in signatures.items():
                    function=getattr(self.dll,"dlss5_gpu_"+name)
                    function.restype,function.argtypes=result,args
                    setattr(self,name+"_native",function)
                if self.abi_version_native()!=2: raise ValueError("Unsupported GPU ABI")
                self.handle=None
                self.dimensions=(width,height)
                self.context=self.current_context()
                error=c.create_string_buffer(2048)
                self.handle=self.create_native(descriptor["pipeName"],descriptor["workerPid"],width,height,
                    descriptor.get("frameTimeoutMs",20000),error,len(error))
                if not self.handle: raise RuntimeError(error.value.decode("utf-8","replace"))
            @staticmethod
            def current_context():
                function=_f_ctypes.windll.opengl32.wglGetCurrentContext
                function.restype=_f_ctypes.c_void_p
                return function()
            def status(self):
                data=_f_ctypes.create_string_buffer(4096)
                if self.status_native(self.handle,data,len(data))!=1: raise RuntimeError("GPU status unavailable")
                return _f_json.loads(data.value.decode("utf-8"))
            def submit(self,texture,sequence,flags=1): return self.submit_native(self.handle,texture,sequence,flags)
            def poll(self,texture):
                sequence=_f_ctypes.c_uint64()
                result=self.poll_native(self.handle,texture,_f_ctypes.byref(sequence))
                return result,sequence.value
            def close(self):
                handle,self.handle=self.handle,None
                if handle: self.destroy_native(handle)

        class _DlssSceneSession(object):
            max_width, max_height = 3840, 2160
            interval, max_result_age = 1.0/12.0, 2.0
            cache_budget, cache_limit = 256*1024*1024, 24
            max_scene_wait = 5.0

            def __init__(self,port,token,plan_path):
                self.port,self.token,self.plan_path = port,token,plan_path
                self.lock,self.signal = _f_thread.RLock(),_f_thread.Event()
                self.connection = None
                self.started = self.connected = self.stopped = False
                self.error = self.renderer = None
                self.desired_paused = self.control_seen = False
                self.control_revision = self.applied_revision = self.generation = self.sequence = 0
                self.context_generation = 0
                self.transport="cpu"
                self.requested_transport=_f_os.environ.get("EN_CN_LT_DLSS5_TRANSPORT","auto")
                self.native_descriptor=self.native=self.gpu_job=self.gpu_command=None
                self.gpu_reconfiguring=self.gpu_can_close=False
                self.gpu_retirement=None
                self.gpu_recovering=False
                self.gpu_recovery_used=False
                self.gpu_recovery_started=0.0
                self.gpu_recovery_detail=None
                self.next_video_draw=0.0
                self.gpu_verified_count=0
                self.gpu_warming_count=0
                self.gpu_loader=None
                self.last_gpu_temporal_key=None
                self.last_gpu_sample_time=None
                self.graphics_context=self.graphics_loader=None
                self.targets_control_revision = -1
                self.frame_control = (0,False)
                self.invalidated_display_state = None
                self.pending = self.completed = self.inflight = None
                self.outbox,self.layer_refs = [],[]
                self.native_layer_scopes=_f_weakref.WeakKeyDictionary()
                self.render_depth=0
                self.deferred_invalidations=_f_weakref.WeakKeyDictionary()
                self.deferred_full_invalidation=False
                self.commands=[]
                self.plan_pending=self.plan_identity=None
                self.control_plan_revision=-1
                self.control_read_error=None
                self.route_images,self.predicted_images,self.active_assets=[],set(),set()
                self.assets=_f_collections.OrderedDict()
                self.asset_composition=False
                self.media_probe=self.ui_passthrough=False
                self.media_realtime=self.menu_realtime=self.navigation_passthrough=False
                self.navigation_resume_pending=False
                self.navigation_revision=0
                self.media_layer=None
                self.media_choices={}
                self.media_seen=set()
                self.image_refs={}
                self.mark_root=None
                self.mark_snapshot=None
                self.notifications=None
                self.asset_revision=0
                self.frame_waiting=self.presentation_waiting=False
                self.scene_wait_started=None
                self.native_pending=False
                self.committed_root=None
                self.committed_marks=[]
                self.story_assets=set()
                self.external_marks=[]
                self.video=None
                self.retry_external=None
                self.external_lease=None
                self.engine_capability={"adapterName":"unavailable","pythonMajor":_f_sys.version_info[0],"gpuEligible":False}
                self.targets,self.cache = _f_collections.OrderedDict(),_f_collections.OrderedDict()
                self.cache_bytes = 0
                self.drawing = self.capturing = self.movie_override = False
                self.frame_marks,self.last_present = [],None
                self.reported = set()
                self.redraw_needed = False
                self.stats = {"submitted":0,"presented":0,"original":0,"reused":0,"captures":0,
                    "captureBypassStatic":0,"droppedStale":0,"replacedPending":0,"duplicateSource":0,
                    "mixedSceneUnsupported":0,"captureMs":[],"processMs":[],"roundtripMs":[],
                    "resultAgeMs":[],"queueAgeMs":[],"cacheBytes":0,"sceneGeneration":0}
                self.stats.update(transport="cpu",gpuSubmits=0,gpuCompleted=0,gpuDiscarded=0,
                    gpuBusy=0,gpuCopyMs=[],gpuWaitMs=[],gpuCpuPixelReadbacks=0)
                self.stats.update(prefetchedImages=0,sceneWaits=0,sceneTimeouts=0,retiredRoots=0,overflowFrames=0,skippedImages=0,atomicCommits=0,mediaLayers=0,uiImagesSkipped=0)
                self.stats.update(processingWidth=1280,processingHeight=720,navigationBypasses=0)
                self.stats.update(navigationResumeFrames=0)
                self.stats.update(controlReadFailures=0,cancelledResults=0)

            @staticmethod
            def now(): return getattr(_f_time,"monotonic",_f_time.time)()
            def sample(self,name,value): self.stats[name] = (self.stats[name]+[round(value,3)])[-120:]

            def update_control(self,value):
                revision,paused = value.get("controlRevision"),value.get("displayPaused")
                if not _f_compat.is_integer(revision) or revision<0 or type(paused) is not bool: return False
                with self.lock:
                    if revision<self.control_revision or (revision==self.control_revision and self.control_seen): return False
                    self.control_seen = True
                    self.control_revision,self.desired_paused = revision,paused
                    self.generation += 1
                    self.pending = self.completed = None
                    # Target dictionaries and native Render caches are main-thread owned.
                    self.redraw_needed = True
                    self.signal.set()
                return True

            def read_control(self):
                try:
                    with open(self.plan_path,"rb") as stream: raw=stream.read(131073)
                    if len(raw)>131072: raise ValueError("Control plan exceeds the read budget")
                    # Some bundled Ren'Py 7 runtimes omit encodings.utf_8_sig. UTF-8
                    # itself is available; remove an optional BOM without importing
                    # that codec. Otherwise both lookahead and display controls stop.
                    if raw.startswith(b"\xef\xbb\xbf"): raw=raw[3:]
                    value=_f_json.loads(raw.decode("utf-8"))
                    if (not isinstance(value,_f_builtins.dict) or value.get("protocolVersion")!=2
                            or not _f_compat.is_integer(value.get("revision")) or value["revision"]<0
                            or not _f_compat.is_integer(value.get("controlRevision"))
                            or value["controlRevision"]<0 or type(value.get("displayPaused")) is not bool):
                        raise ValueError("Invalid display control plan")
                    identity=(value.get("generation"),value.get("revision"),value.get("anchorId"),value.get("paused"))
                    with self.lock:
                        # The watch and cancellation paths can finish reads in the
                        # opposite order. Never replace a newer lookahead/control plan.
                        if value["revision"]>=self.control_plan_revision:
                            self.control_plan_revision=value["revision"]
                            self.update_control(value)
                            if identity!=self.plan_identity:
                                self.plan_identity=identity
                                self.plan_pending=value
                    self.control_read_error=None
                    return True
                except Exception:
                    error=_f_sys.exc_info()[1]
                    detail=(type(error).__name__+": "+str(error))[:384]
                    self.stats["controlReadFailures"]+=1
                    if self.control_read_error!=detail:
                        try: renpy.log("DLSS5 control plan read failed: "+detail)
                        except Exception: pass
                    self.control_read_error=detail
                    return False

            def control_watch(self):
                while not self.stopped and self.error is None:
                    self.read_control()
                    _f_time.sleep(0.05)

            def start(self):
                if self.started: return
                self.started=True
                self.read_control()
                for name,target in (("Scenes",self.network),("Controls",self.control_watch)):
                    worker=_f_thread.Thread(target=target,name="EnCnDlss5"+name)
                    worker.daemon=True
                    worker.start()

            def read_exact(self,size):
                data = bytearray(size)
                view, position = memoryview(data), 0
                while position < size:
                    count = self.connection.recv_into(view[position:position+262144])
                    if not count: raise IOError("DLSS5 connection closed")
                    position += count
                return _f_compat.binary(data) if _f_compat is not None else data.decode("latin1").encode("latin1")

            def read_message(self):
                size = _f_struct.unpack("<I",self.read_exact(4))[0]
                if not 0 < size <= 16384: raise ValueError("Invalid frame header")
                value = _f_json.loads(self.read_exact(size).decode("utf-8"))
                if not isinstance(value,_f_builtins.dict): raise ValueError("Invalid frame header")
                return value

            def send_message(self,header,body=None):
                encoded = _f_json.dumps(header,separators=(",",":")).encode("utf-8")
                self.connection.sendall(_f_struct.pack("<I",len(encoded))+encoded)
                if body: self.connection.sendall(body)


            @staticmethod
            def matches(request,answer):
                keys=("sequence","generation","controlRevision","sourceHash","width","height")
                if request.get("type")=="gpu_frame":
                    keys=("sequence","generation","controlRevision","sourceToken","width","height","workerPid","fenceHandle","fenceValue","adapterLuid")
                return all(_f_compat.identity_equal(answer.get(key),request[key])
                    for key in keys)

            def queue_command(self,header,body,callback):
                """Video control shares the authenticated wire and the same NR worker."""
                with self.lock:
                    if self.stopped or self.error is not None: return False
                    if header.get("type")=="video_close":
                        video_id=header.get("videoId")
                        self.commands=[item for item in self.commands if not (item[0].get("videoId")==video_id and item[0].get("type") in ("video_next","video_close"))]
                        # Keep close after a previously queued open for the same id.
                        # A close is never rejected merely because lookahead is full.
                    elif len(self.commands)>=4: return False
                    self.commands.append((header,body,callback))
                    self.signal.set()
                    return True

            def fail(self,reason,stage=None,detail=None):
                with self.lock:
                    if self.error is not None or self.stopped: return
                    self.error=reason
                    self.pending=self.completed=None
                    self.commands=[]
                    self.retry_external=None
                    notification=False
                    if self.notifications is not None:
                        try: notification=bool(self.notifications.prepare_failure(reason))
                        except Exception: pass
                    self.outbox=[{"type":"render_failed","reason":reason,"bytes":0,"gameNotifications":notification}]
                    if stage:
                        self.outbox[0]["diagnosticStage"]=stage
                        self.outbox[0]["diagnosticDetail"]=str(detail or "")[:1024].replace("\n"," ").replace("\r"," ")
                    self.redraw_needed=True
                    self.signal.set()
                    try: renpy.display.log.write("DLSS5 failure: %s; stage=%s; detail=%s",reason,stage,detail)
                    except Exception: pass

            def network(self):
                try:
                    self.connection=_f_socket.create_connection(("127.0.0.1",self.port),10)
                    self.connection.settimeout(25)
                    self.connection.setsockopt(_f_socket.IPPROTO_TCP,_f_socket.TCP_NODELAY,1)
                    capability=self.engine_capability
                    requested="gpu" if self.renderer=="gl2" and self.requested_transport!="cpu" and capability.get("gpuEligible") else "cpu"
                    self.send_message({"type":"hello","protocolVersion":2,"mode":"render",
                        "renderer":self.renderer,"token":self.token,"transport":requested,"bridgePid":_f_os.getpid(),
                        "engineCapability":capability})
                    hello=self.read_message()
                    if hello.get("type")!="hello" or hello.get("mode")!="render" or hello.get("protocolVersion")!=2:
                        raise ValueError("Frame protocol handshake")
                    self.transport=hello.get("transport","cpu")
                    if self.transport not in ("cpu","gpu"): raise ValueError("Frame transport handshake")
                    if self.transport=="gpu": self.native_descriptor=hello["native"]
                    self.interval=1.0/(30.0 if self.transport=="gpu" else 12.0)
                    self.stats["transport"]=self.transport
                    self.connected,self.token=True,""
                    self.redraw_needed=True
                    ping_at=self.now()
                    while not self.stopped:
                        with self.lock:
                            # A terminal fault must flush its diagnostic even if an
                            # interrupted retirement was waiting for the GL thread.
                            retiring=self.error is None and self.gpu_reconfiguring and self.gpu_command is None
                            if retiring:
                                self.gpu_can_close=True
                                self.redraw_needed=True
                            command,self.gpu_command=self.gpu_command,None
                            if self.error is not None:
                                command=None
                                messages,self.outbox=self.outbox,[]
                                job=None
                            elif retiring or command is not None:
                                messages,job=[],None
                            else:
                                messages,self.outbox=self.outbox,[]
                                job,self.pending=self.pending,None
                            self.inflight=job[2]["identity"] if job else None
                        if retiring:
                            self.signal.wait(0.02)
                            self.signal.clear()
                            continue
                        for message in messages: self.send_message(message)
                        if self.error is not None: return
                        if command is not None:
                            self.send_message(command)
                            response=self.read_message()
                            if command["type"]=="gpu_fallback":
                                if response.get("type")!="cpu_configured" or response.get("transport")!="cpu":
                                    raise ValueError("GPU fallback rejected")
                                self.transport="cpu"
                                self.interval=1.0/12.0
                                self.native_descriptor=None
                                self.gpu_recovering=False
                                with self.lock:
                                    self.outbox=[message for message in self.outbox
                                        if message.get("type") not in ("gpu_present","gpu_release")]
                                    self.completed=None
                            else:
                                if response.get("type")!="gpu_configured": raise ValueError("GPU resize rejected")
                                self.native_descriptor=response["native"]
                                self.gpu_warming_count=0
                            self.stats["transport"]=self.transport
                            self.gpu_reconfiguring=False
                            self.redraw_needed=True
                            continue
                        if job is None:
                            with self.lock:
                                external=self.commands.pop(0) if self.commands else None
                            if external is not None:
                                header,body,callback=external
                                self.send_message(header,body)
                                response=self.read_message()
                                count=response.get("bytes",0)
                                if not _f_compat.is_integer(count) or not 0<=count<=self.max_width*self.max_height*4:
                                    raise ValueError("Video response size")
                                payload=self.read_exact(count) if count else None
                                callback(response,payload)
                                self.redraw_needed=True
                                continue
                            if self.now()-ping_at>=10:
                                self.send_message({"type":"ping"})
                                if self.read_message().get("type")!="pong": raise ValueError("Frame keepalive")
                                ping_at=self.now()
                            self.signal.wait(0.02)
                            self.signal.clear()
                            continue
                        request,rgba,meta=job
                        job=None
                        started=self.now()
                        self.sample("queueAgeMs",(started-meta["captured"])*1000)
                        self.send_message(request,rgba)
                        rgba=None
                        answer=self.read_message()
                        if not self.matches(request,answer):
                            self.fail("frame_identity_mismatch")
                            continue
                        if answer.get("type")=="error" and answer.get("bytes")==0:
                            if answer.get("reason")=="cancelled":
                                self.stats["droppedStale"]+=1
                                self.stats["cancelledResults"]+=1
                                # Explicit pause/resume may race a completed frame.
                                # Reconcile before another submit instead of repeatedly
                                # rendering against the superseded display revision.
                                self.read_control()
                            else: self.error=answer.get("reason") or "frame_protocol_failed"
                            self.redraw_needed=True
                            continue
                        if request["type"]=="gpu_frame":
                            if (answer.get("type")=="gpu_warming" and answer.get("transport")=="gpu"
                                    and answer.get("protocolVersion")==2 and _f_compat.is_integer(answer.get("bytes")) and answer["bytes"]==0):
                                self.gpu_warming_count+=1
                                if self.gpu_warming_count>3: self.fail("frame_protocol_failed")
                                if (meta.get("onVerified") is not None and meta["control"]==self.control_revision
                                        and meta["context"]==self.context_generation and not self.desired_paused):
                                    with self.lock: self.retry_external=meta.get("externalRetry")
                                self.inflight=None
                                self.redraw_needed=True
                                continue
                            if (answer.get("type")!="gpu_verified" or answer.get("transport")!="gpu"
                                    or answer.get("protocolVersion")!=2 or not _f_compat.is_integer(answer.get("bytes")) or answer["bytes"]!=0
                                    or not _f_compat.is_integer(answer.get("processedFrames")) or answer["processedFrames"]<=0
                                    or answer.get("feature18Verified") is not True):
                                self.fail("frame_protocol_failed")
                                continue
                            output=meta["texture"]
                            self.gpu_verified_count+=1
                        else:
                            output=None
                        if request["type"]!="gpu_frame" and (answer.get("type")!="render_frame" or answer.get("protocolVersion")!=2
                                or not _f_compat.is_integer(answer.get("bytes")) or answer["bytes"]!=request["bytes"]
                                or not _f_compat.is_integer(answer.get("processedFrames")) or answer["processedFrames"]<=0
                                or answer.get("feature18Verified") is not True):
                            self.fail("frame_protocol_failed")
                            continue
                        if request["type"]!="gpu_frame": output=self.read_exact(request["bytes"])
                        self.sample("roundtripMs",(self.now()-started)*1000)
                        self.sample("processMs",answer.get("processMs",0))
                        with self.lock:
                            if (meta["control"]==self.control_revision and meta["context"]==self.context_generation
                                    and not self.desired_paused and not self.gpu_recovering):
                                if self.completed is not None: self.stats["droppedStale"]+=1
                                self.completed=(answer,output,meta)
                                self.redraw_needed=True
                            else: self.stats["droppedStale"]+=1
                            self.inflight=None
                        output=None
                except Exception:
                    try: renpy.log("DLSS5 scene network error:\n"+_f_traceback.format_exc())
                    except Exception: pass
                    if not self.stopped and self.error is None: self.error="frame_protocol_failed"
                finally:
                    self.connected=False
                    self.pending=self.completed=self.inflight=None
                    self.commands=[]
                    self.redraw_needed=True
                    if self.connection is not None:
                        try: self.connection.close()
                        except Exception: pass

            @staticmethod
            def surface_rgba(surface):
                width,height = surface.get_size()
                if not getattr(surface,"_pixels_address",None):
                    import pygame_sdl2 as pygame
                    return pygame.image.tostring(surface,"RGBA")
                pitch,masks,shifts = surface.get_pitch(),surface.get_masks(),surface.get_shifts()
                if (surface.get_bytesize()!=4 or not surface._pixels_address or pitch<width*4
                        or pitch>(width+64)*4 or any(s not in (0,8,16,24) for s in shifts)
                        or any(m not in (0,255,65280,16711680,4278190080,-16777216) for m in masks)):
                    raise ValueError("Unsupported surface")
                surface.lock()
                try:
                    packed = b"".join(_f_ctypes.string_at(surface._pixels_address+y*pitch,width*4) for y in range(height))
                finally: surface.unlock()
                rgba = bytearray(len(packed))
                for channel,shift in enumerate(shifts):
                    rgba[channel::4] = packed[shift//8::4] if masks[channel] else b"\xff"*(width*height)
                return _f_compat.binary(rgba)


            def capture(self,original):
                # Replaceable CPU fallback; native shared-texture transport can implement this boundary.
                surface=_f_compat.capture_surface(original)
                width,height=surface.get_size()
                if not 64<=width<=self.max_width or not 64<=height<=self.max_height:
                    raise ValueError("Scene dimensions")
                return self.surface_rgba(surface),width,height

            def gpu_texture(self,original):
                # Bypass cached_texture: another Ren'Py caller may have used drawable resolution.
                texture=_f_compat.gpu_texture(original)
                expected=(int(round(original.width)),int(round(original.height)))
                if (not texture.loaded or not texture.number
                        or (texture.texture_width,texture.texture_height)!=expected):
                    raise ValueError("GPU scene dimensions")
                return texture

            def gpu_close(self,reconfigure=False,fallback=False):
                if reconfigure or fallback:
                    if self.gpu_reconfiguring: return
                    # First park the wire thread after any outstanding ping/verification.
                    # Only then may the GL thread disconnect the worker and send its command.
                    with self.lock:
                        self.gpu_reconfiguring=True
                        self.gpu_can_close=False
                        self.gpu_retirement=(self.native_descriptor,fallback)
                    # Worker dimensions are not a story/context change. Existing GL
                    # scene textures and the video's decoder/FIFO remain valid while
                    # the single worker is retired and reopened at its new size.
                    self.signal.set()
                    return
                native,self.native=self.native,None
                self.last_gpu_temporal_key=None
                self.last_gpu_sample_time=None
                self.native_descriptor=None
                self.gpu_job=None
                if native is not None: native.close()

            def gpu_failure(self,reason,stage):
                detail=_f_traceback.format_exc()
                try: renpy.display.log.write("DLSS5 %s failure:\n%s",stage,detail)
                except Exception: pass
                exception=_f_sys.exc_info()[1]
                # A sharing/fence fault need not disable all later images/movies.
                # Retire this worker once, clear its texture identities, and resume
                # through CPU pixel transport with GPU inference in a fresh worker.
                if (self.transport=="gpu" and self.connected and not self.stopped
                        and self.error is None and not self.gpu_recovery_used and not self.gpu_reconfiguring
                        and self.native_descriptor is not None):
                    self.gpu_recovery_used=True
                    self.gpu_recovering=True
                    self.gpu_recovery_started=self.now()
                    self.gpu_recovery_detail={"reason":"gpu_transport_failed","diagnosticStage":stage,
                        "diagnosticDetail":(type(exception).__name__+": "+str(exception))[:1024]}
                    if self.native is not None:
                        try:
                            status=self.native.status()
                            self.gpu_recovery_detail.update(gpuNativeState=status.get("state"),
                                gpuNativeError=str(status.get("error",""))[:512],
                                gpuObservedFence=status.get("observedOutputFence"),
                                gpuDeviceRemovedReason=status.get("deviceRemovedReason"))
                        except Exception: pass
                    self.reset_context(True)
                    self.gpu_close(fallback=True)
                    self.stats["gpuTransportRecoveries"]=1
                    return
                self.fail(reason,stage,type(exception).__name__+": "+str(exception))
                if self.native is not None:
                    try:
                        status=self.native.status()
                        with self.lock:
                            if self.outbox and self.outbox[-1].get("type")=="render_failed":
                                self.outbox[-1]["gpuNativeState"]=status.get("state")
                                self.outbox[-1]["gpuNativeError"]=str(status.get("error",""))[:512]
                                self.outbox[-1]["gpuObservedFence"]=status.get("observedOutputFence")
                                self.outbox[-1]["gpuDeviceRemovedReason"]=status.get("deviceRemovedReason")
                    except Exception: pass

            def gpu_finish_retirement(self):
                if not self.gpu_reconfiguring or not self.gpu_can_close: return False
                descriptor,fallback=self.gpu_retirement
                self.gpu_close()
                self.gpu_retirement=None
                with self.lock:
                    self.gpu_can_close=False
                    self.gpu_command={"type":"gpu_fallback" if fallback else "gpu_reconfigure",
                        "workerPid":descriptor["workerPid"],"bytes":0}
                    if fallback: self.gpu_command["reason"]="gpu_transport_unavailable"
                    if fallback and self.gpu_recovery_detail is not None:
                        self.gpu_command.update(self.gpu_recovery_detail)
                        self.gpu_recovery_detail=None
                    self.signal.set()
                return True

            def gpu_pump(self):
                if self.gpu_recovering and self.now()-self.gpu_recovery_started>12.0:
                    self.gpu_recovering=False
                    self.fail("frame_timeout","gpu_init","GPU transport recovery exceeded 12 seconds")
                if self.error is not None or self.stopped:
                    # A dead wire thread cannot grant retirement readiness. Terminal
                    # fallback releases native resources without waiting for that gate.
                    self.gpu_close()
                    self.gpu_reconfiguring=self.gpu_can_close=False
                    self.gpu_retirement=self.gpu_command=None
                    return
                if self.gpu_reconfiguring:
                    self.gpu_finish_retirement()
                    return
                if self.native is None: return
                if (self.native.current_context()!=self.native.context
                        or self.gpu_loader is not renpy.display.draw.texture_loader):
                    self.reset_context(True)
                    self.gpu_close(reconfigure=True)
                    return
                job=self.gpu_job
                if job is None: return
                request,meta=job
                target=self.targets.get(meta["target"])
                stale=(self.desired_paused or meta["control"]!=self.control_revision or target is None
                    or target["epoch"]!=meta["epoch"] or meta["context"]!=self.context_generation
                    or not self.external_valid(meta))
                try:
                    status=self.native.status()
                    if status.get("state")==-1: raise RuntimeError(status.get("error","GPU transport failed"))
                    if status.get("state")!=4: return
                    texture=None if stale else self.gpu_texture(renpy.Render(request["width"],request["height"]))
                    started=self.now()
                    result,sequence=self.native.poll(texture.number if texture is not None else 0)
                    self.sample("gpuCopyMs",(self.now()-started)*1000)
                    if result<0: raise RuntimeError("GPU result copy failed: "+str(self.native.status().get("error","")))
                    if result==0: return
                    self.gpu_job=None
                    meta.pop("sourceTexture",None)
                    meta.pop("sourceRender",None)
                    if sequence!=request["sequence"]: raise ValueError("GPU sequence mismatch")
                    self.stats["gpuCompleted"]+=1
                    self.sample("gpuWaitMs",(self.now()-meta["captured"])*1000)
                    if stale:
                        self.stats["gpuDiscarded"]+=1
                        self.release_external(meta)
                        return
                    request.update(type="gpu_frame",workerPid=status["workerPid"],fenceHandle=status["fenceOutHandle"],
                        fenceValue=status["internalFenceValue"],adapterLuid=status["adapterLuid"],bytes=0)
                    request["processMs"]=min(30000.0,max(0.0,float(status.get("processUs",0))/1000.0))
                    meta["texture"]=texture
                    with self.lock:
                        self.pending=(request,None,meta)
                        self.signal.set()
                except Exception:
                    self.gpu_failure("frame_upload_failed","gpu_copy")

            def gpu_submit_scene(self,original,target,key,signature,extra=None):
                if self.gpu_reconfiguring or self.native_descriptor is None: return False
                # A different-sized Movie must not retire a worker that still owns
                # another video's external job: its completion callback releases the
                # decoder's in-flight lease. Reconfigure only after full consumption.
                if not self.idle_slot():
                    self.stats["gpuBusy"]+=1
                    return False
                width,height=int(round(original.width)),int(round(original.height))
                if not 64<=width<=self.max_width or not 64<=height<=self.max_height:
                    self.fail("frame_size_unsupported")
                    return
                if self.native is not None and self.native.dimensions!=(width,height):
                    self.gpu_close(reconfigure=True)
                    return
                if self.native is None:
                    try:
                        self.native=_DlssGpuTransport(self.native_descriptor,width,height)
                        self.gpu_loader=renpy.display.draw.texture_loader
                    except Exception:
                        try: renpy.log("DLSS5 GPU initialization unavailable:\n"+_f_traceback.format_exc())
                        except Exception: pass
                        if self.gpu_verified_count==0: self.gpu_close(fallback=True)
                        else: self.fail("frame_capture_failed")
                        return
                try:
                    status=self.native.status()
                    if status.get("state")==-1: raise RuntimeError(status.get("error","GPU transport failed"))
                    if status.get("state")!=1: return
                    started=self.now()
                    texture=self.gpu_texture(original)
                    self.sequence+=1
                    # Identity only: this token is deliberately not described as a pixel hash.
                    token="gpu:%d:%d:%d"%(self.context_generation,target["epoch"],self.sequence)
                    identity=(target["epoch"],token,width,height,self.control_revision)
                    request={"sequence":self.sequence,"generation":target["epoch"],"controlRevision":self.control_revision,
                        "sourceToken":token,"width":width,"height":height}
                    meta={"target":key,"epoch":target["epoch"],"context":self.context_generation,
                        "control":self.control_revision,"identity":identity,"captured":started,"sourceTexture":texture,
                        "sourceRender":original}
                    if extra: meta.update(extra)
                    dynamic=bool(meta.get("dynamic",not target["static"]))
                    reset=bool(meta.get("temporalReset",target.get("current") is None))
                    request.update(dynamic=dynamic,temporalKey=meta.get("temporalKey",self.temporal_key(key)),
                        temporalReset=reset,sampleTime=meta.get("sampleTime",started))
                    if dynamic and request["temporalKey"]!=self.last_gpu_temporal_key:
                        reset=True
                        request["temporalReset"]=True
                    if dynamic and self.last_gpu_sample_time is not None:
                        elapsed=request["sampleTime"]-self.last_gpu_sample_time
                        if elapsed<0.0 or elapsed>1.0:
                            reset=True
                            request["temporalReset"]=True
                    result=self.native.submit(texture.number,self.sequence,(2 if dynamic else 0)|(1 if reset or not dynamic else 0))
                    if result<0: raise RuntimeError("GPU submission failed")
                    if result==0: return
                    self.last_gpu_temporal_key=request["temporalKey"]
                    self.last_gpu_sample_time=request["sampleTime"]
                    self.gpu_job=(request,meta)
                    target["requested"],target["hash"],target["signature"]=identity,token,signature
                    self.stats["gpuSubmits"]+=1
                    self.stats["submitted"]+=1
                    self.sample("gpuCopyMs",(self.now()-started)*1000)
                    return True
                except Exception:
                    self.gpu_failure("frame_capture_failed","gpu_capture")

            def new_epoch(self):
                with self.lock:
                    self.generation+=1
                    self.stats["sceneGeneration"]=self.generation
                    return self.generation

            def sync_control_targets(self):
                if self.targets_control_revision==self.control_revision: return
                self.targets_control_revision=self.control_revision
                self.media_choices={}
                self.retry_external=None
                self.external_lease=None
                for target in self.targets.values():
                    target["epoch"]=self.new_epoch()
                    target["requested"]=None

            def begin_frame(self):
                with self.lock:
                    self.frame_control=(self.control_revision,self.desired_paused)
                self.sync_control_targets()
                self.sync_navigation()
                self.sync_graphics_context()
                if self.transport=="gpu": self.gpu_pump()
                self.consume_result()
                self.promote_story_art()
                self.sync_plan()
                self.active_assets=set()
                self.media_seen=set()
                self.frame_waiting=False
                if self.video is not None: self.video.begin_frame()
                if self.retry_external is not None and self.idle_slot():
                    original,key,metadata,callback=self.retry_external
                    self.retry_external=None
                    if not self.external_valid(metadata):
                        if self.external_lease is original: self.external_lease=None
                    elif not self.submit_external_render(original,key,metadata,callback):
                        self.retry_external=(original,key,metadata,callback)
                state=self.frame_control+(bool(self.error),self.stopped,self.gpu_recovering,self.transport)
                if state!=self.invalidated_display_state:
                    # Calling redraw alone here is too late: the engine already processed
                    # its redraw queue. Invalidate caches in the native per-frame context.
                    previous=renpy.display.render.per_frame
                    try:
                        renpy.display.render.per_frame=True
                        for reference in self.layer_refs:
                            layer=reference()
                            if layer is not None: renpy.display.render.invalidate(layer)
                    finally: renpy.display.render.per_frame=previous
                    self.invalidated_display_state=state
                self.frame_marks=[]

            def sync_navigation(self):
                skipping=bool(getattr(renpy.config,"skipping",False))
                self.menu_realtime=self.menu_context()
                if skipping==self.navigation_passthrough: return
                self.navigation_passthrough=skipping
                self.navigation_revision+=1
                # Discard obsolete captures once per skip boundary, not every skipped
                # line. Completed immutable artwork remains useful at the new position.
                self.reset_context()
                # The first *drawn* root after skipping must contain native pixels.
                # Cold artwork otherwise produces pending/empty leaves while reset
                # just removed the old committed root. Seed the current stop position
                # before returning to atomic enhancement; focus-only renders cannot
                # consume this one-frame handoff.
                self.navigation_resume_pending=not skipping
                self.stats["navigationBypasses"]+=1
                _f_compat.set_presentation_waiting(False)

            def sync_graphics_context(self):
                if self.renderer!="gl2" or self.transport!="gpu": return
                loader=getattr(renpy.display.draw,"texture_loader",None)
                context=_DlssGpuTransport.current_context()
                if not context or loader is None: return
                changed=(self.graphics_context is not None and
                    (context!=self.graphics_context or loader is not self.graphics_loader))
                self.graphics_context,self.graphics_loader=context,loader
                if changed:
                    # A worker can be between sizes with native=None. Still discard
                    # cached GL textures when Ren'Py recreated the display context.
                    self.reset_context(True)
                    if self.native is not None: self.gpu_close(reconfigure=True)

            @staticmethod
            def temporal_key(key):
                return _f_hash.sha256(repr(key).encode("utf-8","replace")).hexdigest()

            @staticmethod
            def channel_epoch(channel):
                try:
                    context=renpy.game.context().music.get(channel)
                    return repr(getattr(context,"last_changed",None))
                except Exception: return None

            @staticmethod
            def inspect_scene(child):
                todo=[child]
                seen=set()
                static=True
                images=0
                allowed=("renpy.display.layout.MultiBox","renpy.display.layout.Null","renpy.display.layout.AdjustTimes","renpy.display.im.Image",
                    "renpy.display.image.ImageReference","renpy.display.imagelike.Solid",
                    "renpy.display.transform.Transform","renpy.display.transform.ATLTransform","renpy.display.video.Movie")
                try:
                    while todo and len(seen)<1024:
                        item=todo.pop()
                        if item is None or id(item) in seen: continue
                        seen.add(id(item))
                        name=item.__class__.__module__+"."+item.__class__.__name__
                        if name not in allowed: return False,False
                        if name in ("renpy.display.im.Image","renpy.display.video.Movie","renpy.display.imagelike.Solid"):
                            images+=1
                        if name=="renpy.display.video.Movie": static=False
                        if name in ("renpy.display.transform.Transform","renpy.display.transform.ATLTransform"):
                            state=getattr(item,"state",None)
                            if (getattr(item,"function",None) is not None or getattr(state,"shader",None)
                                    or getattr(state,"mesh",False) or getattr(state,"blur",0)):
                                static=False
                            if getattr(item,"atl",None) is not None and not getattr(item,"done",False): static=False
                        todo.extend(item.visit())
                    return not todo and images>0,static
                except Exception: return False,False

            @staticmethod
            def scene_key(child,dynamic=False):
                # Object identities change whenever Ren'Py rebuilds an interaction.
                # Read only already-resolved fields; never execute ATL or story nodes.
                count=[0]
                def value(item):
                    if item is None or isinstance(item,(bool,float)) or _f_compat.is_integer(item): return item
                    if isinstance(item,(_f_builtins.str,type(u""))): return item
                    if isinstance(item,(tuple,_f_builtins.list)) and len(item)<=32: return tuple(value(v) for v in item)
                    return item.__class__.__module__+"."+item.__class__.__name__
                def walk(item,depth):
                    if item is None or depth>32 or count[0]>=256: return None
                    count[0]+=1
                    name=item.__class__.__module__+"."+item.__class__.__name__
                    fields=[]
                    for attribute in ("filename","name","color","channel","_original_play","_play"):
                        if hasattr(item,attribute): fields.append((attribute,value(getattr(item,attribute))))
                    state=getattr(item,"state",None)
                    if state is not None and not dynamic:
                        for attribute in ("xpos","ypos","xanchor","yanchor","xoffset","yoffset","alpha","zoom","xzoom","yzoom",
                                "rotate","rotate_pad","crop","corner1","corner2","size","xsize","ysize","xpan","ypan","xtile","ytile",
                                "matrixcolor","perspective","xrotate","yrotate","zrotate","zpos"):
                            fields.append((attribute,value(getattr(state,attribute,None))))
                    if not dynamic:
                        try: fields.append(("placement",value(item.get_placement())))
                        except Exception: pass
                    if name=="renpy.display.video.Movie": fields.append(("epoch",_DlssSceneSession.channel_epoch(getattr(item,"channel",None))))
                    try: children=tuple(walk(node,depth+1) for node in item.visit())
                    except Exception: children=()
                    return name,tuple(fields),children
                return walk(child,0)

            @staticmethod
            def static_signature(original,child):
                return (original.width,original.height,_DlssSceneSession.scene_key(child))

            @staticmethod
            def image_path(value):
                if not isinstance(value,(_f_builtins.str,type(u""))) or not 0<len(value)<=512: return None
                value=value.replace("\\","/")
                if value.startswith("/") or ":" in value or any(p in ("",".","..") for p in value.split("/")): return None
                if not value.lower().endswith((".png",".jpg",".jpeg",".webp",".bmp",".avif")): return None
                return value

            def sync_plan(self):
                with self.lock: plan,self.plan_pending=self.plan_pending,None
                if plan is None: return
                images=[]
                media=plan.get("media",[])
                if not plan.get("paused") and isinstance(media,(_f_builtins.list,tuple)):
                    for item in media[:96]:
                        if not isinstance(item,_f_builtins.dict) or item.get("kind")!="image": continue
                        path=self.image_path(item.get("path"))
                        position=item.get("position")
                        if path and _f_compat.is_integer(position) and 0<=position<=30 and path not in images: images.append(path)
                selected=set(images)
                try:
                    removed=self.predicted_images-selected
                    added=selected-self.predicted_images
                    if removed: renpy.stop_predict(*tuple(removed))
                    if added: renpy.start_predict(*tuple(added))
                except Exception: pass
                self.predicted_images=selected
                self.route_images=images
                # Outside the current route, a resource is evictable, never permanently
                # blacklisted: rollback or loading a save can prepare it again.
                protected=self.active_assets|(self.story_assets if self.menu_context() else set(list(self.assets)[-4:]))
                for path in list(self.assets):
                    if path not in selected and path not in protected:
                        self.assets.pop(path,None)
                        self.image_refs.pop(path,None)
                        target=self.targets.pop(("asset",path),None)
                        entry=self.cache.pop(target.get("current"),None) if target else None
                        if entry: self.cache_bytes-=entry["cost"]

            def image_assets(self,child):
                todo,seen,paths=[child],set(),[]
                movie=False
                while todo and len(seen)<1024:
                    item=todo.pop()
                    if item is None or id(item) in seen: continue
                    seen.add(id(item))
                    name=item.__class__.__module__+"."+item.__class__.__name__
                    if name=="renpy.display.im.Image":
                        path=self.image_path(getattr(item,"filename",None))
                        if path is None: return None,False
                        if path not in paths: paths.append(path)
                    elif name=="renpy.display.video.Movie": movie=True
                    elif name not in ("renpy.display.layout.MultiBox","renpy.display.layout.Null","renpy.display.layout.AdjustTimes",
                            "renpy.display.image.ImageReference","renpy.display.imagelike.Solid","renpy.display.transform.Transform",
                            "renpy.display.transform.ATLTransform"): return None,False
                    todo.extend(item.visit())
                return (None,False) if todo or len(paths)>24 else (paths,movie)

            def invalidate_branch(self,child):
                self.invalidate_displayable(child,True)

            def invalidate_displayable(self,child,branch=False):
                if self.render_depth:
                    # Invalidating a shared child also retires parents that are still
                    # being built. In 7.3 their render_of becomes None before the
                    # engine's render() can append its owner. Wait for the next root.
                    if len(self.deferred_invalidations)<2048:
                        try:
                            self.deferred_invalidations[child]=branch or self.deferred_invalidations.get(child,False)
                        except TypeError: self.deferred_full_invalidation=True
                    else: self.deferred_full_invalidation=True
                    self.redraw_needed=True
                    return
                previous=renpy.display.render.per_frame
                todo,seen=[child],set()
                try:
                    renpy.display.render.per_frame=True
                    while todo and len(seen)<1024:
                        item=todo.pop()
                        if item is None or id(item) in seen: continue
                        seen.add(id(item))
                        renpy.display.render.invalidate(item)
                        if branch: todo.extend(item.visit())
                finally: renpy.display.render.per_frame=previous

            def prepare_render(self,root):
                # Visit only the existing displayable graph, never render/evaluate a
                # screen here. Both sides of a transition are prepared before either
                # starts building Render parents. Dynamically created late children
                # queue their invalidation for the next boundary instead.
                pending=list(self.deferred_invalidations.items())
                self.deferred_invalidations.clear()
                for item,branch in pending: self.invalidate_displayable(item,branch)
                full,self.deferred_full_invalidation=self.deferred_full_invalidation,False
                boxes=(getattr(getattr(renpy.display,"layout",None),"MultiBox",None)
                    if getattr(_f_compat,"_legacy_media_layers",False) else None)
                todo,seen=[root],set()
                while todo and len(seen)<4096:
                    item=todo.pop()
                    if item is None or id(item) in seen: continue
                    seen.add(id(item))
                    if full: self.invalidate_displayable(item)
                    if isinstance(item,_DlssSceneLayer): item.prepare_mode()
                    elif boxes is not None and isinstance(item,boxes):
                        name=getattr(item,"layer_name",None)
                        if name is None and getattr(item,"scene_list",None) is not None:
                            name=getattr(item,"focus_name",None)
                        if name is not None: _DlssSceneLayer.prepare_native(item,name)
                    visit=getattr(item,"visit",None)
                    if callable(visit): todo.extend(visit() or ())

            def render_root(self,function,*args,**kwargs):
                if not self.render_depth:
                    self.prepare_render(args[0] if args else kwargs.get("root"))
                self.render_depth+=1
                try: return function(*args,**kwargs)
                finally: self.render_depth-=1

            def asset_entry(self,path):
                target=self.targets.get(("asset",path))
                return self.cache.get(target.get("current")) if target is not None else None

            def asset_record(self,path,image=None):
                record=self.assets.get(path)
                if record is None:
                    record={"image":image if image is not None else renpy.display.im.Image(path),"disabled":False,"size":None}
                    self.assets[path]=record
                _f_compat.move_to_end(self.assets,path)
                while len(self.assets)>96:
                    expired=next((key for key in self.assets if key!=path and key not in self.active_assets),None)
                    if expired is None: break
                    self.assets.pop(expired,None)
                    self.image_refs.pop(expired,None)
                    target=self.targets.pop(("asset",expired),None)
                    entry=self.cache.pop(target.get("current"),None) if target is not None else None
                    if entry is not None: self.cache_bytes-=entry["cost"]
                return record

            def image_identity(self,image):
                path=self.image_path(getattr(image,"filename",None))
                if path is not None: return path
                # Ren'Py's builtin image manipulators have immutable loader identities.
                # Hash that structure, not repr(Displayable), which can contain an
                # address and would resubmit the same art on each interaction.
                if image.__class__.__module__!="renpy.display.im": return None
                count=[0]
                def stable(value,depth=0):
                    count[0]+=1
                    if count[0]>256 or depth>24: raise ValueError("Image identity budget")
                    if value is None or isinstance(value,(bool,float)) or _f_compat.is_integer(value): return value
                    if isinstance(value,(_f_builtins.str,type(u""))): return value
                    if isinstance(value,(tuple,_f_builtins.list)):
                        return tuple(stable(child,depth+1) for child in value)
                    if isinstance(value,renpy.display.im.ImageBase):
                        return stable(value.identity,depth+1)
                    raise ValueError("Mutable image identity")
                try: identity=stable(image.identity)
                except Exception: return None
                return "@image:"+_f_hash.sha256(repr(identity).encode("utf-8","replace")).hexdigest()

            def asset_canvas_size(self):
                # Source resolution is independent of the NR working budget. One
                # shared canvas avoids reopening the worker for each sprite size.
                return 1280,720

            def track_image(self,path,image):
                references=[reference for reference in self.image_refs.get(path,[]) if reference() is not None]
                if not any(reference() is image for reference in references):
                    references.append(_f_weakref.ref(image))
                self.image_refs[path]=references[-32:]

            def invalidate_image(self,path):
                for reference in self.image_refs.get(path,[]):
                    image=reference()
                    if image is not None: self.invalidate_displayable(image)
                self.mark_root=self.mark_snapshot=None

            def asset_capacity(self):
                width,height=self.asset_canvas_size()
                cost=width*height*4*(3 if self.transport=="cpu" else 1)
                return max(1,min(self.cache_limit,self.cache_budget//cost))

            def media_image(self,path,original,image):
                """Admit actual large artwork, preserving controls and small icons."""
                width,height=int(round(original.width)),int(round(original.height))
                if min(width,height)<160 or width*height<256*256:
                    return False
                normalized=path.lower().replace("\\","/")
                parts=normalized.split("/")
                # These are widget skins, not scene artwork. Large backgrounds are
                # deliberately allowed, including GUI/main-menu and imagebutton art.
                if any(part in ("fonts","icons","scrollbar","slider","bar") for part in parts[:-1]):
                    return False
                stem=parts[-1].rsplit(".",1)[0]
                if stem in ("textbox","namebox","notify","choice_idle_background","choice_hover_background"):
                    return False
                record=self.asset_record(path,image)
                self.track_image(path,image)
                record["size"]=(width,height)
                if record["disabled"]: return False
                # Reserve only a bounded set during traversal. Cached leaves join
                # during commit, where the complete visible set can be ranked.
                if len(self.active_assets)<self.asset_capacity(): self.active_assets.add(path)
                return True

            @staticmethod
            def scaled_render(original,width,height):
                if (int(round(original.width)),int(round(original.height)))==(width,height): return original
                result=renpy.Render(width,height)
                result.reverse=renpy.display.render.Matrix2D(float(width)/original.width,0,0,float(height)/original.height)
                result.forward=renpy.display.render.Matrix2D(float(original.width)/width,0,0,float(original.height)/height)
                result.blit(original,(0,0),focus=False)
                return result

            def asset_canvas(self,original):
                width,height=int(round(original.width)),int(round(original.height))
                canvas_width,canvas_height=self.asset_canvas_size()
                scale=min(1.0,float(canvas_width)/width,float(canvas_height)/height)
                size=(max(1,int(width*scale)),max(1,int(height*scale)))
                canvas=renpy.Render(canvas_width,canvas_height)
                canvas.blit(self.scaled_render(original,size[0],size[1]),(0,0),focus=False)
                return canvas,size

            def idle_slot(self):
                return not (self.gpu_reconfiguring or self.gpu_job is not None or self.pending is not None or self.inflight is not None or self.completed is not None)

            def padded_render(self,original):
                width,height=int(round(original.width)),int(round(original.height))
                canvas_width,canvas_height=int(renpy.config.screen_width),int(renpy.config.screen_height)
                if width>canvas_width or height>canvas_height: return original,(width,height)
                canvas=renpy.Render(canvas_width,canvas_height)
                canvas.blit(original,(0,0),focus=False)
                return canvas,(width,height)

            def prefetch_candidates(self):
                future=[] if self.video is not None and self.video.active is not None else [p for p in self.route_images if p not in self.active_assets]
                candidates=sorted(self.active_assets)+future
                return candidates[:self.asset_capacity()]

            def work_pending(self):
                if self.stopped or self.error is not None or self.desired_paused or self.navigation_passthrough: return False
                if not self.idle_slot() or self.retry_external is not None or self.commands: return True
                return any(self.asset_entry(path) is None and not self.asset_record(path)["disabled"] for path in self.prefetch_candidates())

            def schedule_work(self):
                if not self.work_pending(): return
                for reference in self.layer_refs:
                    layer=reference()
                    if layer is not None: renpy.redraw(layer,self.interval)
                # A fullscreen native movie can have no master wrapper at all.
                if ((renpy.display.video.fullscreen or self.movie_override)
                        and self.now()>=self.next_video_draw): renpy.game.interface.force_redraw=True

            def skip_image(self,path,record):
                record["disabled"]=True
                self.stats["skippedImages"]+=1
                self.invalidate_image(path)
                self.redraw_needed=True

            def prefetch_step(self):
                if not self.connected or self.error is not None or self.stopped or self.desired_paused or self.navigation_passthrough or not self.idle_slot(): return
                for path in self.prefetch_candidates():
                    record=self.asset_record(path)
                    if record["disabled"] or self.asset_entry(path) is not None: continue
                    try:
                        self.capturing=True
                        original=_f_image_original(record["image"],renpy.config.screen_width,renpy.config.screen_height,0,0)
                        width,height=int(round(original.width)),int(round(original.height))
                        record["size"]=(width,height)
                        if not (1<=width<=16384 and 1<=height<=16384 and width*height<=64*1024*1024):
                            self.skip_image(path,record)
                            continue
                        canvas,size=self.asset_canvas(original)
                        key=("asset",path)
                        target=self.get_target(key,True)
                        target["signature"]=(path,size)
                        extra={"contentSize":size,"assetPath":path,"dynamic":False,"temporalReset":True}
                        submitted=self.gpu_submit_scene(canvas,target,key,target["signature"],extra) if self.transport=="gpu" else self.capture_cpu_scene(canvas,target,key,target["signature"],extra)
                        if submitted: self.stats["prefetchedImages"]+=1
                        return
                    except Exception:
                        self.skip_image(path,record)
                    finally: self.capturing=False

            def submit_external_render(self,original,key,metadata,on_verified):
                if not self.external_valid(metadata): return False
                if not self.connected or not self.idle_slot() or self.desired_paused or self.navigation_passthrough or self.error is not None: return False
                if any(self.asset_entry(path) is None and not self.asset_record(path)["disabled"] for path in self.active_assets): return False
                stream_key=("video",metadata["videoId"]) if metadata.get("videoId") else key
                target=self.get_target(("external",stream_key),False)
                canvas,size=(original,(int(round(original.width)),int(round(original.height)))) if metadata.get("videoId") else self.padded_render(original)
                extra=dict(metadata,onVerified=on_verified,contentSize=size,externalRetry=(original,key,metadata,on_verified))
                accepted=self.gpu_submit_scene(canvas,target,target["key"],None,extra) if self.transport=="gpu" else self.capture_cpu_scene(canvas,target,target["key"],None,extra)
                if accepted: self.external_lease=original
                return bool(accepted)

            @staticmethod
            def external_valid(metadata):
                callback=metadata.get("externalValid")
                if not callable(callback): return True
                try: return bool(callback())
                except Exception: return False

            def release_external(self,metadata):
                retry=metadata.get("externalRetry")
                if retry and self.external_lease is retry[0]: self.external_lease=None

            def promote_story_art(self):
                # A story choice must accept input immediately, but the master
                # layer behind it is still scene art. Commit a cold set together
                # once it is ready. Keep appearance latches for menu slides,
                # interactive screens and imagebuttons across hover/restarts.
                if (not self.menu_realtime or not self.media_choices or self.desired_paused
                        or self.navigation_passthrough or self.navigation_resume_pending
                        or self.gpu_recovering or self.stopped or self.error is not None): return
                try:
                    context=renpy.context()
                    if (getattr(context,"_menu",False) or getattr(context,"_main_menu",False)
                            or renpy.get_screen("choice") is None): return
                except Exception: return
                # Only wait for the last root's admitted batch. Overflow and
                # disabled images stay native and cannot hold ready siblings.
                pending=[key for key,ready in self.media_choices.items()
                    if not ready and key[0]=="master" and key in self.media_seen
                    and key[1] in self.active_assets and not self.assets.get(key[1],{}).get("disabled")]
                if not pending or any(self.asset_entry(path) is None for layer,path in pending): return
                for key in pending:
                    self.media_choices[key]=True
                    self.invalidate_image(key[1])

            def finish_media_choices(self):
                # Latches belong to a visible (layer, artwork) appearance, not a
                # wrapper recreated by restart_interaction or hover. Invalidate the
                # old raw result when it leaves so a later slideshow visit can select
                # already-prepared art *before* its first draw.
                for key in list(self.media_choices):
                    if key not in self.media_seen:
                        self.media_choices.pop(key,None)
                        self.invalidate_image(key[1])

            def render_entry(self,entry,width,height):
                texture=entry.get("texture") or renpy.display.draw.load_texture(entry["surface"])
                full=renpy.Render(entry["answer"]["width"],entry["answer"]["height"])
                full.blit(texture,(0,0),focus=False)
                content=entry.get("contentSize",(width,height))
                result=full.subsurface((0,0,content[0],content[1]))
                if (content[0],content[1])!=(width,height):
                    scaled=renpy.Render(width,height)
                    matrix=renpy.display.render.Matrix2D(float(width)/content[0],0,0,float(height)/content[1])
                    scaled.reverse=matrix
                    scaled.forward=renpy.display.render.Matrix2D(float(content[0])/width,0,0,float(content[1])/height)
                    scaled.blit(result,(0,0),focus=False)
                    result=scaled
                return result

            def attach_render_marker(self,render,marker):
                # Render is not weak-referenceable on every supported Ren'Py build.
                # A tiny displayable marker is owned by that Render, never vice versa.
                # Ren'Py 7.3 kill_cache clears render_of but retains drawable children.
                # Never resurrect its retired cache metadata; give the marker a fresh
                # wrapper and preserve the original pixels and focus dependencies.
                if getattr(render,"render_of",None) is None or getattr(render,"cache_killed",False):
                    wrapper=renpy.Render(render.width,render.height)
                    wrapper.blit(render,(0,0),focus=True)
                    render=wrapper
                render.render_of.append(marker)
                self.mark_root=self.mark_snapshot=None
                return render

            def register_render_marks(self,render,marks):
                if marks and not any(isinstance(owner,_DlssProof) and owner.marks==list(marks)
                        for owner in (getattr(render,"render_of",None) or ())):
                    render=self.attach_render_marker(render,_DlssProof(marks))
                return render

            def mark_waiting(self,original,assets=()):
                # Never mutate a cached source or expose a transparent placeholder.
                render=renpy.Render(original.width,original.height)
                render.blit(original,(0,0),focus=True)
                render=self.attach_render_marker(render,_DlssPending(assets))
                self.frame_waiting=True
                return render

            def present_root(self,root):
                leases=[]
                if self.external_lease is not None: leases.append(self.external_lease)
                if self.gpu_job is not None:
                    source=self.gpu_job[1].get("sourceRender")
                    if source is not None and source not in leases: leases.append(source)
                if not leases: return root
                # Cached Render objects are immutable. One ephemeral wrapper keeps the
                # single retry source reachable by Ren'Py's own mark/sweep collector.
                result=renpy.Render(root.width,root.height)
                result.blit(root,(0,0),focus=True)
                for lease in leases: result.depends_on(lease,focus=False)
                return result

            def invalidate_layers(self):
                for reference in self.layer_refs:
                    layer=reference()
                    if layer is not None: self.invalidate_displayable(layer)
                self.mark_root=self.mark_snapshot=None

            def retire_presentation(self):
                self.stats["retiredRoots"]+=1
                self.committed_root=None
                self.committed_marks=[]
                self.presentation_waiting=False
                self.scene_wait_started=None
                self.native_pending=True
                _f_compat.set_presentation_waiting(False)
                self.redraw_needed=True
            def commit_root(self,root):
                active=not self.desired_paused and not self.navigation_passthrough and not self.gpu_recovering and self.error is None and not self.stopped
                self.collect_marks(root)
                self.finish_media_choices()
                resume_seed=self.navigation_resume_pending and self.drawing
                if resume_seed:
                    self.navigation_resume_pending=False
                    self.frame_waiting=False
                    self.frame_marks=[]
                    self.redraw_needed=True
                    self.stats["navigationResumeFrames"]+=1
                # Run after both fresh traversal and cached mark restoration.
                capacity=self.asset_capacity()
                overflow=len(self.active_assets)>capacity
                if overflow:
                    self.stats["overflowFrames"]+=1
                    # Keep already enhanced leaves pinned. Remaining leaves retain
                    # their pixels and can be admitted when another layer disappears.
                    ranked=sorted(self.active_assets,key=lambda p:(self.asset_entry(p) is None,p))
                    self.active_assets=set(ranked[:capacity])
                pending=active and self.frame_waiting and not self.menu_realtime and not self.movie_override
                if self.committed_root is not None and getattr(self.committed_root,"killed",False):
                    self.retire_presentation()
                if not pending:
                    self.native_pending=False
                elif overflow or self.committed_root is None:
                    self.native_pending=True
                elif not self.native_pending:
                    if self.scene_wait_started is None: self.scene_wait_started=self.now()
                    if self.now()-self.scene_wait_started>=self.max_scene_wait:
                        self.stats["sceneTimeouts"]+=1
                        self.native_pending=True
                # Once the current scene is visible, never re-lock input while
                # waiting for the same outstanding batch. Verified results still land.
                self.presentation_waiting=pending and not self.native_pending
                if not self.presentation_waiting: self.scene_wait_started=None
                _f_compat.set_presentation_waiting(self.presentation_waiting)
                if self.presentation_waiting:
                    self.stats["sceneWaits"]+=1
                    self.frame_marks=list(self.committed_marks)
                    # No focus dependency on the hidden new root: invisible choices
                    # cannot become clickable while the previous scene is displayed.
                    result=self.committed_root if self.committed_root is not None else renpy.Render(root.width,root.height)
                    return self.present_root(result)
                if active:
                    self.committed_root=root
                    self.committed_marks=list(self.frame_marks)
                    self.story_assets=set(self.active_assets)
                    if not resume_seed and not self.frame_waiting: self.stats["atomicCommits"]+=1
                else:
                    self.committed_root=None
                    self.committed_marks=[]
                return self.present_root(root)

            def get_target(self,key,static):
                target=self.targets.get(key)
                if target is None:
                    target={"key":key,"epoch":self.new_epoch(),"static":static,"signature":None,
                        "hash":None,"current":None,"requested":None,"nextCapture":0,"seen":self.now(),
                        "transitionChoice":False,"transitionActive":False}
                    self.targets[key]=target
                target["static"],target["seen"]=static,self.now()
                self.stats["activeScene"]=str(key)[:256]
                _f_compat.move_to_end(self.targets,key)
                while len(self.targets)>128: self.targets.popitem(last=False)
                return target

            def consume_result(self):
                if self.render_depth: return
                with self.lock: item,self.completed=self.completed,None
                if item is None: return
                answer,rgba,meta=item
                target=self.targets.get(meta["target"])
                age=self.now()-meta["captured"]
                if (target is None or target["epoch"]!=meta["epoch"] or self.desired_paused
                        or meta["control"]!=self.control_revision
                        or not self.external_valid(meta)
                        or (not target["static"] and age>self.max_result_age and not meta.get("onVerified"))):
                    self.stats["droppedStale"]+=1
                    self.release_external(meta)
                    return
                try:
                    width,height=answer["width"],answer["height"]
                    gpu=answer.get("transport")=="gpu"
                    surface=None if gpu else _f_compat.surface_from_rgba(rgba,width,height)
                    entry={"surface":surface,"texture":rgba if gpu else None,"answer":answer,
                        "captured":meta["captured"],"cost":width*height*4*(1 if gpu else 3),
                        "contentSize":meta.get("contentSize",(width,height))}
                    if meta.get("onVerified") is not None:
                        # The video FIFO has its own reservation/eviction rules.
                        target["current"]=True
                        self.external_lease=None
                        meta["onVerified"](entry,meta)
                        return
                    cache_key=(meta["context"],answer["sourceToken"] if gpu else answer["sourceHash"],width,height,entry["contentSize"])
                    cost=entry["cost"]
                    old=self.cache.pop(cache_key,None)
                    if old: self.cache_bytes-=old["cost"]
                    pinned=set(self.targets[("asset",path)]["current"] for path in self.active_assets
                        if ("asset",path) in self.targets and self.targets[("asset",path)].get("current") is not None)
                    while self.cache and (len(self.cache)>=self.cache_limit or self.cache_bytes+cost>self.cache_budget):
                        evict=next((k for k in self.cache if k not in pinned),None)
                        if evict is None: return
                        old_entry=self.cache.pop(evict)
                        self.cache_bytes-=old_entry["cost"]
                    if cost>self.cache_budget: return
                    self.cache[cache_key]=entry
                    self.cache_bytes+=cost
                    self.stats["cacheBytes"]=self.cache_bytes
                    target["current"]=cache_key
                    self.asset_revision+=1
                    if meta.get("assetPath"): self.invalidate_image(meta["assetPath"])
                except Exception: self.gpu_failure("frame_upload_failed","gpu_cache")

            def render_scene(self,original,key,static,signature,fullscreen=False,allow_capture=True):
                if not self.drawing: self.sync_control_targets()
                if self.renderer is None:
                    try: self.renderer=renpy.get_renderer_info().get("renderer")
                    except Exception: self.renderer="unknown"
                    self.start()
                    if not _f_compat.supports_renderer(self.renderer): self.fail("renderer_unsupported")
                if self.error is not None or self.stopped or self.capturing or self.navigation_passthrough or self.navigation_resume_pending or self.gpu_recovering: return original,None
                target=self.get_target(key,static)
                self.consume_result()
                paused=self.frame_control[1] if self.drawing else self.desired_paused
                if paused: return original,None
                now=self.now()
                changed=target["signature"]!=signature
                if static and changed:
                    target["epoch"]=self.new_epoch()
                    target["current"]=target["hash"]=target["requested"]=None
                    target["signature"]=signature
                    target["nextCapture"]=0
                with self.lock:
                    waiting_identity=self.pending[2]["identity"] if self.pending else None
                    completed_identity=self.completed[2]["identity"] if self.completed else None
                    gpu_identity=self.gpu_job[1]["identity"] if self.gpu_job else None
                    awaiting=target["requested"] is not None and target["requested"] in (self.inflight,waiting_identity,completed_identity,gpu_identity)
                if static and not changed and target["hash"] is not None and (target["current"] in self.cache or awaiting):
                    self.stats["captureBypassStatic"]+=1
                elif allow_capture and self.connected and now>=target["nextCapture"]:
                    target["nextCapture"]=now+self.interval
                    if self.transport=="gpu":
                        self.gpu_submit_scene(original,target,key,signature)
                    else:
                        self.capture_cpu_scene(original,target,key,signature)
                selected=target["current"]
                entry=self.cache.get(selected)
                if entry is None:
                    self.frame_waiting=True
                    return self.mark_waiting(original),None
                age=now-entry["captured"]
                try:
                    result=self.render_entry(entry,original.width,original.height)
                    result.depends_on(original,focus=True)
                    _f_compat.move_to_end(self.cache,selected)
                    self.sample("resultAgeMs",age*1000)
                    return result,dict(entry["answer"],ageMs=round(age*1000,3),fullscreen=fullscreen,target="fullscreen" if fullscreen else "scene")
                except Exception:
                    self.gpu_failure("frame_upload_failed","gpu_display")
                    return original,None

            def capture_cpu_scene(self,original,target,key,signature,extra=None):
                    if not self.idle_slot(): return False
                    try:
                        started=self.now()
                        self.capturing=True
                        rgba,width,height=self.capture(original)
                        digest=_f_hash.sha256(rgba).hexdigest()
                        self.stats["captures"]+=1
                        self.sample("captureMs",(self.now()-started)*1000)
                        target["hash"],target["signature"]=digest,signature
                        cache_key=(self.context_generation,digest,width,height,extra.get("contentSize",(width,height)) if extra else (width,height))
                        if cache_key in self.cache and not (extra and extra.get("onVerified")):
                            # Exact current pixels validate a looping frame even when the
                            # cached NR evaluation is older than the dynamic age limit.
                            self.cache[cache_key]["captured"]=started
                            target["current"]=cache_key
                            _f_compat.move_to_end(self.cache,cache_key)
                            self.stats["reused"]+=1
                            return True
                        else:
                            identity=(target["epoch"],digest,width,height,self.control_revision)
                            with self.lock:
                                pending_identity=self.pending[2]["identity"] if self.pending else None
                                completed_identity=self.completed[2]["identity"] if self.completed else None
                                if identity in (self.inflight,pending_identity,completed_identity):
                                    self.stats["duplicateSource"]+=1
                                else:
                                    self.sequence+=1
                                    request={"type":"render_frame","sequence":self.sequence,"generation":target["epoch"],
                                        "controlRevision":self.control_revision,"sourceHash":digest,
                                        "width":width,"height":height,"bytes":len(rgba)}
                                    meta={"target":key,"epoch":target["epoch"],"context":self.context_generation,
                                        "control":self.control_revision,"identity":identity,"captured":started}
                                    if extra: meta.update(extra)
                                    request.update(dynamic=bool(meta.get("dynamic",not target["static"])),
                                        temporalKey=meta.get("temporalKey",self.temporal_key(key)),
                                        temporalReset=bool(meta.get("temporalReset",target.get("current") is None)),
                                        sampleTime=meta.get("sampleTime",started))
                                    if self.pending is not None: self.stats["replacedPending"]+=1
                                    self.pending=(request,rgba,meta)
                                    target["requested"]=identity
                                    self.stats["submitted"]+=1
                                    self.signal.set()
                                    return True
                    except Exception: self.fail("frame_capture_failed")
                    finally: self.capturing=False

            def collect_marks(self,root):
                if (root is self.mark_root and self.mark_snapshot is not None
                        and not getattr(root,"cache_killed",False) and not getattr(root,"killed",False)):
                    marks,assets,waiting,media_seen=self.mark_snapshot
                    self.frame_marks=list(marks)
                    self.active_assets.update(assets)
                    self.media_seen.update(media_seen)
                    self.frame_waiting=self.frame_waiting or waiting
                    return
                marks=[]
                todo=[root]
                seen=set()
                while todo and len(seen)<2048:
                    node=todo.pop()
                    if id(node) in seen: continue
                    seen.add(id(node))
                    # A cache-retired Render still has children worth visiting (and
                    # surface/texture leaves need not have any owner metadata).
                    for owner in (getattr(node,"render_of",None) or ()):
                        if isinstance(owner,_DlssSceneLayer) and owner.selected_render is node and owner.selection is not None:
                            marks.extend(owner.selection if isinstance(owner.selection,(_f_builtins.list,tuple)) else [owner.selection])
                        elif isinstance(owner,_DlssProof):
                            marks.extend(owner.marks)
                            self.active_assets.update(mark["assetPath"] for mark in owner.marks if mark.get("assetPath"))
                            self.media_seen.update((mark.get("mediaLayer"),mark["assetPath"]) for mark in owner.marks
                                if mark.get("assetPath") and mark.get("mediaLayer") is not None)
                        elif isinstance(owner,_DlssPending):
                            self.frame_waiting=True
                            self.active_assets.update(owner.assets)
                        elif isinstance(owner,_DlssObserved):
                            self.active_assets.update(owner.assets)
                            self.media_seen.update((owner.layer,path) for path in owner.assets)
                    for entry in (getattr(node,"children",None) or ()): todo.append(entry[0])
                self.frame_marks=marks
                self.mark_root=root
                self.mark_snapshot=(list(marks),set(self.active_assets),bool(self.frame_waiting),set(self.media_seen))

            def did_draw(self):
                revision,paused=self.frame_control if self.drawing else (self.control_revision,self.desired_paused)
                enhanced=bool(self.frame_marks) and not paused and self.error is None and not self.stopped
                item=dict(self.frame_marks[-1]) if enhanced else {}
                item.update(mode="enhanced" if enhanced else "original",sourceControlRevision=item.get("controlRevision"),controlRevision=revision,
                    displayPaused=paused,at=self.now())
                self.last_present=item
                self.stats["presented" if enhanced else "original"]+=1
                if self.error is not None or self.stopped: return
                with self.lock:
                    if revision!=self.control_revision or paused!=self.desired_paused:
                        self.redraw_needed=True
                        return
                    game_notifications=False
                    if self.notifications is not None:
                        game_notifications=bool(self.notifications.after_draw(enhanced,revision,paused))
                    for mark in self.frame_marks if enhanced else []:
                        gpu=mark.get("transport")=="gpu"
                        names=("sequence","generation","controlRevision","sourceToken","width","height","workerPid","fenceHandle","fenceValue","adapterLuid") if gpu else ("sequence","generation","controlRevision","sourceHash")
                        identity=tuple(mark[name] for name in names)
                        report_key=identity+(revision,)
                        if report_key in self.reported: continue
                        if len(self.outbox)>=128: break
                        self.reported.add(report_key)
                        if len(self.reported)>2048: self.reported=set([report_key])
                        acknowledgement=dict(zip(names,identity),type="gpu_present" if gpu else "presented",bytes=0)
                        acknowledgement["displayRevision"]=revision
                        acknowledgement["gameNotifications"]=game_notifications
                        self.outbox.append(acknowledgement)
                    if self.control_revision>self.applied_revision and (paused or enhanced):
                        self.applied_revision=self.control_revision
                        self.outbox=[message for message in self.outbox if message.get("type")!="display_state"]
                        self.outbox.append({"type":"display_state","scope":"frame","applied":True,
                            "controlRevision":revision,"displayPaused":paused,
                            "enhancedVisible":enhanced,"gameNotifications":game_notifications})
                    self.signal.set()

            @staticmethod
            def menu_context():
                try:
                    # Story choices do not set _menu. They are interactive UI just
                    # like the preferences/main menu and must never wait on artwork.
                    return bool(getattr(renpy.context(),"_menu",False) or getattr(renpy.context(),"_main_menu",False)
                        or renpy.get_screen("choice") is not None)
                except Exception: return False

            def reset_context(self,discard_textures=False):
                _f_compat.set_presentation_waiting(False)
                if self.video is not None: self.video.reset()
                with self.lock:
                    self.context_generation=self.new_epoch()
                    self.pending=self.completed=None
                    if discard_textures:
                        self.targets.clear()
                        self.cache.clear()
                        self.cache_bytes=0
                        self.assets.clear()
                        self.image_refs.clear()
                        self.story_assets.clear()
                    else:
                        # A menu, rollback or load changes story state, not the GL
                        # context. Immutable prepared image pixels remain reusable.
                        for key,target in list(self.targets.items()):
                            if not target["static"]:
                                self.targets.pop(key,None)
                            else:
                                target["epoch"]=self.new_epoch()
                                target["requested"]=None
                    self.retry_external=None
                    self.external_lease=None
                    self.committed_root=None
                    self.committed_marks=[]
                    self.navigation_resume_pending=False
                    self.presentation_waiting=self.frame_waiting=False
                    self.scene_wait_started=None
                    self.native_pending=False
                    self.invalidated_display_state=None
                    self.mark_root=self.mark_snapshot=None
                    self.media_choices={}
                    self.media_seen=set()
                    self.stats["cacheBytes"]=self.cache_bytes
                    self.redraw_needed=True

            def poll(self):
                self.sync_navigation()
                if not self.started:
                    try: self.renderer=renpy.get_renderer_info().get("renderer")
                    except Exception: return
                    self.start()
                    if not _f_compat.supports_renderer(self.renderer): self.fail("renderer_unsupported")
                if self.redraw_needed or self.completed is not None or self.work_pending():
                    if ((renpy.display.video.fullscreen or self.movie_override)
                            and self.error is None and self.now()<self.next_video_draw): return
                    self.redraw_needed=False
                    alive=[]
                    for reference in self.layer_refs:
                        layer=reference()
                        if layer is not None:
                            renpy.redraw(layer,0)
                            alive.append(reference)
                    self.layer_refs=alive[-32:]
                    renpy.game.interface.force_redraw=True

            def stop(self):
                if _f_compat is not None: _f_compat.set_presentation_waiting(False)
                if self.video is not None: self.video.reset()
                self.stopped=True
                self.pending=self.completed=None
                self.cache.clear()
                self.targets.clear()
                self.cache_bytes=0
                self.assets.clear()
                self.image_refs.clear()
                self.story_assets.clear()
                self.commands=[]
                self.retry_external=None
                self.external_lease=None
                self.committed_root=None
                self.committed_marks=[]
                self.mark_root=self.mark_snapshot=None
                self.media_choices={}
                self.media_seen=set()
                self.presentation_waiting=False
                self.scene_wait_started=None
                self.native_pending=False
                self.outbox=[]
                if self.native is not None:
                    try: self.gpu_close()
                    except Exception: pass
                self.gpu_reconfiguring=self.gpu_can_close=False
                self.gpu_retirement=self.gpu_command=None
                self.signal.set()
                if self.connection is not None:
                    try: self.connection.shutdown(_f_socket.SHUT_RDWR)
                    except Exception: pass

        class _DlssProof(renpy.Displayable):
            def __init__(self,marks):
                super(_DlssProof,self).__init__()
                self.marks=list(marks)
            def visit(self): return []

        class _DlssPending(renpy.Displayable):
            def __init__(self,assets=()):
                super(_DlssPending,self).__init__()
                self.assets=tuple(assets)
            def visit(self): return []

        class _DlssObserved(renpy.Displayable):
            """Native artwork still participates in bounded background preparation."""
            def __init__(self,assets=(),layer=None):
                super(_DlssObserved,self).__init__()
                self.assets=tuple(assets)
                self.layer=layer
            def visit(self): return []

        class _DlssNativeLayerScope(object):
            # Values of a weak-key cache must not retain the original layer box.
            def __init__(self, layer):
                self.layer=layer
                self.compose_mode=None

        class _DlssSceneLayer(renpy.Displayable):
            def __init__(self,child,layer="master"):
                super(_DlssSceneLayer,self).__init__()
                self.child=child
                self.layer=layer
                self.selection=self.selected_render=None
                self.compose_mode=None
                _f_session.layer_refs=[reference for reference in _f_session.layer_refs if reference() is not None][-31:]
                _f_session.layer_refs.append(_f_weakref.ref(self))
            def visit(self): return [self.child]
            def event(self,event,x,y,st): return self.child.event(event,x,y,st)
            def child_render(self,width,height,st,at,mode):
                self.prepare_mode(mode)
                prior=_f_session.asset_composition
                prior_realtime,prior_layer=_f_session.media_realtime,_f_session.media_layer
                _f_session.asset_composition=mode[0]=="assets"
                _f_session.media_realtime=self.layer!="master" or _f_session.menu_realtime
                _f_session.media_layer=self
                try: return renpy.render(self.child,width,height,st,at)
                finally:
                    _f_session.asset_composition=prior
                    _f_session.media_realtime,_f_session.media_layer=prior_realtime,prior_layer
            def prepare_mode(self,mode=None):
                if mode is None: mode=self.composition_mode()
                if mode!=self.compose_mode:
                    _f_session.invalidate_branch(self.child)
                    self.compose_mode=mode
            @staticmethod
            def composition_mode():
                if (not _f_session.drawing or _f_session.capturing or renpy.display.video.fullscreen
                        or _f_session.desired_paused or _f_session.gpu_recovering or _f_session.error is not None or _f_session.stopped):
                    return ("raw",)
                if _f_session.navigation_passthrough:
                    return ("raw",_f_session.navigation_revision)
                if _f_session.navigation_resume_pending:
                    return ("raw",_f_session.navigation_revision,"resume")
                return ("assets",_f_session.control_revision,_f_session.context_generation,_f_session.navigation_revision)

            @staticmethod
            def prepare_native(box,name):
                scope=_f_session.native_layer_scopes.get(box)
                if scope is None:
                    scope=_DlssNativeLayerScope(name)
                    _f_session.native_layer_scopes[box]=scope
                    _f_session.layer_refs=[reference for reference in _f_session.layer_refs if reference() is not None][-31:]
                    _f_session.layer_refs.append(_f_weakref.ref(box))
                scope.layer=name
                mode=_DlssSceneLayer.composition_mode()
                if mode!=scope.compose_mode:
                    # Called ahead of the root render; a late-created layer uses the
                    # deferred queue and cannot retire a half-built sibling/parent.
                    for child in box.visit(): _f_session.invalidate_branch(child)
                    scope.compose_mode=mode
                return scope,mode

            @staticmethod
            def render_native(box,name,original,width,height,st,at):
                scope,mode=_DlssSceneLayer.prepare_native(box,name)
                prior=_f_session.asset_composition
                prior_realtime,prior_layer=_f_session.media_realtime,_f_session.media_layer
                _f_session.asset_composition=mode[0]=="assets"
                _f_session.media_realtime=name!="master" or _f_session.menu_realtime
                _f_session.media_layer=scope
                try:
                    result=original(box,width,height,st,at)
                    if mode[0]=="assets":
                        _f_session.stats["mediaLayers"]+=1
                        if _f_session.frame_waiting: renpy.redraw(box,_f_session.interval)
                    return result
                finally:
                    _f_session.asset_composition=prior
                    _f_session.media_realtime,_f_session.media_layer=prior_realtime,prior_layer

            def render(self,width,height,st,at):
                self.selection=None
                # Render image leaves before transforms, then let the engine compose
                # screens, text, hitboxes, transitions and extra layers normally. Never
                # send a mixed screen (or a previously enhanced movie) back through NR.
                # A mode change invalidates the *whole* branch, including ImageReference
                # and screen caches that may have cached raw art before this layer ran.
                # Image completions invalidate just their original render owners and
                # parents. Unrelated text/screens no longer undergo a full tree scan.
                mode=self.composition_mode()
                result=self.child_render(width,height,st,at,mode)
                self.selected_render=result
                if mode[0]=="assets":
                    _f_session.stats["mediaLayers"]+=1
                    if _f_session.frame_waiting and not _f_session.native_pending: renpy.redraw(self,_f_session.interval)
                return result

        _f_session=None
        _f_install_stage="configuration"
        _f_image_file_original=_f_compat.method_function(renpy.display.im.Image.render) if _f_compat is not None else None
        _f_image_base_original=_f_compat.method_function(renpy.display.im.ImageBase.render) if _f_compat is not None else None
        def _f_image_original(image,*args):
            function=_f_image_file_original if isinstance(image,renpy.display.im.Image) else _f_image_base_original
            return function(image,*args)
        try:
            _f_port=int(_f_os.environ.get("EN_CN_LT_DLSS5_PORT","0"))
            _f_token=_f_os.environ.get("EN_CN_LT_DLSS5_TOKEN","")
            _f_plan=_f_os.environ.get("EN_CN_LT_DLSS5_PLAN","")
            if 0<_f_port<65536 and len(_f_token)>=32 and _f_os.path.isabs(_f_plan):
                _f_session=_DlssSceneSession(_f_port,_f_token,_f_plan)
                if _f_compat is None: raise RuntimeError("Ren'Py adapter unavailable")
                _f_install_stage="capability"
                _f_session.engine_capability=_f_compat.capability()
                _f_session.context_generation=0
                _f_install_stage="media_layers"
                _f_compat.install_media_layers(_DlssSceneLayer)
                _f_install_stage="image_hooks"
                def _f_image_render(image,width,height,st,at):
                    original=_f_image_original(image,width,height,st,at)
                    if ((_f_session.asset_composition or _f_session.navigation_resume_pending) and _f_session.drawing and not _f_session.capturing
                            and not _f_session.media_probe and not _f_session.ui_passthrough
                            and not _f_session.desired_paused and not _f_session.navigation_passthrough and not _f_session.gpu_recovering
                            and _f_session.error is None and not _f_session.stopped):
                        path=_f_session.image_identity(image)
                        if path and _f_session.media_image(path,original,image):
                            if _f_session.navigation_resume_pending:
                                # Admit the actual stopped artwork for immediate
                                # preparation, but keep this complete seed frame raw.
                                result=renpy.Render(original.width,original.height)
                                result.blit(original,(0,0),focus=True)
                                layer=_f_session.media_layer.layer if _f_session.media_layer is not None else None
                                return _f_session.attach_render_marker(result,_DlssObserved([path],layer))
                            entry=_f_session.asset_entry(path)
                            if _f_session.media_realtime and _f_session.media_layer is not None:
                                choices=_f_session.media_choices
                                choice_key=(_f_session.media_layer.layer,path)
                                if choice_key not in choices: choices[choice_key]=entry is not None
                                if not choices[choice_key]:
                                    result=renpy.Render(original.width,original.height)
                                    result.blit(original,(0,0),focus=True)
                                    return _f_session.attach_render_marker(result,_DlssObserved([path],_f_session.media_layer.layer))
                            if entry is not None:
                                result=_f_session.render_entry(entry,original.width,original.height)
                                # Original alpha/focus masks still define imagebuttons.
                                result.depends_on(original,focus=True)
                                layer=_f_session.media_layer.layer if _f_session.media_layer is not None else None
                                return _f_session.register_render_marks(result,[dict(entry["answer"],target="asset",assetPath=path,mediaLayer=layer,fullscreen=False)])
                            if not _f_session.native_pending: renpy.redraw(image,_f_session.interval)
                            return _f_session.mark_waiting(original,[path])
                    return original
                renpy.display.im.Image.render=_f_image_render
                renpy.display.im.ImageBase.render=_f_image_render
                # Native text may contain displayable glyphs. Its render scope always
                # stays raw; large artwork inside an ImageButton remains eligible.
                def _f_native_ui(original):
                    def render(owner,*args,**kwargs):
                        prior=_f_session.ui_passthrough
                        _f_session.ui_passthrough=True
                        try: return original(owner,*args,**kwargs)
                        finally: _f_session.ui_passthrough=prior
                    return render
                renpy.text.text.Text.render=_f_native_ui(renpy.text.text.Text.render)
                _f_notifications_factory=getattr(renpy,"_en_cn_dlss5_notifications",None)
                if _f_notifications_factory is not None:
                    try: _f_session.notifications=_f_notifications_factory(_f_session)
                    except Exception: _f_session.notifications=None
                _f_video_factory=getattr(renpy,"_en_cn_dlss5_video",None)
                _f_install_stage="video_hooks"
                if _f_video_factory is not None:
                    _f_session.video=_f_video_factory(_f_session)
                    _f_session.video.install()
                _f_original_render=renpy.display.render.render_screen
                _f_install_stage="draw_hooks"
                _f_original_draw=renpy.display.core.Interface.draw_screen
                def _f_notify(root):
                    if _f_session.notifications is not None and _f_session.drawing:
                        return _f_session.notifications.compose(root)
                    return root
                def _f_render(*args,**kwargs):
                    original=_f_session.render_root(_f_original_render,*args,**kwargs)
                    if _f_session.capturing: return original
                    if not _f_session.drawing:
                        if (_f_session.committed_root is not None and not _f_session.desired_paused
                                and not _f_session.navigation_passthrough and not _f_session.menu_realtime
                                and not _f_session.gpu_recovering and _f_session.error is None and not _f_session.stopped):
                            if getattr(_f_session.committed_root,"killed",False):
                                _f_session.retire_presentation()
                                return original
                            result=_f_session.present_root(_f_session.committed_root)
                            renpy.display.render.screen_render=result
                            return result
                        return original
                    if renpy.display.video.fullscreen and _f_session.error is None and not _f_session.stopped:
                        movie=renpy.display.video.render_movie("movie",original.width,original.height)
                        if movie is None and _f_session.video is not None and "movie" in _f_session.video.states:
                            # Let the video handoff retain its bounded last valid
                            # frame when the engine decoder is between segments.
                            movie=original
                        if movie is not None:
                            renpy.display.video.fullscreen=False
                            _f_session.movie_override=True
                            channel=renpy.audio.audio.channels.get("movie")
                            playing=channel.get_playing() if channel is not None else None
                            if _f_session.video is not None:
                                result,marks,waiting,handled=_f_session.video.render("movie",playing,movie,fullscreen=True)
                                if not handled: result=movie
                            else:
                                result,mark=_f_session.render_scene(movie,("fullscreen",playing,_f_session.channel_epoch("movie")),False,None,True)
                                marks=[mark] if mark else []
                            result.depends_on(original,focus=True)
                            result=_f_session.register_render_marks(result,marks)
                            result=_f_notify(_f_session.commit_root(result))
                            renpy.display.render.screen_render=result
                            return result
                    error_before=_f_session.error
                    result=_f_session.commit_root(original)
                    if error_before is None and _f_session.error is not None:
                        # Rebuild raw leaves now, in this same frame. Discard all enhanced leaves on terminal failure.
                        result=_f_session.render_root(_f_original_render,*args,**kwargs)
                    result=_f_notify(result)
                    renpy.display.render.screen_render=result
                    return result
                def _f_draw(interface,root_widget,fullscreen_video,draw):
                    prior,movie=_f_session.drawing,renpy.display.video.fullscreen
                    _f_compat.observe_interaction(root_widget)
                    # Poll pending samples at a bounded cadence even when the native
                    # decoder has not produced another frame. Keep its audio clock.
                    draw=bool(draw or (fullscreen_video and _f_session.now()>=_f_session.next_video_draw and not _f_session.desired_paused
                        and not _f_session.navigation_passthrough and _f_session.error is None and not _f_session.stopped)
                        or (_f_session.notifications is not None and _f_session.notifications.needs_draw()))
                    _f_session.drawing=draw
                    if draw and fullscreen_video:
                        _f_session.next_video_draw=_f_session.now()+max(1.0/30.0,_f_session.interval)
                    _f_session.movie_override=False
                    _f_session.frame_marks=[]
                    try:
                        if draw: _f_session.begin_frame()
                        result=_f_original_draw(interface,root_widget,fullscreen_video,draw)
                        if draw:
                            _f_session.did_draw()
                            if _f_session.video is not None: _f_session.video.after_frame()
                            _f_session.prefetch_step()
                            _f_session.schedule_work()
                        return result
                    finally:
                        _f_session.drawing=prior
                        if _f_session.movie_override: renpy.display.video.fullscreen=movie
                        _f_session.movie_override=False
                renpy.display.render.render_screen=_f_render
                renpy.display.core.Interface.draw_screen=_f_draw
                _f_install_stage="callbacks"
                _f_compat.install_callbacks(_f_session)
                _f_install_stage="input"
                _f_compat.install_input_gate(_f_session)
        except Exception:
            if _f_session is not None:
                _f_session.start()
                _f_exception=_f_sys.exc_info()[1]
                _f_session.fail(getattr(_f_exception,"reason","renpy_api_unsupported"),
                    "init_"+_f_install_stage,type(_f_exception).__name__+": "+str(_f_exception))

    _en_cn_scope_globals = _en_cn_scope_builtins.dict()
    _en_cn_scope_globals["renpy"] = renpy
    _en_cn_scope_globals["__builtins__"] = _en_cn_scope_builtins.__dict__
    _en_cn_scope_globals["__name__"] = "_en_cn_dlss5_private"
    # Ren'Py WrapNode rewrites literals to these constructors. Bridge state
    # remains ordinary Python data, separate from rollback and save state.
    _en_cn_scope_globals["__renpy__dict__"] = _en_cn_scope_builtins.dict
    _en_cn_scope_globals["__renpy__list__"] = _en_cn_scope_builtins.list
    _en_cn_scope_globals["__renpy__set__"] = _en_cn_scope_builtins.set
    _en_cn_scope_code = getattr(_en_cn_dlss5_initialize, "__code__", None)
    if _en_cn_scope_code is None:
        _en_cn_scope_code = _en_cn_dlss5_initialize.func_code
    _en_cn_scope_types.FunctionType(_en_cn_scope_code, _en_cn_scope_globals)()
