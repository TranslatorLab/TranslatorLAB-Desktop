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
                self.black = renpy.display.imagelike.Solid("#000000")
                self.green = renpy.display.imagelike.Solid("#76b900")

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
                self.kind = "failed"
                self.started_at = self.session.now()
                self.deadline = self.started_at + 7.85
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
                    now = self.session.now()
                    replacing = self.kind is not None and now < self.deadline
                    self.kind = kind
                    # A new confirmed state during the hold replaces the content;
                    # do not flash the full green cover for repeated key presses.
                    self.started_at = now - 0.85 if replacing else now
                    self.deadline = now + (4.0 if replacing else 4.85)
                    self.session.redraw_needed = True
                    self._diagnostic("confirmed", "%s revision=%s" % (kind, revision))
                return True

            @staticmethod
            def _clamp(value):
                return max(0.0, min(1.0, value))

            def _motion(self, now, panel_width):
                elapsed = now - self.started_at
                if now >= self.deadline:
                    exit_time = now - self.deadline
                    if exit_time >= 0.45:
                        self.kind = None
                        return None
                    fade = 1.0 - self._clamp(exit_time / 0.10)
                    cover = 6.0 + (panel_width - 6.0) * self._clamp((exit_time - 0.10) / 0.20) ** 2
                    slide = panel_width * self._clamp((exit_time - 0.30) / 0.15) ** 2
                    return slide, cover, fade
                if elapsed < 0.10:
                    slide = panel_width * (1.0 - self._clamp(elapsed / 0.10)) ** 3
                    return slide, panel_width, 0.0
                if elapsed < 0.40:
                    cover = 6.0 + (panel_width - 6.0) * (1.0 - self._clamp((elapsed - 0.10) / 0.30)) ** 3
                    return 0.0, cover, 0.0
                fade = self._clamp((elapsed - 0.40) / 0.45)
                return 0.0, 6.0, fade * fade * (3.0 - 2.0 * fade)

            def _logical_scale(self, root):
                # 12 logical UI pixels, independent of the game's virtual resolution.
                # Clamp hostile/unusual geometry and retain a small bounded surface.
                dpi = float(getattr(renpy.display.interface, "dpi_scale", 1.0) or 1.0)
                physical = renpy.get_physical_size()
                ratio = min(float(physical[0]) / max(1, root.width), float(physical[1]) / max(1, root.height))
                return max(0.5, min(4.0, dpi / max(0.25, ratio)))

            def _prepare(self, scale):
                if self.scale == scale:
                    return
                self.scale = scale
                self.texts.clear()
                self.icons.clear()
                if self.language.startswith("en"):
                    labels = ("DLSS5 started successfully", "DLSS5 paused", "DLSS5 resumed", "DLSS5 stopped:")
                    size = 20
                elif self.language == "zh-Hant":
                    labels = (u"DLSS5成功啟動", u"DLSS5暫停中", u"DLSS5已恢復", u"DLSS5啟動失敗：")
                    size = 12
                else:
                    labels = (u"DLSS5成功启动", u"DLSS5暂停中", u"DLSS5已恢复", u"DLSS5启动失败：")
                    size = 12
                for kind, label in zip(("started", "paused", "resumed", "failed"), labels):
                    self.texts[kind] = renpy.text.text.Text(label, slow=False, substitute=False,
                        font=self.font, size=max(1, int(round(size * scale))), color="#e8e8e8",
                        outlines=[], bold=True, text_align=0.0, line_spacing=0)
                    width, height = max(1, int(round(56 * scale))), max(1, int(round(60 * scale)))
                    surface = renpy.display.pgrender.surface((width, height), True)
                    surface.fill((0, 0, 0, 0))
                    color = (172, 172, 172, 255) if kind in ("paused", "failed") else (118, 185, 0, 255)
                    def point(x, y):
                        return int(round(x * scale)), int(round(y * scale))
                    thickness = max(1, int(round(5 * scale)))
                    _n_pygame.draw.circle(surface, color, point(28, 30), max(1, int(round(24 * scale))), thickness)
                    if kind == "paused":
                        for x in (18, 31):
                            _n_pygame.draw.rect(surface, color, (int(x * scale), int(19 * scale), max(1, int(7 * scale)), max(1, int(23 * scale))))
                    elif kind == "failed":
                        _n_pygame.draw.rect(surface, color, (int(26 * scale), int(17 * scale), max(1, int(5 * scale)), max(1, int(18 * scale))))
                        _n_pygame.draw.circle(surface, color, point(28, 41), max(1, int(3 * scale)))
                    elif kind == "resumed":
                        _n_pygame.draw.polygon(surface, color, (point(22, 18), point(22, 42), point(41, 30)))
                    else:
                        _n_pygame.draw.lines(surface, color, False, (point(17, 30), point(25, 38), point(40, 22)), thickness)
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
                    scale = round(self._logical_scale(root), 3)
                    self._prepare(scale)
                    kind = self.kind or "started"
                    width = max(1, min(int(root.width), int(round(400 * scale))))
                    height = max(1, min(int(root.height), int(round(120 * scale))))
                    text_width = max(1, width - int(round(168 * scale)))
                    text = renpy.render(self.texts[kind], text_width, height, 0.0, 0.0)
                    reason = None
                    if kind == "failed":
                        reason_key = (self.failure_reason, scale)
                        if self.failure_text_key != reason_key:
                            column = 2 if self.language.startswith("en") else 1 if self.language == "zh-Hant" else 0
                            label = self.reasons.get(self.failure_reason, self.reasons["render_failed"])[column]
                            self.failure_text = renpy.text.text.Text(label, slow=False, substitute=False,
                                font=self.font, size=max(1, int(round((16 if column == 2 else 12) * scale))),
                                color="#d6d6d6", outlines=[], text_align=0.0, line_spacing=0)
                            self.failure_text_key = reason_key
                        reason = renpy.render(self.failure_text, text_width, max(1, int(260 * scale)), 0.0, 0.0)
                        height = min(int(root.height), max(height, int(round(56 * scale + text.height + reason.height))))
                    # Readiness includes usable text and icon texture, not just a factory.
                    icon = renpy.display.draw.load_texture(self.icons[kind])
                    preparing = self.kind is None
                    motion = (0.0, 6.0, 0.0) if preparing else self._motion(self.session.now(), width / scale)
                    if motion is None:
                        return root
                    slide, cover, fade = motion
                    panel = renpy.Render(width, height)
                    panel.blit(renpy.render(self.black, width, height, 0.0, 0.0), (0, 0), focus=False)
                    content = renpy.Render(width, height)
                    content.blit(icon, (int(round(40 * scale)), max(0, int(round((height - 60 * scale) / 2)))), focus=False)
                    content_height = text.height + (reason.height + int(round(8 * scale)) if reason is not None else 0)
                    text_y = max(0, int((height - content_height) / 2))
                    content.blit(text, (int(round(144 * scale)), text_y), focus=False)
                    if reason is not None:
                        content.blit(reason, (int(round(144 * scale)), text_y + text.height + int(round(8 * scale))), focus=False)
                    content.alpha = fade
                    if hasattr(content, "add_shader"):
                        content.add_shader("renpy.alpha")
                        content.add_uniform("u_renpy_alpha", fade)
                        content.add_uniform("u_renpy_over", 1.0)
                    panel.blit(content, (0, 0), focus=False)
                    cover_width = min(width, max(1, int(round(cover * scale))))
                    panel.blit(renpy.render(self.green, cover_width, height, 0.0, 0.0), (0, 0), focus=False)
                    clipped = panel.subsurface((0, 0, width, height))
                    if not self.available:
                        self.available = True
                        self._diagnostic("ready", self.language)
                    if preparing:
                        # Exercise the complete composition API before claiming the
                        # in-game path. No preparation pixels are displayed.
                        result = renpy.Render(root.width, root.height)
                        result.blit(root, (0, 0), focus=True)
                        result.depends_on(clipped, focus=False)
                        return result
                    x = int(round(root.width - width + slide * scale))
                    visible = min(width, max(0, int(root.width) - x))
                    y = min(max(0, int(root.height) - height), int(round(96 * scale)))
                    if visible <= 0:
                        return root
                    # Ephemeral output wrapper: original focus and GC dependencies are
                    # retained, notification contents are passive and never cached as NR.
                    result = renpy.Render(root.width, root.height)
                    result.blit(root, (0, 0), focus=True)
                    result.blit(panel.subsurface((0, 0, visible, height)), (x, y), focus=False)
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
