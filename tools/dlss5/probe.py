"""Run one real, isolated NR inference. Stdout contains only final JSON.

The application must enforce a 60-second timeout/cancellation by terminating
this owned process tree. A watchdog also stops the owned native worker, allowing
normal timeout JSON in the usual blocked-native-call case.
"""
from __future__ import annotations

import argparse
from contextlib import redirect_stdout
import json
from pathlib import Path
import sys
import threading
import time
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
from runtime_adapter import Dlss5Backend, Dlss5Error, validate_runtime_directory


def sample_rgba(width: int, height: int) -> bytes:
    # Deterministic synthetic geometry and gradients; no game asset or download.
    data = bytearray(width * height * 4)
    for y in range(height):
        for x in range(width):
            offset = (y * width + x) * 4
            checker = 28 if ((x // 19) ^ (y // 17)) & 1 else 0
            oval = ((x - width // 2) / (width * .23)) ** 2 + ((y - height // 2) / (height * .37)) ** 2 < 1
            data[offset:offset + 4] = bytes((
                min(255, 30 + x * 150 // width + checker + (35 if oval else 0)),
                min(255, 24 + y * 160 // height + checker),
                min(255, 40 + (x + y) * 100 // (width + height) + checker), 255,
            ))
    return bytes(data)


def main(argv=None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")
    parser = argparse.ArgumentParser()
    parser.add_argument("--runtime-dir", required=True)
    parser.add_argument("--session-dir", required=True)
    parser.add_argument("--result-file")
    parser.add_argument("--timeout-seconds", type=float, default=60)
    args = parser.parse_args(argv)
    start = time.monotonic()
    session_dir = Path(args.session_dir).resolve(strict=False)
    result_path = Path(args.result_file).resolve(strict=False) if args.result_file else session_dir / "probe-result.json"
    result = {
        "protocolVersion": 1, "supported": False, "reasonCode": "internal_error",
        "message": "当前系统暂时不支持 DLSS5。", "gpu": "", "featureId": 18,
        "width": 512, "height": 288, "framesProcessed": 0,
        "sessionId": uuid.uuid4().hex, "evidenceScope": "native-worker-session",
    }
    backend = None
    timer = None
    timed_out = threading.Event()

    def timeout():
        timed_out.set()
        if backend is not None and backend.controller is not None:
            backend.controller.stop()

    try:
        if result_path != session_dir and session_dir not in result_path.parents:
            raise Dlss5Error("invalid_result_path", "检测结果必须写入本次会话目录。")
        if not 1 <= args.timeout_seconds <= 300:
            raise Dlss5Error("invalid_timeout", "检测超时必须介于 1 至 300 秒。")
        # Missing runtime returns a useful structured reason without importing
        # numpy/OpenCV or loading any GPU code.
        validate_runtime_directory(args.runtime_dir)
        timer = threading.Timer(args.timeout_seconds, timeout)
        timer.daemon = True
        timer.start()
        with redirect_stdout(sys.stderr):
            backend = Dlss5Backend(args.runtime_dir, session_dir)
            result["gpu"] = str(backend.gpu.get("display_name", backend.gpu.get("name", "")))
            result["driver"] = str(backend.gpu.get("driver", ""))
            if timed_out.is_set():
                raise Dlss5Error("timeout", "DLSS5 实际推理检测超时。")
            source = sample_rgba(result["width"], result["height"])
            output = backend.process(source, result["width"], result["height"], 0, True)
            if source == output:
                raise Dlss5Error("output_unchanged", "DLSS5 检测帧没有像素变化，暂不能确认可用。")
            backend.close()
            if timed_out.is_set():
                raise Dlss5Error("timeout", "DLSS5 实际推理检测超时。")
            result.update(supported=True, reasonCode="ready", message="DLSS5 真实 NR 检测通过。",
                          framesProcessed=backend.frames_processed, evidence=backend.feature_evidence,
                          workerPid=backend.session.worker.pid)
    except Exception as exc:
        result["reasonCode"] = "timeout" if timed_out.is_set() else getattr(exc, "reason_code", "internal_error")
        result["message"] = "DLSS5 实际推理检测超时。" if timed_out.is_set() else str(exc)
        result["diagnostic"] = getattr(exc, "diagnostic", "") or str(exc)
        print(result["diagnostic"], file=sys.stderr)
    finally:
        if timer is not None:
            timer.cancel()
        if backend is not None:
            try:
                backend.close()
            except Exception as exc:
                print("DLSS5 cleanup: " + str(exc), file=sys.stderr)
                if result["supported"]:
                    result.update(supported=False, reasonCode="cleanup_failed", message="DLSS5 辅助进程未正常退出。")
        result["elapsedMs"] = round((time.monotonic() - start) * 1000)
    payload = json.dumps(result, ensure_ascii=False)
    try:
        if result_path != session_dir and session_dir in result_path.parents:
            result_path.parent.mkdir(parents=True, exist_ok=True)
            temporary = result_path.with_name(result_path.name + ".tmp")
            temporary.write_text(payload, encoding="utf-8")
            temporary.replace(result_path)
    except OSError as exc:
        result.update(supported=False, reasonCode="result_write_failed", message="无法保存 DLSS5 检测结果。")
        print(str(exc), file=sys.stderr)
        payload = json.dumps(result, ensure_ascii=False)
    print(payload, flush=True)
    return 0 if result["supported"] else 2


if __name__ == "__main__":
    raise SystemExit(main())
