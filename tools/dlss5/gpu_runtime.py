"""Private v1 worker ownership and independent shared-fence/session NR verification.

No GL context, frame pixels or game settings are read in this helper module.
The authenticated local bridge supplies the fence handle; this is not an
attestation mechanism against a malicious game process.
"""
from __future__ import annotations

import ctypes
from pathlib import Path
import json
import re
import subprocess
import threading
import time

from runtime_adapter import Dlss5Error


class GpuLogEvidence:
    """Incremental bounded parsing of this worker's freshly cleared private logs."""
    markers = ("signed DLSSNR 310.8.0 D3D12 runtime initialized",
               "feature 18 created via the signed snippet", "inline feature 18 evaluation succeeded")
    failure = re.compile(r"(?:\[host\].*(?:evaluate failed|in-fence never arrived|transport-only mode))|"
                         r"(?:feature.?18.*(?:evaluation failed|evaluate failed))", re.I)

    def __init__(self, host):
        self.paths = (Path(host) / "ReShade.log", Path(host) / "dlss5-feed-host.log")
        self.offsets, self.partial = {}, {}
        self.found, self.evidence = set(), []

    def read(self):
        for path in self.paths:
            if not path.exists(): continue
            size = path.stat().st_size
            offset = self.offsets.get(path, 0)
            if size < offset:
                raise Dlss5Error("nr_unverified", "DLSS5 运行证据发生变化。", "Private native log was truncated while its worker was active.")
            # No multi-megabyte full-log rescan on each rendered frame.
            with path.open("rb") as stream:
                stream.seek(offset)
                remaining = min(size-offset, 4*1024*1024)
                while remaining:
                    data = stream.read(min(remaining, 65536))
                    if not data: break
                    offset += len(data)
                    remaining -= len(data)
                    value = self.partial.get(path, "") + data.decode("utf-8", errors="replace")
                    lines = value.split("\n")
                    self.partial[path] = lines.pop()[-8192:]
                    for line in lines:
                        if self.failure.search(line):
                            raise Dlss5Error("nr_processing_failed", "DLSS5 帧处理失败。", line[-4096:])
                        for marker in self.markers:
                            if marker in line and marker not in self.found:
                                self.found.add(marker)
                                self.evidence.append(line[-2048:])
            self.offsets[path] = offset
            if offset != size:
                raise Dlss5Error("nr_unverified", "DLSS5 运行证据读取未完成。", "Native log exceeded the bounded verification scan budget.")
        return len(self.found) == len(self.markers)


