"""Isolated, explicit-path adapter for the Merserk v7 frame-stream runtime.

One backend owns one helper process. The upstream modules bind paths globally,
so simultaneous backends in the same Python interpreter are deliberately refused.
No game files, graphics drivers, or shared runtime configuration are modified.
"""
from __future__ import annotations

import importlib
import json
import os
from pathlib import Path
import shutil
import stat
import struct
import sys
import threading
import time
import traceback
import re
from datetime import datetime, timezone
from types import ModuleType, SimpleNamespace


class Dlss5Error(RuntimeError):
    def __init__(self, reason_code: str, message: str, diagnostic: str = ""):
        super().__init__(message)
        self.reason_code = reason_code
        self.diagnostic = diagnostic


class SessionDiagnostics:
    """Bounded metadata/errors only. Never given frame pixels or protocol tokens."""
    def __init__(self, session_dir, secrets=(), max_bytes=1024 * 1024):
        self.path = Path(session_dir) / "logs" / "render-diagnostics.jsonl"
        self.max_bytes = max(1024, min(int(max_bytes), 1024 * 1024))
        self.secrets = tuple(value for value in secrets if isinstance(value, str) and value)
        self.context = {"stage": "initializing", "lastSequence": None}
        self.lock = threading.RLock()
        self.write_failures = 0

    def text(self, value, limit=8192):
        if not isinstance(value, str): return type(value).__name__
        for secret in self.secrets: value = value.replace(secret, "[redacted]")
        # Exceptional vendor output may contain a credential or a dumped buffer.
        value = re.sub(r"(?i)(token\s*[:=]\s*)[^\s,;]+", r"\1[redacted]", value)
        value = re.sub(r"(?s)\bb(['\"]).*?\1", "[binary omitted]", value)
        value = re.sub(r"[A-Za-z0-9+/=_-]{256,}", "[payload omitted]", value)
        return value[:limit] + (" [truncated]" if len(value) > limit else "")

    def stage(self, stage, request=None):
        with self.lock:
            self.context["stage"] = stage
            if request is not None:
                for key in ("sequence", "generation", "controlRevision", "width", "height"):
                    if type(request.get(key)) is int:
                        self.context["lastSequence" if key == "sequence" else key] = request[key]

    def snapshot(self):
        with self.lock: return dict(self.context)

    def record(self, kind, reason="", error=None, **fields):
        # Logging failures must not terminate a successfully enhanced frame.
        try:
            with self.lock:
                record = {"recordedUtc": datetime.now(timezone.utc).isoformat(), "kind": kind,
                          **self.context, "reason": self.text(reason, 256)}
                for key, value in fields.items():
                    if key in ("stage", "operation", "workerPid", "ownerPid"):
                        record[key] = self.text(value, 256) if isinstance(value, str) else value
                if error is not None:
                    record.update(exceptionType=type(error).__name__, message=self.text(str(error)),
                        diagnostic=self.text(getattr(error, "diagnostic", "")),
                        traceback=self.text("".join(traceback.format_exception(type(error), error, error.__traceback__, limit=16)), 16384))
                    for key in ("errno", "winerror"):
                        value = getattr(error, key, None)
                        if type(value) is int: record[key] = value
                encoded = (json.dumps(record, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8")
                if len(encoded) > self.max_bytes:
                    # Keep valid JSON and identity even under a tiny test budget.
                    for key in ("traceback", "diagnostic", "message"): record.pop(key, None)
                    record["truncated"] = True
                    encoded = (json.dumps(record, ensure_ascii=False) + "\n").encode("utf-8")
                self.path.parent.mkdir(parents=True, exist_ok=True)
                if self.path.exists() and self.path.stat().st_size + len(encoded) > self.max_bytes:
                    self.path.replace(self.path.with_suffix(".jsonl.1"))
                with self.path.open("ab") as stream: stream.write(encoded)
        except Exception:
            self.write_failures += 1


_LEASE = threading.Lock()
_VENDOR_NAMESPACE = "_en_cn_lt_dlss5_vendor"
_BINARY_FILES = (
    "host/nvngx.dll", "host/dxgi.dll", "dlss/nvngx_dlss.dll",
    "dlssnr/renodx-dlss5.addon64", "dlssnr/nvngx_dlssnr.dll",
)
_SOURCE_FILES = (
    "src/core/paths.py", "src/core/runtime.py", "src/core/jobs.py",
    "src/core/gpu_detection.py", "src/core/gpu_selection.py",
)
MAX_ENCODED_ASSET = 24 * 1024 * 1024


def image_dimensions(encoded: bytes) -> tuple[int, int, str]:
    """Inspect bounded headers before a native image decoder may allocate."""
    if not isinstance(encoded, bytes) or not 0 < len(encoded) <= MAX_ENCODED_ASSET:
        raise Dlss5Error("asset_size", "图片压缩数据超出缓冲上限。")
    if encoded.startswith(b"\x89PNG\r\n\x1a\n"):
        if len(encoded) < 33 or encoded[8:16] != b"\x00\x00\x00\x0dIHDR":
            raise Dlss5Error("image_header", "PNG 图片头无效。")
        width, height = struct.unpack_from(">II", encoded, 16)
        if encoded[24] != 8:
            raise Dlss5Error("image_format", "暂不支持非 8 位 PNG 图片。")
        offset = 8
        while offset + 12 <= len(encoded):
            size = struct.unpack_from(">I", encoded, offset)[0]
            if size > len(encoded) - offset - 12:
                raise Dlss5Error("image_header", "PNG 图片数据不完整。")
            kind = encoded[offset+4:offset+8]
            if kind == b"acTL":
                raise Dlss5Error("animated_image", "动态图需要完整播放缓冲，不能按静图处理。")
            offset += size + 12
            if kind == b"IEND":
                return width, height, "png"
        raise Dlss5Error("image_header", "PNG 图片缺少结束标记。")
    if encoded.startswith(b"RIFF") and len(encoded) >= 30 and encoded[8:12] == b"WEBP":
        if struct.unpack_from("<I", encoded, 4)[0] + 8 != len(encoded):
            raise Dlss5Error("image_header", "WebP 图片长度不一致。")
        offset = 12
        dimensions = None
        payload_dimensions = None
        while offset + 8 <= len(encoded):
            kind, size = encoded[offset:offset+4], struct.unpack_from("<I", encoded, offset+4)[0]
            begin = offset+8
            if size > len(encoded)-begin:
                raise Dlss5Error("image_header", "WebP 图片数据不完整。")
            if kind in (b"ANIM", b"ANMF"):
                raise Dlss5Error("animated_image", "动态图需要完整播放缓冲，不能按静图处理。")
            if kind == b"VP8X":
                if size != 10 or encoded[begin] & 2:
                    raise Dlss5Error("animated_image", "暂不支持此扩展 WebP 图片。")
                dimensions = (int.from_bytes(encoded[begin+4:begin+7], "little")+1,
                              int.from_bytes(encoded[begin+7:begin+10], "little")+1)
            elif kind == b"VP8 ":
                if payload_dimensions is not None:
                    raise Dlss5Error("image_header", "WebP 图片包含重复像素数据。")
                if size < 10 or encoded[begin+3:begin+6] != b"\x9d\x01\x2a":
                    raise Dlss5Error("image_header", "WebP 关键帧头无效。")
                payload_dimensions = (struct.unpack_from("<H", encoded, begin+6)[0] & 0x3fff,
                              struct.unpack_from("<H", encoded, begin+8)[0] & 0x3fff)
            elif kind == b"VP8L":
                if payload_dimensions is not None:
                    raise Dlss5Error("image_header", "WebP 图片包含重复像素数据。")
                if size < 5 or encoded[begin] != 0x2f:
                    raise Dlss5Error("image_header", "WebP 无损图片头无效。")
                bits = struct.unpack_from("<I", encoded, begin+1)[0]
                if bits >> 29:
                    raise Dlss5Error("image_header", "WebP 无损图片版本无效。")
                payload_dimensions = ((bits & 0x3fff)+1, ((bits >> 14) & 0x3fff)+1)
            offset = begin+size+(size & 1)
        if dimensions is not None and payload_dimensions is not None and dimensions != payload_dimensions:
            raise Dlss5Error("image_header", "WebP 画布与像素尺寸不一致。")
        if payload_dimensions is not None and offset == len(encoded):
            return *(dimensions or payload_dimensions), "webp"
        raise Dlss5Error("image_header", "WebP 图片缺少像素头。")
    if encoded.startswith(b"\xff\xd8"):
        offset = 2
        while offset < len(encoded):
            if encoded[offset] != 0xff:
                raise Dlss5Error("image_header", "JPEG 图片头无效。")
            while offset < len(encoded) and encoded[offset] == 0xff:
                offset += 1
            if offset >= len(encoded): break
            marker = encoded[offset]; offset += 1
            if marker in (0xd9, 0xda): break
            if marker == 0x01 or 0xd0 <= marker <= 0xd8: continue
            if offset+2 > len(encoded): break
            size = struct.unpack_from(">H", encoded, offset)[0]
            if size < 2 or size > len(encoded)-offset: break
            if marker in (0xc0, 0xc1, 0xc2):
                if size < 8 or encoded[offset+2] != 8:
                    raise Dlss5Error("image_format", "暂不支持此 JPEG 图片格式。")
                height, width = struct.unpack_from(">HH", encoded, offset+3)
                return width, height, "jpeg"
            offset += size
        raise Dlss5Error("image_header", "JPEG 图片缺少受支持的尺寸头。")
    raise Dlss5Error("image_format", "仅支持受限 PNG、JPEG 与静态 WebP 图片。")


def validate_runtime_directory(runtime_dir: str | Path) -> Path:
    root = Path(runtime_dir).resolve(strict=False)
    required = [root / p for p in _SOURCE_FILES]
    required += [root / "bin/runtime" / p for p in _BINARY_FILES]
    missing = [str(p) for p in required if not p.is_file() or p.stat().st_size == 0]
    if missing:
        raise Dlss5Error("runtime_missing", "当前系统暂时不支持 DLSS5：运行组件未安装或不完整。", "; ".join(missing))
    return root


def _inside(path: Path, root: Path) -> bool:
    return path == root or root in path.parents


def recording_controller_class(base_class, session_dir, diagnostics=None):
    class RecordingController(base_class):
        def __init__(self):
            super().__init__()
            self._manifest_lock = threading.Lock()
            self._last_manifest = None
            self._attempted_manifest = None
            self._next_manifest_attempt = 0
            self._next_prune_attempt = 0

        def prune(self):
            if time.monotonic() < self._next_prune_attempt: return
            try:
                self._prune()
            except Exception as error:
                self._next_prune_attempt = time.monotonic() + 5
                if diagnostics is not None:
                    diagnostics.record("warning", "ownership_manifest_write_failed", error,
                                       operation="owned_process_manifest")

        def _prune(self):
            # Popen objects carry the original process handle; never poll a PID
            # detached from its owner and accidentally adopt a reused PID.
            with self._manifest_lock:
                with self._lock:
                    self._processes[:] = [p for p in self._processes if p.poll() is None]
                    pids = list(dict.fromkeys(p.pid for p in self._processes))
                identity = (os.getpid(), tuple(pids))
                if identity == self._last_manifest: return
                if identity == self._attempted_manifest and time.monotonic() < self._next_manifest_attempt: return
                self._attempted_manifest = identity
                destination = Path(session_dir) / "owned-processes.json"
                temporary = destination.with_suffix(".tmp")
                try:
                    temporary.write_text(json.dumps({"ownerPid": identity[0], "workerPids": pids}), encoding="utf-8")
                    temporary.replace(destination)
                    self._last_manifest = identity
                except OSError as error:
                    self._next_manifest_attempt = time.monotonic() + 5
                    if diagnostics is not None:
                        diagnostics.record("warning", "ownership_manifest_write_failed", error,
                                           operation="owned_process_manifest", ownerPid=identity[0])

        def register(self, process):
            super().register(process)
            self.prune()

        def unregister(self, process):
            super().unregister(process)
            self.prune()

    return RecordingController


class Dlss5Backend:
    """Native-resolution RGBA input/output; DLAA carrier plus feature-18 NR.

    process() is synchronous and must be called by the external helper, never
    from the game's render thread. It preserves the input alpha channel. The
    native adapter resets NR history because it has no engine motion vectors.
    Dynamic output uses a separate source-gated residual stabilizer; it never
    recycles prior RGB into a region whose source moved or changed lighting.
    """

    def __init__(self, runtime_dir: str | Path, session_dir: str | Path, diagnostics=None):
        self.closed = False
        self.session = None
        self.controller = None
        self.gpu_worker = None
        self.gpu = {}
        self.feature_evidence = []
        self.frames_processed = 0
        self._native_frame = 0
        self._dimensions = None
        self._canvas_dimensions = None
        self._leased = False
        self._temporal_source = self._temporal_output = None
        self._temporal_key = None
        self._temporal_time = None
        self.video_decoder = None
        self.session_dir = Path(session_dir).resolve(strict=False)
        self.diagnostics = diagnostics or SessionDiagnostics(self.session_dir)
        self.runtime_dir = validate_runtime_directory(runtime_dir)
        if os.name != "nt":
            raise Dlss5Error("platform_unsupported", "当前系统暂时不支持 DLSS5；需要 Windows。")
        if _inside(self.session_dir, self.runtime_dir) or _inside(self.runtime_dir, self.session_dir):
            raise Dlss5Error("invalid_session_directory", "会话目录必须与共享运行组件目录分开。")
        if not _LEASE.acquire(blocking=False):
            raise Dlss5Error("runtime_busy", "当前辅助进程已拥有 DLSS5 会话。")
        self._leased = True
        try:
            self._prepare_private_runtime()
            self._load_runtime()
        except BaseException:
            self.close()
            raise

    def _prepare_private_runtime(self):
        self.session_dir.mkdir(parents=True, exist_ok=True)
        # Exclusive creation prevents adopting another session's ini or log.
        self.private_runtime = self.session_dir / "runtime"
        try:
            self.private_runtime.mkdir(exist_ok=False)
        except FileExistsError as exc:
            raise Dlss5Error("session_directory_in_use", "DLSS5 会话目录已使用，请创建新目录。") from exc
        for relative in _BINARY_FILES:
            source = self.runtime_dir / "bin/runtime" / relative
            target = self.private_runtime / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            # Host/config state is private. Immutable model DLLs may share data
            # through hard links; never chmod/write them (that affects source).
            if relative.startswith("host/"):
                shutil.copy2(source, target)
                # These two files are copies, unlike immutable model hardlinks.
                # Clear a copied read-only bit without ever changing the source.
                if not target.stat().st_mode & stat.S_IWRITE:
                    target.chmod(target.stat().st_mode | stat.S_IWRITE)
            else:
                try:
                    os.link(source, target)
                except OSError:
                    shutil.copy2(source, target)
        for name in ("logs", "jobs", "outputs"):
            (self.session_dir / name).mkdir(exist_ok=True)

    def _load_runtime(self):
        sys.dont_write_bytecode = True
        os.environ["GRADIO_ANALYTICS_ENABLED"] = "False"
        os.environ["PYTHONDONTWRITEBYTECODE"] = "1"
        # Upstream src/__init__.py eagerly imports the complete image/video/UI
        # application. Use a private package namespace rooted at the caller's
        # explicit directory, so the frame-only package needs only core modules.
        # No upstream file is changed and no ambient package named src is used.
        for name, folder in ((_VENDOR_NAMESPACE, self.runtime_dir / "src"),
                             (_VENDOR_NAMESPACE + ".core", self.runtime_dir / "src/core")):
            existing = sys.modules.get(name)
            if existing is not None:
                if list(getattr(existing, "__path__", [])) != [str(folder)]:
                    raise Dlss5Error("runtime_module_conflict", "辅助进程加载了另一套运行组件。")
                continue
            package = ModuleType(name)
            package.__package__ = name
            package.__path__ = [str(folder)]
            package.__file__ = str(folder / "__init__.py")
            sys.modules[name] = package
        core_namespace = _VENDOR_NAMESPACE + ".core"
        try:
            paths = importlib.import_module(core_namespace + ".paths")
            host = self.private_runtime / "host"
            bindings = {
                "RUNTIME": self.private_runtime, "HOST_DIR": host,
                "DLSS_DIR": self.private_runtime / "dlss",
                "DLSSNR_DIR": self.private_runtime / "dlssnr",
                "WORKER": host / "nvngx.dll", "HOST_DXGI": host / "dxgi.dll",
                "RESHADE_LOG": host / "ReShade.log",
                "ADDON": self.private_runtime / "dlssnr/renodx-dlss5.addon64",
                "NEURAL_RUNTIME": self.private_runtime / "dlssnr/nvngx_dlssnr.dll",
                "DLSS_SUPERRES": self.private_runtime / "dlss/nvngx_dlss.dll",
                "LOGS": self.session_dir / "logs", "JOBS": self.session_dir / "jobs",
                "OUTPUTS": self.session_dir / "outputs",
            }
            for name, value in bindings.items():
                setattr(paths, name, value)
            self.runtime = importlib.import_module(core_namespace + ".runtime")
            # Imports may already have bound constants; patch both modules.
            for name, value in bindings.items():
                if hasattr(self.runtime, name):
                    setattr(self.runtime, name, value)
            self.np = importlib.import_module("numpy")
            jobs = importlib.import_module(core_namespace + ".jobs")
            RecordingController = recording_controller_class(jobs.JobController, self.session_dir, self.diagnostics)
            self.controller = RecordingController()
            self.controller.prune()
            detection = importlib.import_module(core_namespace + ".gpu_detection")
            detection.clear_gpu_detection_cache()
            selection = importlib.import_module(core_namespace + ".gpu_selection")
        except (ImportError, OSError) as exc:
            raise Dlss5Error("python_dependency_missing", "当前系统暂时不支持 DLSS5：运行依赖无法加载。", str(exc)) from exc
        try:
            gpus = detection.detect_gpus()
        except Exception as exc:
            raise Dlss5Error("nvidia_unavailable", "当前系统暂时不支持 DLSS5：NVIDIA 驱动或显卡不可用。", str(exc)) from exc
        self.runtime_bundle = self.runtime.inspect_runtime_bundle()
        try:
            self.gpu = selection.resolve_runtime_ai_gpu(gpus, self.runtime_bundle)
        except Exception as exc:
            raise Dlss5Error("gpu_unsupported", "当前系统暂时不支持 DLSS5：未找到兼容的 RTX 显卡。", str(exc)) from exc
        options = SimpleNamespace(
            nr_preset="Default", nr_style="Default", dlss_model_preset="Default",
            nr_intensity=1.0, local_tone_strength=1.0,
            local_structure_strength=1.0, skin_structure_strength=-1.0,
            automatic_mask=False,
        )
        self._native_settings = self.runtime.resolve_native_settings(options)

    def _open_session(self, width: int, height: int):
        if getattr(self, "gpu_worker", None) is not None:
            raise Dlss5Error("runtime_busy", "当前辅助进程已拥有 DLSS5 会话。")
        if self.session is not None:
            self._save_logs()
            self.session.close()
            self.session = None
        try:
            self.session = self.runtime.DLSSFrameSession(
                input_width=width, input_height=height, output_width=width,
                output_height=height, frame_count=None, warmup_frames=0,
                factor=1.0, mode=self.runtime.UPSCALING_MODES[1.0],
                native_settings=self._native_settings, gpu=self.gpu,
                runtime_bundle=self.runtime_bundle, controller=self.controller,
            )
        except Exception as exc:
            raise Dlss5Error("runtime_initialization_failed", "当前系统暂时不支持 DLSS5：真实 NR 初始化失败。", str(exc)) from exc
        if (self.session.render_width, self.session.render_height) != (width, height):
            raise Dlss5Error("output_invalid", "DLSS5 未接受请求的原生分辨率。")
        self._dimensions = (width, height)
        self._native_frame = 0
        self.feature_evidence = []
        self._motion = self.np.zeros((height, width, 2), dtype=self.np.float16)

    def start_gpu_worker(self, bridge_pid, dll_path=None):
        self.stop_gpu_worker()
        if self.session is not None:
            raise Dlss5Error("runtime_busy", "当前辅助进程已拥有 DLSS5 会话。")
        from gpu_runtime import Dlss5GpuWorker
        worker = Dlss5GpuWorker(self, bridge_pid, dll_path)
        self.gpu_worker = worker
        self.feature_evidence = []
        return worker.descriptor()

    def stop_gpu_worker(self):
        worker = getattr(self, "gpu_worker", None)
        if worker is not None:
            # Do not release ownership or admit CPU until the old process exits.
            worker.close()
            self.gpu_worker = None

    def process(self, rgba: bytes, width: int, height: int, frame: int = 0, reset: bool = True,
                count_frame: bool = True) -> bytes:
        if self.closed:
            raise Dlss5Error("session_closed", "DLSS5 会话已结束。")
        if (not isinstance(width, int) or not isinstance(height, int) or
                width < 64 or height < 64 or width > 7680 or height > 4320 or
                width % 2 or height % 2 or len(rgba) != width * height * 4):
            raise Dlss5Error("input_invalid", "DLSS5 输入必须是偶数尺寸、64×64 至 7680×4320 的 RGBA 帧。")
        if self._dimensions != (width, height):
            self._open_session(width, height)
        array = self.np.frombuffer(rgba, dtype=self.np.uint8).reshape(height, width, 4)
        try:
            # No real motion vectors are available: reset prevents stale history.
            output, _ = self.session.process(index=self._native_frame, rgba=array,
                                            motion=self._motion, reset=True, pts=int(frame))
            self._native_frame += 1
        except Exception as exc:
            self._save_logs()
            raise Dlss5Error("nr_processing_failed", "DLSS5 帧处理失败。", str(exc)) from exc
        if output.shape != (height, width, 4) or output.dtype != self.np.uint8:
            raise Dlss5Error("output_invalid", "DLSS5 返回的帧格式或尺寸不正确。")
        # One fresh worker's initial feature-18 evidence proves readiness. This
        # is explicitly session evidence, not an independent NR counter/frame.
        if not self.feature_evidence:
            try:
                proof = self.runtime.verify_feature_18(self.session.worker_logs, self.session.reshade_log_text())
                self.feature_evidence = list(proof["evidence"])
            except Exception as exc:
                self._save_logs()
                raise Dlss5Error("nr_unverified", "当前系统暂时不支持 DLSS5：未验证到真实 NR 执行。", str(exc)) from exc
        output[..., 3] = array[..., 3]
        if count_frame:
            self.frames_processed += 1
        if not count_frame or self.frames_processed == 1 or self.frames_processed % 60 == 0:
            self._save_logs()
        return output.tobytes()

    def warmup(self, width: int = 1920, height: int = 1088):
        if self._canvas_dimensions is not None:
            if self._canvas_dimensions != (width, height):
                raise Dlss5Error("canvas_changed", "本次会话的增强画布不能改变。")
            return
        if type(width) is not int or type(height) is not int or not (64 <= width <= 1920 and 64 <= height <= 1088) or width % 2 or height % 2:
            raise Dlss5Error("canvas_invalid", "增强画布尺寸无效。")
        # Same worker as later assets, with actual feature-18 evaluation. This
        # frame does not count as a processed or presented game image.
        sample = self.np.zeros((height, width, 4), dtype=self.np.uint8)
        sample[..., 3] = 255
        self.process(sample.tobytes(), width, height, count_frame=False)
        self._canvas_dimensions = (width, height)

    def process_asset_rgba(self, rgba: bytes, width: int, height: int, frame: int = 0) -> bytes:
        if self._canvas_dimensions is None:
            raise Dlss5Error("not_warmed", "本次增强会话尚未预热。")
        cw, ch = self._canvas_dimensions
        if type(width) is not int or type(height) is not int or not (1 <= width <= cw and 1 <= height <= ch) or len(rgba) != width*height*4:
            raise Dlss5Error("asset_dimensions", "图片超出本次增强画布，继续使用原图。")
        if (width, height) == (cw, ch):
            return self.process(rgba, width, height, frame=frame)
        source = self.np.frombuffer(rgba, dtype=self.np.uint8).reshape(height, width, 4)
        canvas = self.np.zeros((ch, cw, 4), dtype=self.np.uint8)
        canvas[:height, :width] = source
        result = self.process(canvas.tobytes(), cw, ch, frame=frame)
        output = self.np.frombuffer(result, dtype=self.np.uint8).reshape(ch, cw, 4)
        return output[:height, :width].tobytes()

    def process_render_frame(self, rgba: bytes, width: int, height: int, frame: int = 0) -> bytes:
        """Process one composed engine frame without consulting any asset/plot cache.

        The synchronous native worker is reused at one size. Odd source dimensions
        are transparently padded to the next even dimensions and cropped exactly;
        no scaling or unprocessed source fallback is allowed in this path.
        """
        if (type(width) is not int or type(height) is not int
                or not 64 <= width <= 3840 or not 64 <= height <= 2160
                or len(rgba) != width * height * 4):
            raise Dlss5Error("frame_dimensions", "当前游戏画面尺寸超出连续增强支持范围。")
        padded_width, padded_height = width + width % 2, height + height % 2
        if (padded_width, padded_height) == (width, height):
            return self.process(rgba, width, height, frame=frame)
        source = self.np.frombuffer(rgba, dtype=self.np.uint8).reshape(height, width, 4)
        padded = self.np.zeros((padded_height, padded_width, 4), dtype=self.np.uint8)
        padded[:height, :width] = source
        result = self.process(padded.tobytes(), padded_width, padded_height, frame=frame)
        return self.np.frombuffer(result, dtype=self.np.uint8).reshape(padded_height, padded_width, 4)[:height, :width].tobytes()

    def stabilize_frame(self, rgba, enhanced, width, height, key, reset=False, sample_time=None):
        """Bounded temporal correction of NR residual, never motion RGB blending.

        Own exactly two uint8 history frames. Tile float scratch to avoid a
        whole 4K float32 intermediate multiplying the render-memory budget.
        The original source delta gates correction in a five-point neighbourhood
        so real scene lighting and moving edges cannot inherit old lighting.
        """
        np = self.np
        source = np.frombuffer(rgba, dtype=np.uint8).reshape(height, width, 4)
        output = np.frombuffer(enhanced, dtype=np.uint8).reshape(height, width, 4).copy()
        prior_source, prior_output = self._temporal_source, self._temporal_output
        invalid_time = (sample_time is not None and self._temporal_time is not None
                        and (sample_time < self._temporal_time or sample_time-self._temporal_time > 0.75))
        eligible = (not reset and not invalid_time and key == self._temporal_key
                    and prior_source is not None and prior_source.shape == source.shape)
        if eligible:
            for top in range(0, height, 64):
                bottom = min(height, top+64)
                lo, hi = max(0, top-2), min(height, bottom+2)
                delta = np.max(np.abs(source[lo:hi].astype(np.int16)-prior_source[lo:hi].astype(np.int16)), axis=2)
                # Roll is used only horizontally; clear the wrapped edge to
                # avoid treating opposite sides of the frame as neighbours.
                core = delta[top-lo:bottom-lo].copy()
                for shift in (-2, 2):
                    shifted = np.roll(delta[top-lo:bottom-lo], shift, axis=1)
                    if shift > 0: shifted[:, :shift] = core[:, :shift]
                    else: shifted[:, shift:] = core[:, shift:]
                    np.maximum(core, shifted, out=core)
                for offset in (-2, 2):
                    rows = np.clip(np.arange(top,bottom)+offset, lo, hi-1)-lo
                    np.maximum(core, delta[rows], out=core)
                confidence = np.clip((16.575-core.astype(np.float32))/13.515, 0.0, 1.0)
                confidence = confidence*confidence*(3.0-2.0*confidence)
                confidence *= (source[top:bottom,:,3] >= 250) & (prior_output[top:bottom,:,3] >= 250)
                current = output[top:bottom,:,:3].astype(np.float32)
                residual = current-source[top:bottom,:,:3].astype(np.float32)
                old_residual = prior_output[top:bottom,:,:3].astype(np.float32)-prior_source[top:bottom,:,:3].astype(np.float32)
                correction = np.clip(old_residual-residual,-25.5,25.5)*(confidence[:,:,None]*0.82)
                output[top:bottom,:,:3] = np.clip(current+correction,0,255).astype(np.uint8)
        output[:,:,3] = source[:,:,3]
        self._temporal_source = source.copy()
        self._temporal_output = output
        self._temporal_key, self._temporal_time = key, sample_time
        return output.tobytes()

    def clear_temporal_history(self):
        self._temporal_source = self._temporal_output = None
        self._temporal_key = self._temporal_time = None

    def process_asset(self, encoded: bytes, cancelled=lambda: False):
        if self._canvas_dimensions is None:
            raise Dlss5Error("not_warmed", "本次增强会话尚未预热。")
        width, height, encoding = image_dimensions(encoded)
        cw, ch = self._canvas_dimensions
        if not (1 <= width <= cw and 1 <= height <= ch):
            raise Dlss5Error("asset_dimensions", "图片超出本次增强画布，继续使用原图。")
        if cancelled():
            raise Dlss5Error("cancelled", "剧情位置已变化，停止本项预取。")
        cv2 = importlib.import_module("cv2")
        decoded = cv2.imdecode(self.np.frombuffer(encoded, dtype=self.np.uint8), cv2.IMREAD_UNCHANGED)
        if decoded is None or decoded.dtype != self.np.uint8 or decoded.shape[:2] != (height, width):
            raise Dlss5Error("image_decode", "图片解码格式与尺寸不一致。")
        if decoded.ndim == 2:
            rgba = cv2.cvtColor(decoded, cv2.COLOR_GRAY2RGBA)
        elif decoded.ndim == 3 and decoded.shape[2] == 3:
            rgba = cv2.cvtColor(decoded, cv2.COLOR_BGR2RGBA)
        elif decoded.ndim == 3 and decoded.shape[2] == 4:
            rgba = cv2.cvtColor(decoded, cv2.COLOR_BGRA2RGBA)
        else:
            raise Dlss5Error("image_decode", "图片通道格式不受支持。")
        if cancelled():
            raise Dlss5Error("cancelled", "剧情位置已变化，停止本项预取。")
        output = self.process_asset_rgba(rgba.tobytes(), width, height)
        if cancelled():
            raise Dlss5Error("cancelled", "剧情位置已变化，停止本项预取。")
        return output, {"width": width, "height": height, "encoding": "rgba", "sourceEncoding": encoding,
                        "processingRecipe": "fixed-canvas-transparent-padding-v1"}

    def _save_logs(self):
        if self.session is None:
            return
        try:
            destination = self.session_dir / "logs"
            destination.mkdir(exist_ok=True)
            # Vendor buffer is already bounded by line count; cap bytes as well.
            worker_text = "\n".join(self.session.worker_logs).encode("utf-8")[-512 * 1024:]
            worker_text = worker_text.decode("utf-8", errors="ignore").encode("utf-8")
            (destination / "worker.log").write_bytes(worker_text)
            (destination / "feature18.json").write_text(json.dumps({
                "featureId": 18, "framesProcessed": self.frames_processed,
                "evidenceScope": "native-worker-session", "evidence": self.feature_evidence,
                "workerPid": self.session.worker.pid,
            }, ensure_ascii=False, indent=2), encoding="utf-8")
        except Exception as error:
            diagnostics = getattr(self, "diagnostics", None)
            if diagnostics is not None:
                diagnostics.record("warning", "native_log_write_failed", error, operation="native_evidence")

    def close(self):
        if self.closed:
            return
        self.closed = True
        try:
            if self.video_decoder is not None:
                self.video_decoder.close()
                self.video_decoder = None
            self.clear_temporal_history()
            self.stop_gpu_worker()
            if self.session is not None:
                try:
                    self.session.close()
                finally:
                    self._save_logs()
        finally:
            if self.controller is not None:
                self.controller.terminate_processes()
                self.controller.prune()
            if self._leased:
                self._leased = False
                _LEASE.release()

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, traceback):
        self.close()
