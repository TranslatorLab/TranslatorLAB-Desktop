# Passive notices are composed after the final committed scene, never into NR.
# Keep this module compatible with the Python runtimes of Ren'Py 7.4+ and 8.
init 996 python hide:
    # Legacy hide blocks execute with different globals and locals. Keep all
    # imports and runtime state in a closure with private function globals.
    import types as _en_cn_scope_types
    import sys as _en_cn_scope_sys
    # Python 2 can also ship a third-party builtins module without __import__.
    if _en_cn_scope_sys.version_info[0] == 2:
        import __builtin__ as _en_cn_scope_builtins
    else:
        import builtins as _en_cn_scope_builtins

    def _en_cn_dlss5_notifications_initialize():
        import os as _n_os
        import threading as _n_threading
        import pygame_sdl2 as _n_pygame

        class _DlssGameNotifications(object):
            # Only these application-authored reasons can appear in a notification.
            # Upstream English exceptions and filesystem paths stay in diagnostics.
            reasons = {
                "renpy_api_unsupported": (u"当前游戏的渲染接口无法接入。", u"目前遊戲的繪製介面無法接入。", "The game renderer could not be connected."),
                "renderer_unsupported": (u"当前游戏渲染器暂不支持。", u"目前遊戲繪製器暫不支援。", "The game renderer is not supported."),
                "frame_capture_failed": (u"无法读取游戏画面，已恢复原画面。", u"無法讀取遊戲畫面，已恢復原畫面。", "The game frame could not be read. Original visuals restored."),
                "frame_upload_failed": (u"无法显示增强画面，已恢复原画面。", u"無法顯示增強畫面，已恢復原畫面。", "The enhanced frame could not be displayed. Original visuals restored."),
                "frame_timeout": (u"画面处理超时，已恢复原画面。", u"畫面處理逾時，已恢復原畫面。", "Frame processing timed out. Original visuals restored."),
                "frame_dimensions": (u"游戏画面尺寸超出支持范围。", u"遊戲畫面尺寸超出支援範圍。", "The game frame exceeds the supported dimensions."),
                "frame_size_unsupported": (u"游戏画面尺寸超出支持范围。", u"遊戲畫面尺寸超出支援範圍。", "The game frame exceeds the supported dimensions."),
                "frame_budget": (u"画面缓冲空间不足，已恢复原画面。", u"畫面緩衝空間不足，已恢復原畫面。", "The frame buffer budget was exceeded. Original visuals restored."),
                "memory_pressure": (u"系统可用内存不足，已恢复原画面。", u"系統可用記憶體不足，已恢復原畫面。", "Available memory is too low. Original visuals restored."),
                "nr_unverified": (u"增强结果未通过校验，已恢复原画面。", u"增強結果未通過驗證，已恢復原畫面。", "The enhanced result could not be verified. Original visuals restored."),
                "nr_processing_failed": (u"画面处理失败，已恢复原画面。", u"畫面處理失敗，已恢復原畫面。", "Frame processing failed. Original visuals restored."),
                "video_processing_failed": (u"视频增强中断，已恢复原始播放。", u"影片增強中斷，已恢復原始播放。", "Video enhancement stopped. Original playback restored."),
                "render_failed": (u"画面增强发生错误，已恢复原画面。", u"畫面增強發生錯誤，已恢復原畫面。", "Visual enhancement failed. Original visuals restored."),
            }

            def __init__(self, session):
                self.session = session
                self.available = False
                self.failed = False
                self.started = False
                self.last_revision = 0
                self.kind = None
                self.started_at = 0.0
                self.deadline = 0.0
                self.texts = {}
                self.icons = {}
                self.scale = None
                self.failure_lock = _n_threading.Lock()
                self.pending_failure = None
                self.failure_reason = None
                self.failure_text = None
                self.failure_text_key = None
                self.language = _n_os.environ.get("EN_CN_LT_UI_LANGUAGE", "zh-Hans")
                self.font = _n_os.environ.get("EN_CN_LT_FONT", "") or "DejaVuSans.ttf"
                # Developer builds can forbid system fonts, even when the face
                # is installed on Windows. Use the bridge's mounted fallback.
                cfg = getattr(renpy, "config", None)
                if (getattr(cfg, "developer", False) and not getattr(cfg, "allow_sysfonts", False)
                        and _n_os.path.basename(self.font) == self.font):
                    self.font = "fonts/live_translator/NotoSansCJKsc-Regular.otf"
                self.black = renpy.display.imagelike.Solid("#111417")
                self.hairline = renpy.display.imagelike.Solid("#32363a")
                self.amber = renpy.display.imagelike.Solid("#ffba56")
                self.last_frame_complete = False
                self.exiting = False
                self.frame_hook = False
                self.green = renpy.display.imagelike.Solid("#76b900")
                # Older engines only supply the periodic callback. Use it to
                # wake an idle screen once, not as the animation clock.
                frames = getattr(cfg, "needs_redraw_callbacks", None)
                ticks = getattr(cfg, "periodic_callbacks", None)
                if frames is not None and ticks is not None:
                    frames.append(self._frame_due)
                    ticks.append(self._wake_exit)
                    self.frame_hook = True

            def _diagnostic(self, event, detail=""):
                # Never place paths, game text or pixels in these records.
                try:
                    renpy.display.log.write("DLSS5 notification: %s %s", event, detail)
                except Exception:
                    pass

            def _disable(self, error):
                self.available = False
                self.failed = True
                self.kind = None
                self.texts.clear()
                self.icons.clear()
                self.failure_text = None
                self.pending_failure = None
                self._diagnostic("unavailable", type(error).__name__)

            def needs_draw(self):
                return not self.failed and (self.kind is not None or self.pending_failure is not None)

            def prepare_failure(self, reason):
                # Can be called by the network thread. No Ren'Py or rendering API here.
                if not self.available or self.failed:
                    return False
                # A lost helper cannot reliably deliver the ownership flag to the UI.
                # Leave those notifications to the desktop fallback to avoid duplicates.
                if reason in ("bridge_disconnected", "helper_exited"):
                    return False
                code = reason if reason in self.reasons else "render_failed"
                with self.failure_lock:
                    self.pending_failure = code
                self.session.redraw_needed = True
                return True

            def _consume_failure(self):
                with self.failure_lock:
                    reason, self.pending_failure = self.pending_failure, None
                if reason is None:
                    return
                self.failure_reason = reason
                self._show("failed")
                self._diagnostic("failure_prepared", reason)

            def after_draw(self, enhanced, revision, paused):
                try:
                    return self._after_draw(enhanced, revision, paused)
                except Exception as error:
                    self._disable(error)
                    return False

            def _after_draw(self, enhanced, revision, paused):
                # Called only after a real draw and the main bridge's revision check.
                # Merely opening a game or prefetching an image cannot show success.
                if not self.available or self.failed:
                    return False
                if self.pending_failure is not None or self.kind == "failed":
                    return True
                kind = None
                if enhanced and not self.started:
                    self.started = True
                    kind = "started"
                if revision > self.last_revision and (paused or enhanced):
                    self.last_revision = revision
                    kind = "paused" if paused else "resumed"
                if kind is not None:
                    self._show(kind)
                    self._diagnostic("confirmed", "%s revision=%s" % (kind, revision))
                return True

            ENTER = 0.54
            EXIT = 0.39
            HOLD = 2.50
            ERROR_HOLD = 5.50

            @staticmethod
            def _clamp(value):
                return max(0.0, min(1.0, value))

            def _animate(self, seconds):
                # This API only extends an existing request. Never clear the
                # game's own frame-rate request, or drive the hold at full fps.
                if self.frame_hook and seconds > 0:
                    try:
                        renpy.maximum_framerate(seconds + 0.018)
                    except Exception:
                        pass

            def _show(self, kind):
                now = self.session.now()
                phase = 0.0
                if self.kind is not None:
                    phase = self._phase(now)
                self.kind = kind
                # Reversing an exit or replacing the label keeps the same
                # position and opacity, even on consecutive confirmed toggles.
                self.started_at = now - phase * self.ENTER
                self.deadline = self.started_at + self.ENTER + (self.ERROR_HOLD if kind == "failed" else self.HOLD)
                self.last_frame_complete = False
                self.exiting = False
                self.session.redraw_needed = True
                self._animate((1.0 - phase) * self.ENTER)

            def _phase(self, now):
                if now >= self.deadline:
                    return self._clamp(1.0 - (now - self.deadline) / self.EXIT)
                return self._clamp((now - self.started_at) / self.ENTER)

            def _frame_due(self):
                if self.failed or self.kind is None:
                    return False
                return not self.last_frame_complete or self.session.now() >= self.deadline

            def _wake_exit(self):
                if self.failed or self.kind is None or self.exiting:
                    return
                if self.session.now() >= self.deadline:
                    self.session.redraw_needed = True

            def _ease(self, value):
                value = self._clamp(value)
                return value * value * (3.0 - 2.0 * value)

            def _motion(self, now, panel_width):
                if now >= self.deadline + self.EXIT:
                    self.kind = None
                    return None
                if now >= self.deadline and not self.exiting:
                    self.exiting = True
                    # A static game can wake one periodic tick after the hold
                    # ends. Start on the actual draw, without skipping its fade.
                    if now - self.deadline < 0.075:
                        self.deadline = now
                    self._animate(self.deadline + self.EXIT - now)
                phase = self._phase(now)
                self.last_frame_complete = phase >= 1.0
                # Use one reversible timeline. Expand from the right, pull the
                # leading colour back into a rail, then reveal the label.
                # There is no fully lit dwell between the first two stages.
                slide = 1.0 - self._ease(phase / 0.26)
                wipe = 1.0 - self._ease((phase - 0.22) / 0.49)
                opacity = self._ease((phase - 0.65) / 0.35)
                return panel_width * slide, wipe, opacity

            def _geometry(self, root):
                # Fit the actual letterboxed viewport first. Virtual pixels
                # are used for drawing, physical pixels only for the DIP cap.
                rw, rh = max(1, int(root.width)), max(1, int(root.height))
                try:
                    pw, ph = renpy.get_physical_size()
                    ratio = min(float(pw) / rw, float(ph) / rh)
                    if not (0.0 < ratio < 100.0):
                        ratio = 1.0
                except Exception:
                    ratio = 1.0
                # get_physical_size already returns window units on high-DPI
                # backends. Applying interface.dpi_scale again oversizes a toast.
                # A narrow phone needs a larger fraction of its width but a
                # smaller fraction of its height. Interpolate at square sizes.
                portrait = self._clamp((1.25 - float(rw) / rh) / 0.65)
                cap = min(rw * (0.32 + 0.12 * portrait) / 220.0, rh * 0.104 / 52.0)
                scale = min(4.0, 1.0 / ratio, cap)
                # Quantize to one virtual pixel of panel height so a live
                # resize doesn't reallocate fonts and surfaces on every frame.
                scale = max(1, int(52.0 * scale + 0.001)) / 52.0
                margin = max(0, int(round(min(18 * scale, min(rw, rh) * 0.020))))
                width = min(rw - margin, max(1, int(round(220 * scale))))
                height = min(rh - margin, max(1, int(round(52 * scale))))
                return scale, width, height, margin

            def _prepare(self, scale):
                if self.scale == scale:
                    return
                self.scale = scale
                self.texts.clear()
                self.icons.clear()
                if self.language.startswith("en"):
                    labels = ("DLSS5 enabled", "DLSS5 paused", "DLSS5 resumed", "DLSS5 stopped")
                elif self.language == "zh-Hant":
                    labels = (u"DLSS5 已啟用", u"DLSS5 已暫停", u"DLSS5 已恢復", u"DLSS5 已停止")
                else:
                    labels = (u"DLSS5 已启用", u"DLSS5 已暂停", u"DLSS5 已恢复", u"DLSS5 已停止")
                for kind, label in zip(("started", "paused", "resumed", "failed"), labels):
                    self.texts[kind] = renpy.text.text.Text(label, slow=False, substitute=False,
                        font=self.font, size=max(1, int(round(17 * scale))), color="#f4f6f7",
                        outlines=[], bold=True, text_align=0.0, line_spacing=0)
                    self.texts[kind]._en_cn_dlss5_notice = True
                    side = max(2, int(round(24 * scale)))
                    smooth = getattr(getattr(_n_pygame, "transform", None), "smoothscale", None)
                    factor = 3 if smooth is not None else 1
                    size = side * factor
                    surface = renpy.display.pgrender.surface((size, size), True)
                    surface.fill((0, 0, 0, 0))
                    color = ((255, 186, 86, 255) if kind == "failed" else
                             (217, 224, 228, 255) if kind == "paused" else (144, 210, 32, 255))
                    def px(v):
                        return max(1, int(round(v * size / 24.0)))
                    def point(x, y):
                        return px(x), px(y)
                    thickness = px(2)
                    _n_pygame.draw.circle(surface, color, point(12, 12), px(11), thickness)
                    if kind == "paused":
                        for x in (8, 13):
                            _n_pygame.draw.rect(surface, color, (px(x), px(7), px(3), px(10)))
                    elif kind == "failed":
                        _n_pygame.draw.rect(surface, color, (px(11), px(6), px(2), px(8)))
                        _n_pygame.draw.circle(surface, color, point(12, 17), px(1.3))
                    elif kind == "resumed":
                        _n_pygame.draw.polygon(surface, color, (point(9, 6), point(9, 18), point(18, 12)))
                    else:
                        _n_pygame.draw.lines(surface, color, False, (point(6, 12), point(10, 16), point(18, 8)), thickness)
                    if factor > 1:
                        try:
                            surface = smooth(surface, (side, side))
                        except Exception:
                            surface = _n_pygame.transform.scale(surface, (side, side))
                    self.icons[kind] = surface

            def compose(self, root):
                if self.failed or self.session.capturing or root.width <= 0 or root.height <= 0:
                    return root
                if self.available and self.kind is None and self.pending_failure is None:
                    return root
                try:
                    self._consume_failure()
                    if (self.session.error is not None or self.session.stopped) and self.kind != "failed":
                        self.kind = None
                        return root
                    scale, width, header, margin = self._geometry(root)
                    self._prepare(scale)
                    kind = self.kind or "started"
                    pad = max(1, int(round(14 * scale)))
                    left = max(1, int(round(52 * scale)))
                    text_width = max(1, width - left - pad)
                    text = renpy.render(self.texts[kind], text_width, header, 0.0, 0.0)
                    if kind != "failed":
                        # Keep toggles the same width, with a little breathing
                        # room for wider fonts. Errors need the full text column.
                        compact = 208 if self.language.startswith("en") else 174
                        width = min(width, max(int(round(compact * scale)), left + text.width + pad))
                    height = header = min(root.height - margin, max(header, text.height + int(10 * scale)))
                    reason = None
                    if kind == "failed":
                        reason_key = (self.failure_reason, scale)
                        if self.failure_text_key != reason_key:
                            column = 2 if self.language.startswith("en") else 1 if self.language == "zh-Hant" else 0
                            label = self.reasons.get(self.failure_reason, self.reasons["render_failed"])[column]
                            self.failure_text = renpy.text.text.Text(label, slow=False, substitute=False,
                                font=self.font, size=max(1, int(round(14 * scale))),
                                color="#d9dfe2", outlines=[], text_align=0.0, line_spacing=max(0, int(2 * scale)))
                            self.failure_text._en_cn_dlss5_notice = True
                            self.failure_text_key = reason_key
                        reason = renpy.render(self.failure_text, max(1, width - 2 * pad),
                            max(1, int(160 * scale)), 0.0, 0.0)
                        height = min(int(root.height) - margin, header + reason.height + int(round(8 * scale)))
                    icon = renpy.display.draw.load_texture(self.icons[kind])
                    preparing = self.kind is None
                    motion = (0.0, 0.0, 1.0) if preparing else self._motion(self.session.now(), width / scale)
                    if motion is None:
                        return root
                    slide, wipe, fade = motion
                    panel = renpy.Render(width, height)
                    panel.blit(renpy.render(self.black, width, height, 0.0, 0.0), (0, 0), focus=False)
                    stripe = self.amber if kind == "failed" else self.green
                    panel.blit(renpy.render(self.hairline, width, 1, 0.0, 0.0), (0, 0), focus=False)
                    if fade > 0:
                        content = renpy.Render(width, height)
                        content.blit(icon, (pad, max(0, int(round((header - 24 * scale) / 2.0)))), focus=False)
                        content.blit(text, (left, max(0, int((header - text.height) / 2))), focus=False)
                        if reason is not None:
                            content.blit(reason, (pad, max(0, header - int(round(4 * scale)))), focus=False)
                        if fade < 1.0:
                            content.alpha = fade
                            if hasattr(content, "add_shader"):
                                content.add_shader("renpy.alpha")
                                content.add_uniform("u_renpy_alpha", fade)
                                content.add_uniform("u_renpy_over", 1.0)
                        panel.blit(content, (0, 0), focus=False)
                    rail = max(1, int(round(3 * scale)))
                    cover = min(width, rail + int(round((width - rail) * wipe)))
                    panel.blit(renpy.render(stripe, cover, height, 0.0, 0.0), (0, 0), focus=False)
                    if not self.available:
                        self.available = True
                        self._diagnostic("ready", self.language)
                    result = renpy.Render(root.width, root.height)
                    result.blit(root, (0, 0), focus=True)
                    if preparing:
                        result.depends_on(panel, focus=False)
                        return result
                    # Keep the right edge pinned through the whole wipe.
                    visible = min(width, max(0, width - int(round(slide * scale))))
                    if visible > 0:
                        layer = panel.subsurface((0, 0, visible, height))
                        result.blit(layer, (int(root.width) - margin - visible, margin), focus=False)
                    if not self.frame_hook:
                        self.session.redraw_needed = True
                    return result
                except Exception as error:
                    self._disable(error)
                    return root



        renpy._en_cn_dlss5_notifications = _DlssGameNotifications

    _en_cn_scope_globals = _en_cn_scope_builtins.dict()
    _en_cn_scope_globals["renpy"] = renpy
    _en_cn_scope_globals["__builtins__"] = _en_cn_scope_builtins.__dict__
    _en_cn_scope_globals["__name__"] = "_en_cn_dlss5_notifications_private"
    # Ren'Py WrapNode rewrites literals to these constructors. Bridge state
    # remains ordinary Python data, separate from rollback and save state.
    _en_cn_scope_globals["__renpy__dict__"] = _en_cn_scope_builtins.dict
    _en_cn_scope_globals["__renpy__list__"] = _en_cn_scope_builtins.list
    _en_cn_scope_globals["__renpy__set__"] = _en_cn_scope_builtins.set
    _en_cn_scope_code = getattr(_en_cn_dlss5_notifications_initialize, "__code__", None)
    if _en_cn_scope_code is None:
        _en_cn_scope_code = _en_cn_dlss5_notifications_initialize.func_code
    _en_cn_scope_types.FunctionType(_en_cn_scope_code, _en_cn_scope_globals)()
