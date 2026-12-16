# Engine bindings shared by Ren'Py 7 (Python 2.7) and Ren'Py 8 (Python 3).
# Kept outside store/save state. All GL operations run on Ren'Py's draw thread.
init 998 python hide:
    # Legacy hide blocks execute with different globals and locals. Keep all
    # imports and runtime state in a closure with private function globals.
    import types as _en_cn_scope_types
    import sys as _en_cn_scope_sys
    # Python 2 can also ship a third-party builtins module without __import__.
    if _en_cn_scope_sys.version_info[0] == 2:
        import __builtin__ as _en_cn_scope_builtins
    else:
        import builtins as _en_cn_scope_builtins

    def _en_cn_dlss5_compat_initialize():
        import sys as _dc_sys
        import ctypes as _dc_ctypes
        import atexit as _dc_atexit
        import time as _dc_time
        import inspect as _dc_inspect
        if _dc_sys.version_info[0] == 2:
            import __builtin__ as _dc_builtins
        else:
            import builtins as _dc_builtins
        _dc_range = getattr(_dc_builtins, "xrange", _dc_builtins.range)

        class _DlssCompatibilityError(Exception):
            def __init__(self, detail, reason="renpy_api_unsupported"):
                super(_DlssCompatibilityError, self).__init__(detail)
                self.reason = reason

        class _DlssEngineCompatibility(object):
            Error = _DlssCompatibilityError
            integer_types = (_dc_builtins.int, getattr(_dc_builtins, "long", _dc_builtins.int))
            string_types = (_dc_builtins.str, getattr(_dc_builtins, "unicode", _dc_builtins.str))

            def __init__(self):
                self.version = tuple(getattr(renpy, "version_tuple", (0, 0, 0)))
                self._context = None
                self._gl_context = None
                self._gl_functions = None
                self._input_installed = False
                self._voice_installed = False
                self._voice_original_pause = None
                self._voice_lease = None
                self._presentation_waiting = False
                self._afm_root = self._afm_context = self._afm_started = None
                self._afm_credit = 0.0
                self._texture_api_owner=self._texture_api_arity=None
                self._legacy_media_layers=False

            def capability(self):
                family = self.version[0] if self.version else 0
                if family not in (7, 8) or (family == 7 and self.version[:2] < (7, 3)):
                    raise self.Error("Ren'Py version is outside the 7.3+/8 adapter range", "renpy_version_unsupported")
                if _dc_sys.version_info[0] not in (2, 3):
                    raise self.Error("Unsupported embedded Python runtime")
                if not callable(getattr(renpy.display.core.Interface, "draw_screen", None)):
                    raise self.Error("The engine has no compatible draw boundary")
                self.scene_layer_api()
                return {"engineVersion": ".".join(str(i) for i in self.version[:3]),
                        "pythonMajor": _dc_sys.version_info[0],
                        "adapterName": "renpy7_legacy_gl" if self.legacy_gl() else "renpy7" if family == 7 else "renpy8",
                        "gpuEligible": not self.legacy_gl() and _dc_ctypes.sizeof(_dc_ctypes.c_void_p) == 8}

            def legacy_gl(self):
                return self.version[:2] == (7, 3)

            def supports_renderer(self, name):
                if not self.legacy_gl():
                    return name in ("gl2", "angle2")
                draw = getattr(renpy.display, "draw", None)
                return (name == "gl" and callable(getattr(draw, "render_to_texture", None))
                        and callable(getattr(draw, "draw_render_textures", None))
                        and callable(getattr(getattr(draw, "rtt", None), "render", None)))

            @staticmethod
            def scene_lists_type():
                module = getattr(renpy.display, "scenelists", None)
                return getattr(module, "SceneLists", None) or getattr(renpy.display.core, "SceneLists", None)

            def scene_layer_api(self):
                owner = self.scene_lists_type()
                if callable(getattr(owner, "transform_layer", None)):
                    return "transform_layer"
                if (callable(getattr(owner, "make_layer", None))
                        and callable(getattr(renpy.display.layout.MultiBox, "render", None))):
                    return "legacy_multibox"
                raise self.Error("The engine has no compatible scene layer boundary")

            @classmethod
            def is_integer(cls, value):
                # bool must never be accepted as a protocol counter.
                return isinstance(value, cls.integer_types) and not isinstance(value, _dc_builtins.bool)

            @classmethod
            def identity_equal(cls, left, right):
                if cls.is_integer(left) and cls.is_integer(right):
                    return left == right
                if isinstance(left, cls.string_types) and isinstance(right, cls.string_types):
                    try:
                        if isinstance(left, _dc_builtins.bytes): left = left.decode("utf-8")
                        if isinstance(right, _dc_builtins.bytes): right = right.decode("utf-8")
                        return left == right
                    except (UnicodeError, ValueError):
                        return False
                return type(left) is type(right) and left == right

            @staticmethod
            def binary(value):
                # Python 2 bytes(bytearray) does not share the Python 3 conversion contract.
                if isinstance(value, _dc_builtins.bytearray):
                    return value.decode("latin-1").encode("latin-1")
                return value

            @staticmethod
            def method_function(method):
                # Python 2 creates class-specific unbound descriptors even for an
                # inherited method. Capture the original function before patching the
                # class so ImageBase siblings (Scale/Composite) are accepted too.
                return getattr(method,"__func__",getattr(method,"im_func",method))

            @staticmethod
            def move_to_end(mapping, key):
                method = getattr(mapping, "move_to_end", None)
                if method is not None:
                    method(key)
                else:
                    value = mapping.pop(key)
                    mapping[key] = value

            def install_layer(self, layer, wrapper):
                self.capability()
                transforms = getattr(renpy.config, "layer_transforms", None)
                if transforms is not None:
                    transforms.setdefault(layer, []).append(wrapper)
                    return
                # Ren'Py 7.4 applies camera and show-layer transforms here. Wrapping the
                # completed layer, rather than make_layer(), includes both in the source.
                original = renpy.display.core.SceneLists.transform_layer
                def transform_layer(scene_lists, name, displayable, *args, **kwargs):
                    result = original(scene_lists, name, displayable, *args, **kwargs)
                    return wrapper(result) if name == layer else result
                renpy.display.core.SceneLists.transform_layer = transform_layer

            def install_media_layers(self, wrapper):
                """Wrap each real layer, including layers a game creates after init."""
                owner = self.scene_lists_type()
                if self.scene_layer_api() == "legacy_multibox":
                    self._legacy_media_layers=True
                    # Early 7.4 builds compose transforms inside make_layer. Their
                    # MoveTransition rebuilds MultiBoxes directly from scene_list.
                    # Keep those native boxes/metadata and enter enhancement only
                    # while they render, including boxes rebuilt by a transition.
                    original_render = self.method_function(renpy.display.layout.MultiBox.render)
                    def render(box, width, height, st, at):
                        name = getattr(box, "layer_name", None)
                        if name is None and getattr(box, "scene_list", None) is not None:
                            name = getattr(box, "focus_name", None)
                        if name is None:
                            return original_render(box, width, height, st, at)
                        return wrapper.render_native(box, name, original_render, width, height, st, at)
                    renpy.display.layout.MultiBox.render = render
                    return
                original = getattr(owner, "transform_layer", None)
                if not callable(original):
                    raise self.Error("The engine has no compatible media layer boundary")
                def transform_layer(scene_lists, name, displayable, *args, **kwargs):
                    result = original(scene_lists, name, displayable, *args, **kwargs)
                    media = wrapper(result, name)
                    # Match Ren'Py's own config-layer-transform envelope. MoveTransition
                    # and rollback inspect this metadata to merge individual sprites,
                    # then call transform_layer again with the reconstructed raw layer.
                    outer = renpy.display.layout.MultiBox(layout="fixed")
                    outer.add(media, 0, 0)
                    outer.layer_name = name
                    outer.untransformed_layer = displayable
                    return outer
                owner.transform_layer = transform_layer

            def install_callbacks(self, session):
                self._install_voice_gate()
                self._install_reading_clock()
                self.install_render_reset(session)
                original_stop = session.stop
                def stop():
                    self.set_presentation_waiting(False)
                    self._clear_reading_clock()
                    return original_stop()
                session.stop = stop
                def context_changed(*args, **kwargs):
                    self.set_presentation_waiting(False)
                    self._clear_reading_clock()
                    self._context = renpy.game.context()
                    session.reset_context()
                def periodic():
                    context = renpy.game.context()
                    if self._context is not None and context is not self._context:
                        context_changed()
                    self._context = context
                    session.poll()
                    if session.error is not None or session.stopped or session.desired_paused:
                        self.set_presentation_waiting(False)
                    elif self._presentation_waiting:
                        self.set_presentation_waiting(True)
                callbacks = getattr(renpy.config, "periodic_callbacks", None)
                if callbacks is None:
                    raise self.Error("The engine has no periodic callback boundary")
                callbacks.append(periodic)
                for name in ("context_callbacks", "after_load_callbacks"):
                    callbacks = getattr(renpy.config, name, None)
                    if callbacks is not None:
                        callbacks.append(context_changed)
                # 7.4 lacks context_callbacks and python_exit_callbacks. Polling observes
                # context objects directly; quit callbacks plus atexit own shutdown.
                callbacks = getattr(renpy.config, "python_exit_callbacks", None)
                if callbacks is None: callbacks = getattr(renpy.config, "quit_callbacks", None)
                if callbacks is not None: callbacks.append(session.stop)
                _dc_atexit.register(session.stop)

            def install_render_reset(self, session):
                original = renpy.display.render.free_memory
                def free_memory(*args, **kwargs):
                    # Language changes, image-cache pressure and renderer resets can
                    # kill every Render even while Python still holds it. Retire our
                    # presentation and in-flight generation before the engine does.
                    session.reset_context(discard_textures=True)
                    return original(*args, **kwargs)
                renpy.display.render.free_memory = free_memory

            def _voice_matches(self, lease):
                context = renpy.game.context()
                music = context.music.get("voice")
                return (context is lease["context"] and music is lease["music"]
                        and getattr(music, "last_changed", None) == lease["epoch"])

            def _release_voice(self):
                lease, self._voice_lease = self._voice_lease, None
                if lease is None: return
                if self._voice_matches(lease):
                    self._voice_original_pause(lease["external"], channel="voice")
                else:
                    # Context copies can retain the exact MusicContext we created.
                    # Release only that owned object, never a replacement loaded from
                    # save data or written by a subsequent voice/playback operation.
                    lease["music"].pause = lease["external"]

            def set_presentation_waiting(self, waiting):
                """Pause only the dialogue voice while its corresponding root is held."""
                self._record_reading_wait(bool(waiting))
                self._presentation_waiting = bool(waiting)
                if not self._voice_installed: return
                try:
                    if not waiting:
                        self._release_voice()
                        return
                    lease = self._voice_lease
                    if lease is not None:
                        if self._voice_matches(lease): return
                        self._release_voice()
                    context = renpy.game.context()
                    external = bool(renpy.audio.music.get_pause(channel="voice"))
                    self._voice_original_pause(True, channel="voice")
                    music = context.music.get("voice")
                    if music is not None:
                        self._voice_lease = _dc_builtins.dict(context=context, music=music,
                            external=external, epoch=getattr(music, "last_changed", None))
                except Exception:
                    # A game can replace/remove the default voice channel. Its audio
                    # extension must not turn an otherwise usable scene into an error.
                    self._release_voice_safely()

            def _release_voice_safely(self):
                try: self._release_voice()
                except Exception: self._voice_lease = None

            def _install_voice_gate(self):
                if self._voice_installed: return
                music = renpy.audio.music
                self._voice_original_pause = music.set_pause
                adapter = self
                def set_pause(value, channel="music"):
                    lease = adapter._voice_lease
                    owns = channel == "voice" and lease is not None and adapter._voice_matches(lease)
                    if owns:
                        lease["external"] = bool(value)
                        value = True
                    result = adapter._voice_original_pause(value, channel=channel)
                    if owns:
                        lease["music"] = renpy.game.context().music.get("voice")
                        lease["epoch"] = getattr(lease["music"], "last_changed", None)
                    return result
                music.set_pause = set_pause
                # Release before play/queue/stop copy MusicContext, so our temporary
                # flag cannot be inherited by a new voice epoch and become permanent.
                def playback_wrapper(original, channel_index):
                    def playback(*args, **kwargs):
                        channel = kwargs.get("channel", args[channel_index] if len(args)>channel_index else "music")
                        if channel != "voice": return original(*args, **kwargs)
                        same_context = (adapter._voice_lease is None or
                            adapter._voice_lease["context"] is renpy.game.context())
                        adapter._release_voice_safely()
                        result = original(*args, **kwargs)
                        if adapter._presentation_waiting and same_context:
                            adapter.set_presentation_waiting(True)
                        return result
                    return playback
                for name, index in (("play",1), ("queue",1), ("stop",0)):
                    original = getattr(music,name,None)
                    if callable(original): setattr(music,name,playback_wrapper(original,index))
                self._voice_installed = True

            @staticmethod
            def _reading_now():
                return getattr(_dc_time, "monotonic", _dc_time.time)()

            def _clear_reading_clock(self):
                self._afm_root = self._afm_context = self._afm_started = None
                self._afm_credit = 0.0

            def observe_interaction(self, root):
                # The engine constructs a root displayable for each interaction. A
                # new root/context starts a new credit ledger; no game clock is edited.
                context = renpy.game.context()
                if root is not self._afm_root or context is not self._afm_context:
                    self._afm_root, self._afm_context = root, context
                    self._afm_started = None
                    self._afm_credit = 0.0

            def _record_reading_wait(self, waiting):
                if self._afm_root is None: return
                now = self._reading_now()
                if waiting:
                    if self._afm_started is None: self._afm_started = now
                elif self._afm_started is not None:
                    self._afm_credit += max(0.0, now - self._afm_started)
                    self._afm_started = None

            def _install_reading_clock(self):
                original = getattr(renpy.display.behavior.SayBehavior, "event", None)
                if not callable(original): return
                adapter = self
                def event(owner, ev, x, y, st):
                    # Only AFM reads this adjusted time. Manual skip, all other
                    # displayables, ATL, movie clocks and custom timers remain native.
                    preferences = renpy.game.preferences
                    if (adapter._afm_context is renpy.game.context()
                            and getattr(preferences, "afm_enable", False)
                            and getattr(preferences, "afm_time", 0)
                            and not renpy.config.skipping):
                        credit = adapter._afm_credit
                        if adapter._afm_started is not None:
                            credit += max(0.0, adapter._reading_now() - adapter._afm_started)
                        st = max(0.0, st - credit)
                    return original(owner, ev, x, y, st)
                renpy.display.behavior.SayBehavior.event = event

            def install_input_gate(self, session):
                if self._input_installed: return
                controller = getattr(renpy.display, "controller", None)
                original = getattr(controller, "event", None)
                if not callable(original):
                    raise self.Error("The engine has no compatible event dispatch boundary")
                def event(ev):
                    ev = original(ev)
                    if (ev is None or not getattr(session, "presentation_waiting", False)
                            or session.desired_paused or session.error is not None or session.stopped
                            or bool(getattr(renpy.config,"skipping",False)) or session.menu_context()):
                        return ev
                    # Do not swallow the engine's one-shot TIMEEVENT or window/input
                    # maintenance events. Losing a pause/movie timeout here can strand
                    # the interaction even after the enhanced image has become ready.
                    for name in ("game_menu", "quit", "skip", "toggle_skip", "fast_skip", "stop_skipping"):
                        if renpy.display.behavior.map_event(ev, name):
                            return ev
                    # Native skipping() runs *after* controller.event. Swallowing the
                    # Control key here prevented it from ever entering skip mode, and
                    # swallowing key-up could leave an already held key stuck.
                    if renpy.display.behavior.map_keyup(ev,"skip"):
                        return ev
                    # Only user actions that dismiss/select the hidden story frame
                    # are held. Native timers, hover, key releases and custom event
                    # scheduling must continue to reach their owning displayables.
                    for name in ("dismiss", "button_select"):
                        if renpy.display.behavior.map_event(ev, name): return None
                    return ev
                controller.event = event
                self._input_installed = True

            def load_texture_tree(self,draw,original):
                method=draw.load_all_textures
                if self._texture_api_owner is not type(draw):
                    arity=None
                    signature=getattr(_dc_inspect,"signature",None)
                    if signature is not None:
                        try:
                            parameters=list(signature(method).parameters.values())
                            positional=[p for p in parameters if p.kind in (p.POSITIONAL_ONLY,p.POSITIONAL_OR_KEYWORD)]
                            arity=len(positional)
                        except (TypeError,ValueError): pass
                    if arity is None:
                        function=self.method_function(method)
                        code=getattr(function,"__code__",getattr(function,"func_code",None))
                        if code is not None:
                            arity=code.co_argcount
                            if code.co_varnames and code.co_varnames[0] in ("self","draw"):
                                arity-=1
                    if arity is None:
                        # Public capability added alongside the newer two-argument
                        # GL2 tree loader. 7.4.11 and 8.5.2 use the one-argument API.
                        arity=2 if hasattr(renpy.display.matrix,"MatrixStack") else 1
                    if arity not in (1,2): raise self.Error("Unsupported texture-tree loader signature")
                    self._texture_api_owner,self._texture_api_arity=type(draw),arity
                if self._texture_api_arity==2:
                    factory=getattr(renpy.display.matrix,"MatrixStack",None)
                    if factory is None: raise self.Error("The texture-tree loader needs an unavailable MatrixStack")
                    method(original,factory([1.0,0.0,0.0,1.0]))
                else:
                    method(original)

            def gpu_texture(self, original):
                draw = renpy.display.draw
                loader = getattr(draw, "texture_loader", None)
                if loader is None or not callable(getattr(loader, "render_to_texture", None)):
                    raise self.Error("The renderer exposes no offscreen texture interface")
                self.load_texture_tree(draw,original)
                properties = {"drawable_resolution": False, "mipmap": False}
                if self.version[0] == 7:
                    # 7.4 ignores drawable_resolution and scales RTT by desktop DPI. Both
                    # matrices are public in GL2Draw. This synchronous scope contains only
                    # a preloaded offscreen render and always restores engine coordinates.
                    to_draw, to_virt = draw.virt_to_draw, draw.draw_to_virt
                    identity = renpy.display.render.Matrix2D(1.0, 0.0, 0.0, 1.0)
                    try:
                        draw.virt_to_draw = identity
                        draw.draw_to_virt = identity
                        texture = loader.render_to_texture(original, properties)
                    finally:
                        draw.virt_to_draw, draw.draw_to_virt = to_draw, to_virt
                else:
                    texture = loader.render_to_texture(original, properties)
                size = (int(round(original.width)), int(round(original.height)))
                if (not texture.loaded or not texture.number
                        or (texture.texture_width, texture.texture_height) != size):
                    raise self.Error("Offscreen texture size does not match virtual scene size")
                return texture

            def _gl(self):
                c = _dc_ctypes
                kernel = c.windll.kernel32
                kernel.GetModuleHandleW.argtypes = [c.c_wchar_p]
                kernel.GetModuleHandleW.restype = c.c_void_p
                sdl = None
                # Official Ren'Py bundles SDL into librenpython.dll; other compatible
                # distributions may keep SDL2.dll separate. Resolve loaded modules only.
                for module in (u"librenpython.dll", u"SDL2.dll"):
                    handle = kernel.GetModuleHandleW(module)
                    if not handle: continue
                    candidate = c.CDLL(None, handle=handle)
                    if (hasattr(candidate, "SDL_GL_GetCurrentContext")
                            and hasattr(candidate, "SDL_GL_GetProcAddress")):
                        sdl = candidate
                        break
                if sdl is None:
                    raise self.Error("The engine's loaded SDL graphics entry points are unavailable")
                sdl.SDL_GL_GetCurrentContext.restype = c.c_void_p
                context = sdl.SDL_GL_GetCurrentContext()
                if not context: raise self.Error("No current graphics context")
                if self._gl_functions is not None and self._gl_context == context:
                    return self._gl_functions
                sdl.SDL_GL_GetProcAddress.argtypes = [c.c_char_p]
                sdl.SDL_GL_GetProcAddress.restype = c.c_void_p
                signatures = {
                    "glGetIntegerv": (None, [c.c_uint, c.POINTER(c.c_int)]),
                    "glGetString": (c.c_char_p, [c.c_uint]),
                    "glGenFramebuffers": (None, [c.c_int, c.POINTER(c.c_uint)]),
                    "glDeleteFramebuffers": (None, [c.c_int, c.POINTER(c.c_uint)]),
                    "glBindFramebuffer": (None, [c.c_uint, c.c_uint]),
                    "glFramebufferTexture2D": (None, [c.c_uint, c.c_uint, c.c_uint, c.c_uint, c.c_int]),
                    "glCheckFramebufferStatus": (c.c_uint, [c.c_uint]),
                    "glPixelStorei": (None, [c.c_uint, c.c_int]),
                    "glBindBuffer": (None, [c.c_uint, c.c_uint]),
                    "glReadPixels": (None, [c.c_int, c.c_int, c.c_int, c.c_int, c.c_uint, c.c_uint, c.c_void_p]),
                }
                functions = {}
                for name, (restype, arguments) in signatures.items():
                    address = sdl.SDL_GL_GetProcAddress(name.encode("ascii"))
                    if not address: raise self.Error("Missing graphics function: " + name)
                    functions[name] = c.WINFUNCTYPE(restype, *arguments)(address)
                functions["_sdl"] = sdl
                self._gl_context, self._gl_functions = context, functions
                return functions

            def capture_surface(self, original):
                if self.legacy_gl():
                    return self.capture_legacy_surface(original)
                # Offscreen readback also works on 7.4, whose screenshot API discards
                # alpha and renders through the screen-sized backbuffer. Never capture UI.
                texture = self.gpu_texture(original)
                width, height = texture.texture_width, texture.texture_height
                if not 64 <= width <= 3840 or not 64 <= height <= 2160:
                    raise self.Error("CPU readback size is outside the scene budget")
                c, gl = _dc_ctypes, self._gl()
                def integer(name):
                    result = c.c_int()
                    gl["glGetIntegerv"](name, c.byref(result))
                    return result.value
                version = gl["glGetString"](0x1F02) or b""
                # ANGLE2 requires ES3 for separate read/draw FBO and pack-buffer state.
                if version.startswith(b"OpenGL ES 2"):
                    raise self.Error("OpenGL ES 2 CPU readback is unsupported")
                old_draw, old_read = integer(0x8CA6), integer(0x8CAA)
                old_pack = integer(0x88ED)
                packing = [(name, integer(name)) for name in (0x0D05, 0x0D02, 0x0D03, 0x0D04)]
                framebuffer = c.c_uint()
                pixels = c.create_string_buffer(width * height * 4)
                try:
                    gl["glGenFramebuffers"](1, c.byref(framebuffer))
                    gl["glBindFramebuffer"](0x8D40, framebuffer.value)
                    gl["glFramebufferTexture2D"](0x8D40, 0x8CE0, 0x0DE1, texture.number, 0)
                    if gl["glCheckFramebufferStatus"](0x8D40) != 0x8CD5:
                        raise self.Error("The scene readback framebuffer is incomplete")
                    gl["glBindBuffer"](0x88EB, 0)
                    for name, old in packing: gl["glPixelStorei"](name, 1 if name == 0x0D05 else 0)
                    gl["glReadPixels"](0, 0, width, height, 0x1908, 0x1401, pixels)
                finally:
                    for name, old in packing: gl["glPixelStorei"](name, old)
                    gl["glBindBuffer"](0x88EB, old_pack)
                    gl["glBindFramebuffer"](0x8CA9, old_draw)
                    gl["glBindFramebuffer"](0x8CA8, old_read)
                    if framebuffer.value: gl["glDeleteFramebuffers"](1, c.byref(framebuffer))
                # Ren'Py's RTT projection has top-down texture coordinates. Its RGBA is
                # premultiplied; CPU NR input and pygame surfaces require straight alpha.
                return self.straight_surface(pixels.raw, width, height)

            def straight_surface(self, pixels, width, height):
                rgba = bytearray(pixels)
                alpha_values = rgba[3::4]
                if alpha_values.count(b"\xff") + alpha_values.count(b"\x00") != len(alpha_values):
                    for offset in _dc_range(0, len(rgba), 4):
                        alpha = rgba[offset + 3]
                        if 0 < alpha < 255:
                            for channel in (0, 1, 2):
                                rgba[offset + channel] = min(255, (rgba[offset + channel] * 255 + alpha // 2) // alpha)
                return self.surface_from_rgba(self.binary(rgba), width, height)

            def surface_from_rgba(self, rgba, width, height):
                rgba = self.binary(rgba)
                if len(rgba) != width * height * 4:
                    raise self.Error("The RGBA upload does not match its canvas")
                surface = renpy.display.pgrender.surface((width, height), True)
                if callable(getattr(surface, "from_data", None)):
                    surface.from_data(rgba)
                    return surface
                # Some pygame_sdl2 versions have neither from_data nor fromstring.
                import pygame_sdl2 as pygame
                fromstring = getattr(pygame.image, "fromstring", None)
                if callable(fromstring):
                    return fromstring(rgba, (width, height), "RGBA")
                pitch, shifts, masks = surface.get_pitch(), surface.get_shifts(), surface.get_masks()
                if (surface.get_bytesize() != 4 or not getattr(surface, "_pixels_address", None)
                        or pitch < width * 4 or pitch > (width + 64) * 4 or sorted(shifts) != [0, 8, 16, 24]
                        or any((mask & 0xffffffff) != (255 << shift) for mask, shift in zip(masks, shifts))):
                    raise self.Error("The legacy surface has no compatible RGBA buffer")
                packed = bytearray(len(rgba))
                for channel, shift in enumerate(shifts):
                    packed[shift // 8::4] = rgba[channel::4]
                c = _dc_ctypes
                pixels = c.create_string_buffer(self.binary(packed))
                surface.lock()
                try:
                    address = surface._pixels_address
                    if not address: raise self.Error("The legacy surface buffer is unavailable")
                    if pitch == width * 4:
                        c.memmove(address, pixels, len(rgba))
                    else:
                        for row in _dc_range(height):
                            c.memmove(address + row * pitch, c.addressof(pixels) + row * width * 4, width * 4)
                finally:
                    surface.unlock()
                return surface

            def capture_legacy_surface(self, original):
                """Read native RTT tiles before their FBO is released (Ren'Py 7.3).

                TextureGrid's tile array is private in these Cython builds. A scoped
                RTT delegate reads the native draw callback, without screen capture,
                UI compositing, video re-decoding or a model-renderer texture loader.
                """
                draw = renpy.display.draw
                if not self.supports_renderer("gl"):
                    raise self.Error("The legacy renderer exposes no native RTT boundary")
                width, height = int(round(original.width)), int(round(original.height))
                if not 64 <= width <= 3840 or not 64 <= height <= 2160:
                    raise self.Error("CPU readback size is outside the scene budget")
                c, gl = _dc_ctypes, self._gl()
                def integer(name):
                    value = c.c_int()
                    gl["glGetIntegerv"](name, c.byref(value))
                    return value.value
                old_draw, old_read = integer(0x8CA6), integer(0x8CAA)
                old_pack = integer(0x88ED)
                packing = [(name, integer(name)) for name in (0x0D05, 0x0D02, 0x0D03, 0x0D04)]
                old_rtt = draw.rtt
                old_scale = draw.draw_per_virt, draw.virt_to_draw, draw.draw_to_virt
                identity = renpy.display.render.Matrix2D(1.0, 0.0, 0.0, 1.0)
                rgba = bytearray(width * height * 4)
                covered = [[] for unused in _dc_range(height)]
                error_type = self.Error

                class ReadbackRtt(object):
                    def __init__(self):
                        self.depth = 0
                    def __getattr__(self, name):
                        return getattr(old_rtt, name)
                    def render(self, environ, texture, x, y, w, h, draw_func):
                        # Nested RTT must have been prepared with the original owner.
                        # Reading it as a scene would silently produce black/wrong tiles.
                        if self.depth:
                            raise error_type("Unexpected nested legacy scene RTT")
                        def read_tile(tx, ty, tw, th):
                            draw_func(tx, ty, tw, th)
                            left, top = max(0, int(tx)), max(0, int(ty))
                            right, bottom = min(width, int(tx + tw)), min(height, int(ty + th))
                            if left >= right or top >= bottom:
                                return
                            # Power-of-two tiles overlap by a border pixel. Copy only
                            # the real canvas intersection in top-down RTT coordinates.
                            row_bytes = (right - left) * 4
                            pixels = c.create_string_buffer(row_bytes * (bottom - top))
                            gl["glBindBuffer"](0x88EB, 0)
                            for name, unused in packing:
                                gl["glPixelStorei"](name, 1 if name == 0x0D05 else 0)
                            gl["glReadPixels"](left - int(tx), top - int(ty), right - left,
                                               bottom - top, 0x1908, 0x1401, pixels)
                            data = pixels.raw
                            for row in _dc_range(top, bottom):
                                target = (row * width + left) * 4
                                source = (row - top) * row_bytes
                                rgba[target:target + row_bytes] = data[source:source + row_bytes]
                                covered[row].append((left, right))
                        self.depth += 1
                        try:
                            return old_rtt.render(environ, texture, x, y, w, h, read_tile)
                        finally:
                            self.depth -= 1

                try:
                    draw.draw_per_virt = 1.0
                    draw.virt_to_draw = draw.draw_to_virt = identity
                    original.is_opaque()
                    draw.draw_render_textures(original, False)
                    draw.rtt = ReadbackRtt()
                    draw.render_to_texture(original, True)
                finally:
                    draw.rtt = old_rtt
                    draw.draw_per_virt, draw.virt_to_draw, draw.draw_to_virt = old_scale
                    for name, old in packing: gl["glPixelStorei"](name, old)
                    gl["glBindBuffer"](0x88EB, old_pack)
                    gl["glBindFramebuffer"](0x8CA9, old_draw)
                    gl["glBindFramebuffer"](0x8CA8, old_read)
                for intervals in covered:
                    end = 0
                    for left, right in sorted(intervals):
                        if left > end: break
                        end = max(end, right)
                    if end < width:
                        raise self.Error("Legacy scene RTT did not cover the complete canvas")
                return self.straight_surface(rgba, width, height)

        renpy._en_cn_dlss5_compat = _DlssEngineCompatibility()

    _en_cn_scope_globals = _en_cn_scope_builtins.dict()
    _en_cn_scope_globals["renpy"] = renpy
    _en_cn_scope_globals["__builtins__"] = _en_cn_scope_builtins.__dict__
    _en_cn_scope_globals["__name__"] = "_en_cn_dlss5_compat_private"
    # Ren'Py WrapNode rewrites literals to these constructors. Bridge state
    # remains ordinary Python data, separate from rollback and save state.
    _en_cn_scope_globals["__renpy__dict__"] = _en_cn_scope_builtins.dict
    _en_cn_scope_globals["__renpy__list__"] = _en_cn_scope_builtins.list
    _en_cn_scope_globals["__renpy__set__"] = _en_cn_scope_builtins.set
    _en_cn_scope_code = getattr(_en_cn_dlss5_compat_initialize, "__code__", None)
    if _en_cn_scope_code is None:
        _en_cn_scope_code = _en_cn_dlss5_compat_initialize.func_code
    _en_cn_scope_types.FunctionType(_en_cn_scope_code, _en_cn_scope_globals)()