class Dlss5GpuWorker:
    def __init__(self, backend, bridge_pid, dll_path=None):
        self.backend, self.bridge_pid = backend, bridge_pid
        scripts = Path(__file__).resolve().parent
        native_root = scripts.parent if scripts.name == "scripts" else scripts
        self.dll_path = Path(dll_path or native_root / "native/TranslatorLab.Dlss5.Gpu.dll").resolve()
        self.worker = self.verifier = self.verifier_identity = None
        self.dll = None
        self.last_fence = 0
        self.warmup_count = 0
        self.warmup_started_at = None
        self.closed = False
        self._tail = bytearray()
        self._tail_lock = threading.Lock()
        self._threads = []
        self.log = GpuLogEvidence(backend.private_runtime / "host")
        if type(bridge_pid) is not int or bridge_pid <= 0:
            raise Dlss5Error("frame_protocol_invalid", "游戏进程标识无效。")
        if backend.session is not None:
            raise Dlss5Error("runtime_busy", "当前辅助进程已拥有 DLSS5 会话。")
        try:
            self._load_verifier()
            for path in self.log.paths:
                # These files belong to our exclusive per-session runtime.
                path.unlink(missing_ok=True)
            self.worker = subprocess.Popen([str(backend.private_runtime / "host/nvngx.dll"), str(bridge_pid), "--hide"],
                cwd=backend.private_runtime / "host", stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            backend.controller.register(self.worker)
            for stream in (self.worker.stdout, self.worker.stderr):
                thread = threading.Thread(target=self._drain, args=(stream,), daemon=True)
                thread.start()
                self._threads.append(thread)
        except BaseException:
            self.close()
            raise

    def _load_verifier(self):
        try:
            self.dll = ctypes.CDLL(str(self.dll_path))
            self.dll.dlss5_gpu_abi_version.argtypes = []
            self.dll.dlss5_gpu_abi_version.restype = ctypes.c_uint32
            if self.dll.dlss5_gpu_abi_version() != 2:
                raise ValueError("GPU transport ABI version mismatch")
            self.dll.dlss5_gpu_verifier_create.argtypes = [ctypes.c_uint32, ctypes.c_uint64, ctypes.c_uint64, ctypes.c_char_p, ctypes.c_uint32]
            self.dll.dlss5_gpu_verifier_create.restype = ctypes.c_void_p
            self.dll.dlss5_gpu_verifier_completed.argtypes = [ctypes.c_void_p]
            self.dll.dlss5_gpu_verifier_completed.restype = ctypes.c_uint64
            self.dll.dlss5_gpu_verifier_destroy.argtypes = [ctypes.c_void_p]
            self.dll.dlss5_gpu_verifier_destroy.restype = None
        except (OSError, AttributeError, ValueError) as error:
            raise Dlss5Error("runtime_initialization_failed", "DLSS5 原生传输组件暂不可用。", str(error)) from error

    def _drain(self, stream):
        try:
            while data := stream.read(4096):
                with self._tail_lock:
                    self._tail.extend(data)
                    del self._tail[:-128*1024]
        except (OSError, ValueError): pass

    def descriptor(self):
        self.check_alive()
        return {"abiVersion":2, "dllPath":str(self.dll_path), "workerPid":self.worker.pid,
                "pipeName":rf"\\.\pipe\dlss5-feed.{self.bridge_pid}", "frameTimeoutMs":8000,
                "format":"RGBA8", "opaqueOnly":False, "temporalCorrection":"source-gated-residual-v1",
                "temporalHistoryFrames":2, "decoderProtocol":1}

    def check_alive(self):
        if self.closed or self.worker is None or self.worker.poll() is not None:
            raise Dlss5Error("nr_processing_failed", "DLSS5 渲染进程已退出。", "Owned GPU worker is no longer running.")

    def verify(self, request):
        self.check_alive()
        if request["workerPid"] != self.worker.pid or request["fenceValue"] <= self.last_fence:
            raise Dlss5Error("frame_identity_mismatch", "当前游戏画面的增强结果标识不匹配。")
        identity = (request["fenceHandle"], request["adapterLuid"])
        if self.verifier is None:
            error = ctypes.create_string_buffer(2048)
            self.verifier = self.dll.dlss5_gpu_verifier_create(self.bridge_pid, *identity, error, len(error))
            if not self.verifier:
                raise Dlss5Error("nr_unverified", "未验证到真实 NR 执行。", error.value.decode("utf-8", errors="replace"))
            self.verifier_identity = identity
        elif identity != self.verifier_identity:
            raise Dlss5Error("frame_identity_mismatch", "当前游戏画面的增强结果标识不匹配。", "GPU fence changed without a worker reconfiguration.")
        completed = self.dll.dlss5_gpu_verifier_completed(self.verifier)
        if completed == 0xFFFFFFFFFFFFFFFF or completed < request["fenceValue"]:
            raise Dlss5Error("nr_unverified", "未验证到真实 NR 执行。", "Independent GPU completion fence did not reach the claimed value.")
        # Stock v1 signals its fence on errors too. The fence alone proves no NR.
        if not self.log.read():
            self.last_fence = request["fenceValue"]
            self.warmup_count += 1
            now = time.monotonic()
            if self.warmup_started_at is None:
                # A game may remain on its title screen before any GPU source
                # exists. Only actual completed carrier work starts warmup.
                self.warmup_started_at = now
            if self.warmup_count <= 3 and now-self.warmup_started_at <= 20:
                # Stock v1 can return its DLAA carrier before lazy NR adoption.
                # More source submissions are required; this result is discarded.
                return None
            raise Dlss5Error("nr_unverified", "未验证到真实 NR 执行。", "Owned worker exhausted bounded warmup without fresh Feature-18 evaluation evidence.")
        self.check_alive()
        self.last_fence = request["fenceValue"]
        self.backend.feature_evidence = list(self.log.evidence)
        self.backend.frames_processed += 1
        if self.backend.frames_processed == 1 or self.backend.frames_processed % 60 == 0:
            self.save_evidence()
        return completed

    def save_evidence(self):
        try:
            destination = self.backend.session_dir / "logs"
            destination.mkdir(exist_ok=True)
            with self._tail_lock: text = bytes(self._tail).decode("utf-8", errors="replace")
            (destination / "gpu-worker.log").write_text(text, encoding="utf-8")
            (destination / "feature18-gpu.json").write_text(json.dumps({"featureId":18,
                "framesProcessed":self.backend.frames_processed, "evidenceScope":"native-worker-session-and-shared-fence",
                "independentPerFrameNrCounter":False, "workerPid":getattr(self.worker,"pid",None),
                "lastFenceValue":self.last_fence, "evidence":self.log.evidence}, ensure_ascii=False, indent=2), encoding="utf-8")
        except Exception as error:
            self.backend.diagnostics.record("warning", "native_log_write_failed", error, operation="gpu_evidence")

    def close(self):
        if self.closed: return
        try:
            if self.worker is not None:
                if self.worker.poll() is None:
                    self.worker.terminate()
                    try: self.worker.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        self.worker.kill()
                        self.worker.wait(timeout=5)
                if self.worker.poll() is None:
                    raise Dlss5Error("cleanup_failed", "DLSS5 渲染进程未能安全停止。")
                self.backend.controller.unregister(self.worker)
                for thread in self._threads: thread.join(timeout=0.3)
                self.save_evidence()
                for stream in (self.worker.stdout,self.worker.stderr):
                    if stream is not None: stream.close()
            self.closed = True
        finally:
            if self.verifier is not None:
                self.dll.dlss5_gpu_verifier_destroy(self.verifier)
                self.verifier = None
