# Reuse the engine's decoded video textures. Python 2.7/3 compatible.
init 997 python hide:
    # Legacy hide blocks execute with different globals and locals. Keep all
    # imports and runtime state in a closure with private function globals.
    import types as _en_cn_scope_types
    import sys as _en_cn_scope_sys
    # Python 2 can also ship a third-party builtins module without __import__.
    if _en_cn_scope_sys.version_info[0] == 2:
        import __builtin__ as _en_cn_scope_builtins
    else:
        import builtins as _en_cn_scope_builtins

    def _en_cn_dlss5_video_initialize():
        import math as _v_math

        class _DlssVideoBuffer(object):
            # One visible result per channel and one shared in-flight job.
            # Enhancement never pauses the native audio clock or fast-forward.
            max_channels = 4
            queue_budget = 64 * 1024 * 1024
            first_frame_timeout = 0.30
            stall_timeout = 0.75

            def __init__(self, session):
                self.session, self.states, self.revisions = session, {}, {}
                self.active, self.serial = None, 0
                self.decoded = {}
                self.tracks_decoded = False
                self.control = session.control_revision
                self.previous_assets = set()
                self.bypass = {}
                self.installed = False
                session.stats.update(videoPath="engine-texture", videoDecodedFrames=0,
                    videoSubmits=0, videoDuplicateBypass=0, videoStaleResults=0,
                    videoBudgetBypass=0, videoBufferBytes=0)

            def install(self):
                if self.installed: return
                self.installed = True
                player = self
                method = renpy.display.video.Movie.render
                original_render = getattr(method, "__func__", getattr(method, "im_func", method))
                original_texture = getattr(renpy.display.video, "get_movie_texture", None)
                if callable(original_texture):
                    self.tracks_decoded = True
                    def get_movie_texture(channel, *args, **kwargs):
                        # Native full-screen draws only pull when video_ready() is
                        # true. Our result/notification polling can request an extra
                        # draw between those ticks. read_video() is a consuming read
                        # on Ren'Py 7; calling it early drains future frames and can
                        # end a cutscene before its clock reaches the last frame.
                        ready = True
                        if renpy.audio.music.get_playing(channel=channel):
                            native = renpy.audio.audio.get_channel(channel)
                            ready = bool(native.video_ready())
                            mask = kwargs.get("mask_channel", args[0] if args else None)
                            if mask:
                                ready = ready and bool(renpy.audio.audio.get_channel(mask).video_ready())
                        if ready:
                            value = original_texture(channel, *args, **kwargs)
                        else:
                            value = (renpy.display.video.texture.get(channel), False)
                        # Both engines expose whether read_video supplied a NEW
                        # decoded frame. No second read, pixel hash or CPU readback.
                        if value[1]:
                            player.revisions[channel] = player.revisions.get(channel, 0) + 1
                            player.session.stats["videoDecodedFrames"] += 1
                            if len(player.revisions) > 64:
                                for old in list(player.revisions):
                                    if old not in player.states and old != channel:
                                        del player.revisions[old]
                                        break
                            player.decoded[channel] = (player.revisions[channel],
                                renpy.audio.music.get_playing(channel=channel),
                                player.session.channel_epoch(channel), value[0] is not None)
                        elif value[0] is None:
                            player.decoded[channel] = (player.revisions.get(channel, 0), None, None, False)
                        if len(player.decoded) > 64:
                            for old in list(player.decoded):
                                if old not in player.states and old != channel:
                                    del player.decoded[old]
                                    break
                        return value
                    renpy.display.video.get_movie_texture = get_movie_texture

                def movie_render(owner, width, height, st, at):
                    session = player.session
                    playback_unknown = False
                    try: playing = renpy.audio.music.get_playing(channel=owner.channel)
                    except Exception:
                        # Newer Movies register custom channels inside their native
                        # render. An optional probe must not prevent that native
                        # initialization or block rendering in audio debug mode.
                        playing, playback_unknown = None, True
                    probe = session.media_probe
                    # A Movie may render its start_image before the decoder supplies
                    # a texture. Capture that source raw, never enhance it twice.
                    if playing or playback_unknown: session.media_probe = True
                    try: original = original_render(owner, width, height, st, at)
                    finally: session.media_probe = probe
                    if (not session.drawing or session.capturing or not session.asset_composition
                            or session.media_probe or session.ui_passthrough):
                        return original
                    try: playing = renpy.audio.music.get_playing(channel=owner.channel)
                    except Exception: return original
                    result, marks, waiting, handled = player.render(owner.channel, playing, original, owner)
                    return result if handled else original
                renpy.display.video.Movie.render = movie_render

            def _position(self, channel):
                try:
                    # Public playback time is always seconds. Early Ren'Py 7.4
                    # channels return milliseconds internally; treating those as
                    # seconds looks like a seek on every decoded frame.
                    value = renpy.audio.music.get_pos(channel=channel)
                    if value is None: return None
                    value = float(value)
                    return value if value >= 0 and not _v_math.isnan(value) and not _v_math.isinf(value) else None
                except Exception: return None

            def _close(self, state):
                if state["closed"]: return
                state["closed"], state["current"], state["inflight"] = True, None, False
                self.session.targets.pop(("external", ("video", state["id"])), None)
                if self.session.external_lease is state.get("source"):
                    self.session.external_lease = None
                state["source"] = None
                retry = self.session.retry_external
                if retry is not None and retry[2].get("videoId") == state["id"]:
                    self.session.retry_external = self.session.external_lease = None
                # In-flight GPU source ownership lasts until its fence is consumed.
                # Removing the target makes the late result stale without killing it.
                if self.active is state: self.active = None

            def reset(self):
                for state in list(self.states.values()): self._close(state)
                self.states.clear()
                self.previous_assets.clear()
                self.active = None
                self.session.stats["videoBufferBytes"] = 0

            def begin_frame(self):
                if self.control != self.session.control_revision:
                    self.reset()
                    self.control = self.session.control_revision
                if (self.session.error is not None or self.session.stopped or self.session.desired_paused
                        or getattr(self.session, "navigation_passthrough", False)
                        or getattr(self.session, "navigation_resume_pending", False)):
                    self.reset()

            def after_frame(self):
                self.previous_assets = set(self.session.active_assets)
                now = self.session.now()
                for channel, state in list(self.states.items()):
                    try: playing = renpy.audio.music.get_playing(channel=channel)
                    except Exception: playing = None
                    # Keep the completed texture through a brief playlist/decoder
                    # handoff. The next render retires the job identity, not pixels.
                    if now - state["seen"] > 0.5:
                        self._close(state)
                        self.states.pop(channel, None)
                live = [item for item in self.states.values() if not item["closed"]]
                self.active = live[0] if live else None
                self.session.stats["videoBufferBytes"] = sum(
                    item["current"]["cost"] for item in live if item["current"] is not None)

            def _new(self, channel, playing, epoch, carry=None):
                if len(self.states) >= self.max_channels:
                    self.session.stats["videoBudgetBypass"] += 1
                    return None
                self.serial += 1
                state = {"id":"video-%d" % self.serial, "channel":channel, "playing":playing,
                    "epoch":epoch, "closed":False, "seen":self.session.now(), "current":None,
                    "inflight":False, "submitted":0.0, "next_submit":0.0,
                    "source_revision":None, "last_position":None, "serial":self.serial,
                    "started":self.session.now(), "last_ready":None, "first_ready":False,
                    "size":None, "presentation":None, "carry_deadline":None}
                state["minimum_revision"], state["last_seen_revision"] = -1, -1
                if carry is not None:
                    state["current"], state["carry_deadline"], state["size"] = carry
                self.states[channel] = self.active = state
                return state

            def _turn(self, state):
                now = self.session.now()
                ready = [item for item in self.states.values() if not item["closed"] and not item["inflight"]
                    and now - item["seen"] <= 0.5 and now >= item["next_submit"]
                    and item["source_revision"] != self.revisions.get(item["channel"], 0)]
                return bool(ready) and min(ready, key=lambda item:
                    (item["current"] is not None, item["submitted"], item["serial"])) is state

            def _submit(self, state, original, revision, position):
                session = self.session
                if (not session.idle_slot() or not session.connected or state["inflight"]
                        or not self._turn(state)): return
                # Current art precedes videos; future route images only use spare slots.
                if any(session.asset_entry(path) is None and not session.asset_record(path)["disabled"]
                        for path in self.previous_assets | session.active_assets): return
                canvas, size = session.asset_canvas(original)
                cost = int(canvas.width * canvas.height) * 4 * (1 if session.transport == "gpu" else 3)
                used = sum(item["current"]["cost"] for item in self.states.values() if item["current"] is not None)
                if used + cost > self.queue_budget:
                    session.stats["videoBudgetBypass"] += 1
                    return
                submitted_at = session.now()
                metadata = {"dynamic":True, "temporalKey":state["id"],
                    "temporalReset":not state["first_ready"],
                    "sampleTime":position if position is not None else submitted_at,
                    "videoId":state["id"], "frameIndex":revision, "contentSize":size}
                player = self
                metadata["externalValid"] = lambda: player.states.get(state["channel"]) is state and not state["closed"]
                def verified(entry, submitted):
                    if player.states.get(state["channel"]) is not state or state["closed"]: return
                    state["inflight"] = False
                    state["source"] = None
                    if (getattr(session, "navigation_passthrough", False)
                            or session.now() - submitted_at > session.max_result_age):
                        session.stats["videoStaleResults"] += 1
                        state["source_revision"] = None
                        return
                    # Latest completed sample replaces one result, with no backlog.
                    entry["contentSize"] = size
                    state["current"] = entry
                    state["last_ready"] = session.now()
                    state["first_ready"], state["carry_deadline"] = True, None
                    interval = entry["answer"].get("recommendedIntervalMs", session.interval * 1000.0)
                    try: interval = max(session.interval, min(0.25, float(interval) / 1000.0))
                    except (TypeError, ValueError): interval = session.interval
                    state["next_submit"] = submitted_at + interval
                    session.redraw_needed = True
                if session.submit_external_render(canvas, ("video", state["id"], revision), metadata, verified):
                    state["inflight"], state["submitted"], state["source_revision"] = True, submitted_at, revision
                    state["source"] = canvas
                    session.stats["videoSubmits"] += 1

            def render(self, channel, playing, original, owner=None, fullscreen=False):
                try:
                    return self._render(channel, playing, original, owner, fullscreen)
                except Exception as error:
                    # Only our enhancement path is contained. Exceptions from the
                    # game's original Movie.render still retain their own traceback.
                    try: renpy.display.log.write("DLSS5 video bypass: %s: %s", type(error).__name__, str(error))
                    except Exception: pass
                    self._bypass(channel, playing, self.session.channel_epoch(channel))
                    return original, [], False, True

            def _bypass(self, channel, playing, epoch):
                # A failed/slow clip stays native until the next playback. Never
                # alternate lighting as late samples arrive, and bound retained IDs.
                if len(self.bypass) >= 16 and channel not in self.bypass: self.bypass.clear()
                self.bypass[channel] = (playing, epoch, self.session.control_revision)
                state = self.states.pop(channel, None)
                if state is not None: self._close(state)
                self.session.stats["videoNativeBypass"] = self.session.stats.get("videoNativeBypass", 0) + 1

            def _queued(self, channel):
                try:
                    audio = renpy.audio.audio.get_channel(channel)
                    return bool(audio.queue or audio.loop) and not getattr(audio, "wait_stop", False)
                except Exception: return False

            def _carry(self, state, now, size):
                if state is None or state["closed"] or state["current"] is None: return None
                if now - state["seen"] > self.first_frame_timeout: return None
                if size is not None and state["size"] is not None and size != state["size"]: return None
                deadline = now + self.first_frame_timeout if state["first_ready"] else state["carry_deadline"]
                if deadline is None or now >= deadline: return None
                return state["current"], deadline, state["size"]

            def _picture(self, state, original, fullscreen, hold=False):
                size = state["size"] or (original.width, original.height)
                picture = self.session.render_entry(state["current"], size[0], size[1])
                picture.depends_on(original, focus=True)
                mark = dict(state["current"]["answer"], fullscreen=fullscreen, target="video")
                if hold:
                    mark["handoffHold"] = True
                    self.session.stats["videoHandoffHolds"] = self.session.stats.get("videoHandoffHolds", 0) + 1
                picture = self.session.register_render_marks(picture, [mark])
                self.session.redraw_needed = True
                return picture, [mark], False, True

            def _render(self, channel, playing, original, owner=None, fullscreen=False):
                session = self.session
                if (session.desired_paused or session.error is not None or session.stopped
                        or session.gpu_recovering
                        or getattr(session, "navigation_passthrough", False)
                        or getattr(session, "navigation_resume_pending", False)):
                    if session.gpu_recovering and playing:
                        self._bypass(channel, playing, session.channel_epoch(channel))
                    self.reset()
                    return original, [], False, True
                if not playing:
                    state = self.states.get(channel)
                    if state is not None and self._queued(channel):
                        carry = self._carry(state, session.now(), None)
                        if carry is not None:
                            # A transient no-playing result must not renew this
                            # deadline on every draw or retain a stopped video.
                            state["first_ready"] = False
                            state["carry_deadline"] = carry[1]
                            return self._picture(state, original, fullscreen, True)
                    if state is not None:
                        self._close(state)
                        self.states.pop(channel, None)
                    self.bypass.pop(channel, None)
                    return original, [], False, False
                epoch, position = session.channel_epoch(channel), self._position(channel)
                if self.bypass.get(channel) == (playing, epoch, session.control_revision):
                    return original, [], False, True
                self.bypass.pop(channel, None)
                now = session.now()
                size = (original.width, original.height) if original.width > 0 and original.height > 0 else None
                group = getattr(owner, "group", None)
                presentation = ("group", group) if group is not None else ("channel", channel)
                state = self.states.get(channel)
                carry = None
                minimum_revision = -1
                if state is not None:
                    previous = state["last_position"]
                    # A slow render consumes wall time too; it is not a forward seek.
                    elapsed = max(0.0, now - state["seen"])
                    seek = position is not None and previous is not None and (position < previous - 0.08 or position > previous + elapsed + 1.0)
                    if state["playing"] != playing or state["epoch"] != epoch or seek:
                        if seek and state["playing"] == playing and state["epoch"] == epoch:
                            minimum_revision = state["last_seen_revision"]
                        if state["presentation"] == presentation:
                            carry = self._carry(state, now, size)
                        self._close(state)
                        self.states.pop(channel, None)
                        state = None
                if state is None:
                    # Ren'Py's explicit Movie.group is a continuity contract across
                    # auto-generated channels. Never borrow an unrelated movie.
                    if carry is None and group is not None:
                        for previous_state in self.states.values():
                            if previous_state["presentation"] == presentation:
                                carry = self._carry(previous_state, now, size)
                                if carry is not None: break
                    state = self._new(channel, playing, epoch, carry)
                    if state is not None: state["minimum_revision"] = minimum_revision
                if state is None: return original, [], False, True
                state["presentation"] = presentation
                if size is not None: state["size"] = size
                state["seen"], state["last_position"] = now, position
                if ((not state["first_ready"] and (now - state["started"] >= self.first_frame_timeout
                            or state["carry_deadline"] is not None and now >= state["carry_deadline"]))
                        or (state["last_ready"] is not None and now - state["last_ready"] >= self.stall_timeout
                            and state["source_revision"] != self.revisions.get(channel, 0))):
                    self._bypass(channel, playing, epoch)
                    return original, [], False, True
                revision = self.revisions.get(channel, 0)
                state["last_seen_revision"] = revision
                decoded = self.decoded.get(channel)
                valid_source = size is not None and revision > state["minimum_revision"] and (not self.tracks_decoded or
                    decoded is not None and decoded == (revision, playing, epoch, True))
                if not valid_source:
                    session.stats["videoNoDecodedFrame"] = session.stats.get("videoNoDecodedFrame", 0) + 1
                elif state["source_revision"] == revision:
                    session.stats["videoDuplicateBypass"] += 1
                else: self._submit(state, original, revision, position)
                entry = state["current"]
                if owner is not None: renpy.redraw(owner, session.interval)
                session.redraw_needed = True
                if entry is None:
                    # Use the engine's valid frame/start image during cold startup.
                    # Manufacturing an empty Render here caused a black flash at
                    # every loop and every queued segment boundary.
                    return original, [], False, True
                return self._picture(state, original, fullscreen, not state["first_ready"] or not valid_source)

        renpy._en_cn_dlss5_video = _DlssVideoBuffer

    _en_cn_scope_globals = _en_cn_scope_builtins.dict()
    _en_cn_scope_globals["renpy"] = renpy
    _en_cn_scope_globals["__builtins__"] = _en_cn_scope_builtins.__dict__
    _en_cn_scope_globals["__name__"] = "_en_cn_dlss5_video_private"
    # Ren'Py WrapNode rewrites literals to these constructors. Bridge state
    # remains ordinary Python data, separate from rollback and save state.
    _en_cn_scope_globals["__renpy__dict__"] = _en_cn_scope_builtins.dict
    _en_cn_scope_globals["__renpy__list__"] = _en_cn_scope_builtins.list
    _en_cn_scope_globals["__renpy__set__"] = _en_cn_scope_builtins.set
    _en_cn_scope_code = getattr(_en_cn_dlss5_video_initialize, "__code__", None)
    if _en_cn_scope_code is None:
        _en_cn_scope_code = _en_cn_dlss5_video_initialize.func_code
    _en_cn_scope_types.FunctionType(_en_cn_scope_code, _en_cn_scope_globals)()
