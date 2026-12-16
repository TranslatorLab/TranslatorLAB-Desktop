"""Authenticated single-frame engine rendering or bounded legacy asset preparation."""
from __future__ import annotations
import argparse
from collections import OrderedDict
import ctypes
import hmac
import hashlib
import json
import math
import os
from pathlib import Path
import socket
import struct
import subprocess
import sys
import threading
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from runtime_adapter import Dlss5Backend, Dlss5Error, MAX_ENCODED_ASSET, SessionDiagnostics

PROTOCOL = 2
MAX_HEADER = 8192
MAX_PLAN = 256 * 1024
MAX_OUTPUT_VIDEO = 24 * 1024 * 1024
DEFAULT_INFLIGHT_BUDGET = 256 * 1024 * 1024
DEFAULT_RENDER_BUDGET = 512 * 1024 * 1024
MAX_RENDER_WIDTH = 3840
MAX_RENDER_HEIGHT = 2160
MAX_RENDER_BYTES = MAX_RENDER_WIDTH * MAX_RENDER_HEIGHT * 4
RENDER_DEADLINE_SECONDS = 20
MAX_PRESENTATION_IDENTITIES = 512
MAX_STATIC_PRESENTATION_IDENTITIES = 96
DIAGNOSTICS = None


class VerifiedOutputLedger:
    """Helper-session evidence for immutable outputs already copied to Ren'Py.

    A size-only worker restart does not invalidate those output textures. Static
    proofs have an independent budget so a long video cannot evict the evidence
    for its cached background. No ledger record contains pixels or a live fence
    lease: current GPU work is still verified against the current owned worker.
    """
    def __init__(self):
        self.static, self.dynamic = OrderedDict(), OrderedDict()

    def retain(self, request, processed_frames, feature_verified):
        if not feature_verified or processed_frames <= 0:
            raise Dlss5Error("nr_unverified","当前画面没有可保留的增强证据。")
        records = self.dynamic if request.get("dynamic",False) else self.static
        records[request["sequence"]] = {"request":dict(request),"acknowledged":False,
            "processedFrames":processed_frames,"feature18Verified":True}
        limit = MAX_PRESENTATION_IDENTITIES if records is self.dynamic else MAX_STATIC_PRESENTATION_IDENTITIES
        while len(records)>limit:
            # Dynamic results awaiting presentation in the player's FIFO survive
            # the churn of already displayed frames. Static entries are LRU by
            # prepare/present and have their own larger-than-cache hard bound.
            victim = next((sequence for sequence,proof in records.items() if proof["acknowledged"]),None) if records is self.dynamic else None
            if victim is None: records.popitem(last=False)
            else: del records[victim]

    def _matching(self, header, identity_fields):
        sequence = header.get("sequence")
        if type(sequence) is not int:
            return None,None
        for records in (self.static,self.dynamic):
            proof = records.get(sequence)
            if proof is not None and all(type(header.get(key)) is type(proof["request"][key])
                    and header.get(key)==proof["request"][key] for key in identity_fields):
                return records,proof
        return None,None

    def acknowledge(self, header, identity_fields, control_gate):
        records,proof = self._matching(header,identity_fields)
        if proof is None: return None
        revision = header.get("displayRevision",header.get("controlRevision"))
        if (type(revision) is not int or type(header.get("bytes",0)) is not int or header.get("bytes",0)!=0
                or not control_gate.active(dict(proof["request"],controlRevision=revision))):
            return None
        records.move_to_end(header["sequence"])
        if proof["acknowledged"]: return None
        proof["acknowledged"] = True
        return proof,revision

    def release(self, header, identity_fields):
        records,proof = self._matching(header,identity_fields)
        if proof is not None: del records[header["sequence"]]


class RenderCadence:
    """Small cost history used to pace dynamic submissions, never a frame FIFO.

    Source PTS and the game's original audio clock own playback; this is only
    backpressure advice. A higher observed throughput is not a fixed FPS claim.
    """
    def __init__(self):
        self.samples = []

    def observe(self, milliseconds):
        if type(milliseconds) not in (int,float) or not math.isfinite(milliseconds) or not 0 < milliseconds <= 30000:
            return self.interval()
        # Startup model loading is a separate prefill cost, not sustained rate.
        if not self.samples and milliseconds > 1000:
            return self.interval()
        self.samples.append(float(milliseconds))
        del self.samples[:-24]
        return self.interval()

    def interval(self):
        if not self.samples: return 1000.0/30
        ordered = sorted(self.samples)
        return round(min(1000.0,max(1000.0/60,ordered[int((len(ordered)-1)*0.8)]*1.10)),2)


def temporal_request(header):
    dynamic, reset = header.get("dynamic",False), header.get("temporalReset",True)
    key, sample = header.get("temporalKey",""), header.get("sampleTime")
    process_ms = header.get("processMs",0)
    if (type(dynamic) is not bool or type(reset) is not bool or type(key) is not str
            or len(key)>256 or "\0" in key
            or (sample is not None and (type(sample) not in (int,float) or not math.isfinite(sample) or not 0 <= sample <= 1e15))
            or type(process_ms) not in (int,float) or not math.isfinite(process_ms) or not 0 <= process_ms <= 30000):
        raise Dlss5Error("frame_protocol_invalid","游戏动态画面的时序标识无效。")
    return {"dynamic":dynamic,"temporalReset":reset,"temporalKey":key,"sampleTime":sample,"processMs":process_ms}


def serve_video_command(connection, header, backend):
    """Serialized decode requests share the render socket, never the NR worker.

    Only encoded bytes supplied by Ren'Py's loader are accepted: no host pathname
    opening API, no network protocol, no game or save writes. Unsupported clips
    return a clip-specific result instead of tearing down image enhancement.
    """
    kind = header.get("type")
    if kind not in ("video_open","video_next","video_close"):
        return False
    from video_buffer import AheadVideoDecoder, VideoUnsupported, MAX_STREAM_SOURCE_BYTES
    video_id, size = header.get("videoId"), header.get("bytes")
    if (type(video_id) is not str or not 1 <= len(video_id) <= 128
            or any(ord(char)<33 or ord(char)>126 for char in video_id)
            or type(size) is not int or not 0 <= size <= MAX_STREAM_SOURCE_BYTES
            or (kind == "video_open") != (size>0)):
        raise Dlss5Error("frame_protocol_invalid","视频缓冲请求无效。")
    identity = {"protocolVersion":PROTOCOL,"videoId":video_id}
    encoded = None
    try:
        if kind == "video_open":
            # Include upload copies, two queued frames, reader/response frames
            # and native history. This is admission, not whole-process RSS.
            reservation = size*2+MAX_RENDER_WIDTH*MAX_RENDER_HEIGHT*4*6
            if not memory_available(reservation):
                discard_exact(connection,size)
                raise VideoUnsupported("memory_pressure")
            encoded = read_exact(connection,size)
            if backend.video_decoder is not None:
                backend.video_decoder.close()
                backend.video_decoder = None
            decoder = AheadVideoDecoder(encoded,backend.runtime_dir,backend.session_dir,
                register_process=backend.controller.register,
                unregister_process=getattr(backend.controller,"unregister",lambda process:None),
                max_width=header.get("maxWidth",1280),max_height=header.get("maxHeight",720),
                start_seconds=header.get("startSeconds",0.0),max_frame_rate=header.get("maxFrameRate",30.0),
                memory_check=memory_available)
            decoder.video_id = video_id
            backend.video_decoder = decoder
            if DIAGNOSTICS is not None:
                DIAGNOSTICS.record("video_admitted", operation=json.dumps({k:decoder.metadata[k] for k in
                    ("sourceWidth","sourceHeight","width","height","streamIndex","videoStreams")}))
            send_message(connection,{"type":"video_opened",**identity,**decoder.metadata,"bytes":0})
        else:
            decoder = backend.video_decoder
            if decoder is None or decoder.video_id != video_id:
                if kind == "video_close":
                    send_message(connection,{"type":"video_closed",**identity,"bytes":0})
                    return True
                raise VideoUnsupported("video_session_changed")
            if kind == "video_close":
                decoder.close()
                backend.video_decoder = None
                send_message(connection,{"type":"video_closed",**identity,"bytes":0})
            else:
                response, raw = decoder.next_frame()
                send_message(connection,{**response,**identity,"bytes":len(raw)},raw)
        return True
    except BridgeConnectionError:
        raise
    except (VideoUnsupported,OSError,ValueError,subprocess.TimeoutExpired) as error:
        # VideoUnsupported contains bounded internal reason codes only. Native
        # errors remain in diagnostics and do not become English popup strings.
        reason = str(error) if isinstance(error,VideoUnsupported) else "video_decode_failed"
        if not reason or len(reason)>128 or any(c not in "abcdefghijklmnopqrstuvwxyz0123456789_" for c in reason):
            reason = "video_decode_failed"
        if backend.video_decoder is not None and getattr(backend.video_decoder,"video_id",None)==video_id:
            backend.video_decoder.close()
            backend.video_decoder = None
        if isinstance(error,VideoUnsupported):
            source_name = header.get("sourceName", "")
            if not isinstance(source_name,str): source_name = ""
            error.diagnostic = json.dumps({"videoId":video_id,"sourceName":source_name[:384],**error.details},ensure_ascii=False)
        if DIAGNOSTICS is not None: DIAGNOSTICS.record("video_unavailable",reason,error)
        send_message(connection,{"type":"video_error",**identity,"bytes":0,"reason":reason})
        return True
    finally:
        encoded = None


class BridgeConnectionError(ConnectionError):
    reason_code = "bridge_disconnected"


def diagnostic_stage(stage, request=None):
    if DIAGNOSTICS is not None: DIAGNOSTICS.stage(stage, request)


def record_exception(error, reason=None):
    if DIAGNOSTICS is not None:
        DIAGNOSTICS.record("failure", reason or failure_reason(error), error)


def record_bridge_failure(header, reason):
    """Retain bounded native bridge diagnostics locally, never in UI events."""
    if DIAGNOSTICS is None: return
    stage = header.get("diagnosticStage")
    if stage not in ("gpu_copy", "gpu_capture", "gpu_cache", "gpu_init", "gpu_display", "renderer_failure"):
        stage = "bridge_render_failure"
    detail = []
    for key, limit in (("diagnosticDetail", 1024), ("gpuNativeError", 512)):
        value = header.get(key)
        if isinstance(value, str):
            value = DIAGNOSTICS.text(value.replace("\r", " ").replace("\n", " "), limit)
            if value: detail.append(key + "=" + value)
    state = header.get("gpuNativeState")
    if type(state) is int and -1 <= state <= 8: detail.append("gpuNativeState=" + str(state))
    for key in ("gpuObservedFence", "gpuDeviceRemovedReason"):
        value = header.get(key)
        if type(value) is int and -(2**31) <= value <= 2**64-1: detail.append(key + "=" + str(value))
    DIAGNOSTICS.stage(stage)
    DIAGNOSTICS.record("bridge_failure", reason,
        Dlss5Error(reason, stage, "; ".join(detail)), operation=stage)


def failure_reason(error):
    return getattr(error, "reason_code", "runtime_io_failed" if isinstance(error, OSError) else "render_failed")


class _MemoryStatus(ctypes.Structure):
    _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong)] + [
        (name, ctypes.c_ulonglong) for name in ("total", "available", "page_total", "page_available",
                                              "virtual_total", "virtual_available", "extended")]


def memory_available(reservation=0):
    if os.name != "nt":
        return True
    status = _MemoryStatus()
    status.length = ctypes.sizeof(status)
    if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
        return False
    reserve_floor = max(2 * 1024**3, status.total // 10)
    return status.available >= reserve_floor + reservation


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate protocol field.")
        result[key] = value
    return result


def read_exact(connection, size):
    output = bytearray(size)
    view = memoryview(output)
    position = 0
    while position < size:
        try:
            count = connection.recv_into(view[position:position+262144])
        except OSError as error:
            raise BridgeConnectionError("Game socket receive failed.") from error
        if not count:
            raise BridgeConnectionError("Game connection closed while receiving.")
        position += count
    return bytes(output)


def discard_exact(connection, size):
    remaining = size
    while remaining:
        try:
            part = connection.recv(min(remaining, 65536))
        except OSError as error:
            raise BridgeConnectionError("Game socket drain failed.") from error
        if not part:
            raise BridgeConnectionError("Game connection closed while draining.")
        remaining -= len(part)


def read_header(connection):
    size = struct.unpack("<I", read_exact(connection, 4))[0]
    if not 0 < size <= MAX_HEADER:
        raise ValueError("Invalid DLSS5 protocol header size.")
    value = json.loads(read_exact(connection, size), object_pairs_hook=unique_object)
    if not isinstance(value, dict):
        raise ValueError("Invalid DLSS5 protocol header.")
    return value


def send_message(connection, header, body=b""):
    encoded = json.dumps(header, separators=(",", ":")).encode("utf-8")
    if len(encoded) > MAX_HEADER:
        raise ValueError("DLSS5 response header too large.")
    try:
        connection.sendall(struct.pack("<I", len(encoded)) + encoded)
        if body:
            connection.sendall(body)
    except OSError as error:
        raise BridgeConnectionError("Game socket send failed.") from error


def emit(event, **values):
    if event == "failed" and DIAGNOSTICS is not None:
        values = {**DIAGNOSTICS.snapshot(), **values}
        DIAGNOSTICS.record("failed_event", values.get("reason", ""))
    print(json.dumps({"protocolVersion": PROTOCOL, "event": event, **values},
                     ensure_ascii=False, separators=(",", ":")), flush=True)


class InflightBudget:
    """Hard cap for known encoded/decoded/transport payloads, not process RSS."""
    def __init__(self, limit):
        self.limit = limit
        self.used = 0
        self.peak = 0

    def reserve(self, amount):
        if type(amount) is not int or amount < 0 or amount > self.limit - self.used:
            return False
        self.used += amount
        self.peak = max(self.peak, self.used)
        return True

    def release(self, amount):
        if not 0 <= amount <= self.used:
            raise ValueError("Invalid buffer reservation release.")
        self.used -= amount


def required_reservation(encoded_size, canvas_width, canvas_height, kind):
    # recv -> bytes, decoder/channel conversion, padded input, motion, output,
    # crop and response ownership are charged before reading an encoded body.
    pixels = canvas_width * canvas_height * 4
    reserve = 2 * encoded_size + 12 * pixels + 8 * 1024 * 1024
    if kind == "video":
        reserve += 2 * MAX_OUTPUT_VIDEO + 24 * 1024 * 1024
    return reserve


class BufferPlanGate:
    """C# atomically replaces a bounded plan; missing/invalid plans admit nothing."""
    def __init__(self, session_dir):
        self.path = Path(session_dir) / "buffer-plan.json"
        self.stamp = None
        self.plan = None
        self.revision = -1

    def _refresh(self):
        try:
            stat = self.path.stat()
            stamp = (stat.st_mtime_ns, stat.st_size)
            if stamp == self.stamp:
                return
            self.stamp = stamp
            self.plan = None
            if not 0 < stat.st_size <= MAX_PLAN:
                return
            with self.path.open("rb") as stream:
                data = stream.read(MAX_PLAN + 1)
            if len(data) > MAX_PLAN:
                return
            plan = json.loads(data.decode("utf-8-sig"), object_pairs_hook=unique_object)
            if (type(plan) is not dict or plan.get("protocolVersion") != 2
                    or type(plan.get("generation")) is not int or plan["generation"] < 0
                    or type(plan.get("revision")) is not int or plan["revision"] < self.revision
                    or type(plan.get("paused")) is not bool
                    or type(plan.get("displayPaused", False)) is not bool
                    or type(plan.get("controlRevision", 0)) is not int or plan.get("controlRevision", 0) < 0
                    or type(plan.get("media")) is not list or len(plan["media"]) > 96):
                return
            self.revision = plan["revision"]
            self.plan = plan
        except (OSError, UnicodeError, ValueError, TypeError):
            self.stamp = None
            self.plan = None

    def active(self, request):
        self._refresh()
        plan = self.plan
        if plan is None or plan["paused"] or plan.get("displayPaused", False) or plan["generation"] != request["generation"]:
            return False
        return any(type(item) is dict and item.get("assetKey") == request["assetKey"]
                   and item.get("kind") == request["kind"]
                   and item.get("path") == request["path"] for item in plan["media"])

    def display_ack(self, header):
        self._refresh()
        plan = self.plan
        revision = header.get("controlRevision")
        if (plan is None or type(revision) is not int or revision <= 0
                or revision != plan.get("controlRevision", 0)
                or type(header.get("displayPaused")) is not bool
                or header["displayPaused"] != plan.get("displayPaused", False)
                or type(header.get("applied")) is not bool
                or header.get("scope") not in ("image", "video", "mixed", "empty", "frame")):
            return None
        result = {key: header[key] for key in ("controlRevision", "displayPaused", "applied", "scope")}
        if not result["applied"]:
            reason = header.get("reason")
            result["reason"] = reason if reason in ("video_seek_unsupported", "video_seek_failed", "display_switch_failed", "display_unsupported") else "display_switch_failed"
        return result


class RenderControlGate(BufferPlanGate):
    """Read only explicit display control; plot generation, media and pause are irrelevant."""
    def _refresh(self):
        try:
            stat = self.path.stat()
            stamp = (stat.st_mtime_ns, stat.st_size)
            if stamp == self.stamp:
                return
            self.stamp = stamp
            self.plan = None
            if not 0 < stat.st_size <= MAX_PLAN:
                return
            with self.path.open("rb") as stream:
                data = stream.read(MAX_PLAN + 1)
            if len(data) > MAX_PLAN:
                return
            plan = json.loads(data.decode("utf-8-sig"), object_pairs_hook=unique_object)
            if (type(plan) is not dict or plan.get("protocolVersion") != PROTOCOL
                    or type(plan.get("revision")) is not int or plan["revision"] < self.revision
                    or type(plan.get("controlRevision", 0)) is not int or plan.get("controlRevision", 0) < 0
                    or type(plan.get("displayPaused", False)) is not bool):
                return
            self.revision = plan["revision"]
            self.plan = plan
        except (OSError, UnicodeError, ValueError, TypeError):
            self.stamp = None
            self.plan = None

    def active(self, request):
        self._refresh()
        return (self.plan is not None and not self.plan.get("displayPaused", False)
                and request["controlRevision"] == self.plan.get("controlRevision", 0))


def validate_render_request(header, last_sequence):
    width, height = header.get("width"), header.get("height")
    sequence, generation = header.get("sequence"), header.get("generation")
    control = header.get("controlRevision")
    source_hash = header.get("sourceHash")
    if (header.get("type") != "render_frame" or type(width) is not int or type(height) is not int
            or not 64 <= width <= MAX_RENDER_WIDTH or not 64 <= height <= MAX_RENDER_HEIGHT
            or type(sequence) is not int or sequence <= last_sequence
            or type(generation) is not int or generation < 0
            or type(control) is not int or control < 0
            or type(header.get("bytes")) is not int or header["bytes"] != width * height * 4
            or type(source_hash) is not str or len(source_hash) != 64
            or any(char not in "0123456789abcdef" for char in source_hash)):
        raise Dlss5Error("frame_protocol_invalid", "游戏连续增强帧的尺寸或标识无效。")
    return {**{key: header[key] for key in ("width", "height", "sequence", "generation", "controlRevision", "sourceHash", "bytes")},
            **temporal_request(header)}


def render_identity(request):
    return {key: request[key] for key in ("sequence", "generation", "controlRevision", "sourceHash", "width", "height")}


GPU_IDENTITY_FIELDS = ("sequence", "generation", "controlRevision", "sourceToken", "width", "height",
                       "workerPid", "fenceHandle", "fenceValue", "adapterLuid")


def gpu_identity(request):
    return {key: request[key] for key in GPU_IDENTITY_FIELDS}


def validate_gpu_request(header, last_sequence):
    token = header.get("sourceToken")
    if (header.get("type") != "gpu_frame" or type(header.get("bytes")) is not int or header["bytes"] != 0
            or type(token) is not str or not 1 <= len(token) <= 128
            or any(ord(char) < 33 or ord(char) > 126 for char in token)
            or any(type(header.get(key)) is not int for key in GPU_IDENTITY_FIELDS if key != "sourceToken")
            or not last_sequence < header["sequence"] <= 0xFFFFFFFFFFFFFFFF
            or not 0 <= header["generation"] <= 0x7FFFFFFFFFFFFFFF
            or not 0 <= header["controlRevision"] <= 0x7FFFFFFFFFFFFFFF
            or not 64 <= header["width"] <= MAX_RENDER_WIDTH or not 64 <= header["height"] <= MAX_RENDER_HEIGHT
            or not 0 < header["workerPid"] <= 0xFFFFFFFF
            or any(not 0 < header[key] < 0xFFFFFFFFFFFFFFFF for key in ("fenceHandle", "fenceValue"))
            or not 0 <= header["adapterLuid"] <= 0xFFFFFFFFFFFFFFFF):
        raise Dlss5Error("frame_protocol_invalid", "游戏原生增强帧的尺寸或标识无效。")
    return {**gpu_identity(header),**temporal_request(header)}


def serve_gpu_frames(connection, backend, stop, control_gate, bridge_pid, dll_path=None):
    """Metadata-only acknowledgements, verified against our owned native worker."""
    last_sequence = -1
    delivered = VerifiedOutputLedger()
    cadence = RenderCadence()
    while not stop.is_set():
        diagnostic_stage("gpu_receive_header")
        header = read_header(connection)
        kind = header.get("type")
        if kind == "stop": return "stop"
        if serve_video_command(connection,header,backend): continue
        if kind == "ping":
            backend.gpu_worker.check_alive()
            backend.gpu_worker.log.read()
            send_message(connection, {"type":"pong", "protocolVersion":PROTOCOL})
            continue
        if kind == "display_state":
            acknowledgement = control_gate.display_ack(header)
            if acknowledgement is not None and acknowledgement["scope"] == "frame":
                if type(header.get("enhancedVisible")) is bool:
                    acknowledgement["enhancedVisible"] = header["enhancedVisible"]
                emit("display_state", **acknowledgement, gameNotifications=header.get("gameNotifications") is True)
            continue
        if kind in ("gpu_reconfigure", "gpu_fallback"):
            if (type(header.get("workerPid")) is not int or header["workerPid"] != backend.gpu_worker.worker.pid
                    or type(header.get("bytes")) is not int or header["bytes"] != 0):
                raise Dlss5Error("frame_protocol_invalid", "原生增强重配置请求无效。")
            diagnostic_stage("gpu_worker_reconfigure")
            backend.stop_gpu_worker()
            # Output textures remain owned by Ren'Py across a size-only worker
            # restart. Retain their verified immutable proof independently of
            # the retired worker's fence/process lifetime.
            if kind == "gpu_fallback":
                # A failed GL/D3D interop session may switch once to pixel
                # transport. NR still runs on the owned NVIDIA GPU worker.
                # The caller discards all old texture/proof caches on this path.
                if header.get("reason") == "gpu_transport_failed":
                    record_bridge_failure(header, "frame_upload_failed")
                if DIAGNOSTICS is not None:
                    DIAGNOSTICS.record("transport_fallback", "frame_upload_failed"
                        if header.get("reason") == "gpu_transport_failed" else "runtime_initialization_failed")
                send_message(connection, {"type":"cpu_configured", "protocolVersion":PROTOCOL, "transport":"cpu"})
                return "cpu"
            native = backend.start_gpu_worker(bridge_pid, dll_path)
            send_message(connection, {"type":"gpu_configured", "protocolVersion":PROTOCOL, "transport":"gpu", "native":native})
            continue
        if kind == "render_failed":
            allowed = {"frame_capture_failed", "frame_upload_failed", "frame_size_unsupported", "renderer_unsupported",
                       "renpy_version_unsupported", "renpy_api_unsupported", "video_processing_failed",
                       "frame_identity_mismatch", "frame_protocol_failed", "frame_wait_interrupted", "frame_timeout"}
            reason = header.get("reason")
            if type(reason) is not str or reason not in allowed or type(header.get("bytes",0)) is not int or header.get("bytes",0) != 0:
                raise Dlss5Error("frame_protocol_invalid", "游戏原生增强故障回执无效。")
            diagnostic_stage("gpu_bridge_failure")
            record_bridge_failure(header,reason)
            backend.gpu_worker.save_evidence()
            emit("failed", reason=reason, message="游戏原生增强绘制入口发生错误。",
                 gameNotifications=header.get("gameNotifications") is True)
            return "stop"
        if kind == "gpu_release":
            if type(header.get("bytes")) is not int or header["bytes"] != 0:
                raise Dlss5Error("frame_protocol_invalid","增强画面释放通知无效。")
            delivered.release(header,GPU_IDENTITY_FIELDS)
            continue
        if kind == "gpu_present":
            accepted = delivered.acknowledge(header,GPU_IDENTITY_FIELDS,control_gate)
            if accepted is not None:
                proof,display_revision = accepted
                # This acknowledges a texture that was verified when produced.
                # It must not demand a live retired worker or inspect a newer
                # worker's warmup evidence on behalf of this older output.
                emit("presented", **proof["request"], displayRevision=display_revision, mode="render", transport="gpu",
                     processedFrames=proof["processedFrames"],feature18Verified=proof["feature18Verified"],
                     gameNotifications=header.get("gameNotifications") is True)
            continue
        request = validate_gpu_request(header,last_sequence)
        last_sequence = request["sequence"]
        diagnostic_stage("gpu_verify_fence_and_nr",request)
        if not control_gate.active(request):
            send_message(connection,{"type":"error","protocolVersion":PROTOCOL,"transport":"gpu",**request,"bytes":0,"reason":"cancelled"})
            continue
        try:
            completed = backend.gpu_worker.verify(request)
            if completed is None:
                send_message(connection,{"type":"gpu_warming","protocolVersion":PROTOCOL,"transport":"gpu",**request,"bytes":0})
                continue
            if not control_gate.active(request) or stop.is_set():
                send_message(connection,{"type":"error","protocolVersion":PROTOCOL,"transport":"gpu",**request,"bytes":0,"reason":"cancelled"})
                continue
            interval = cadence.observe(request.get("processMs",0))
            send_message(connection,{"type":"gpu_verified","protocolVersion":PROTOCOL,"transport":"gpu",**request,"bytes":0,
                "feature18Verified":True,"processedFrames":backend.frames_processed,"verifiedFenceValue":completed,
                "recommendedIntervalMs":interval,"temporalCorrection":"source-gated-residual-v1"})
            delivered.retain(request,backend.frames_processed,True)
            emit("frame",**request,mode="render",transport="gpu",processedFrames=backend.frames_processed,
                 feature18Verified=True,verifiedFenceValue=completed,recommendedIntervalMs=interval)
        except BridgeConnectionError: raise
        except Exception as error:
            reason = failure_reason(error)
            record_exception(error,reason)
            emit("failed",reason=reason,message="当前游戏画面的原生增强验证失败。")
            send_message(connection,{"type":"error","protocolVersion":PROTOCOL,"transport":"gpu",**request,"bytes":0,"reason":reason})
            return "stop"
    return "stop"


def render_reservation(width, height):
    # Conservative known Python/pipe copies, padded source, motion and output;
    # the native process/driver's whole RSS is not claimed to be inside this cap.
    padded_bytes = (width + width % 2) * (height + height % 2) * 4
    return 12 * padded_bytes + 8 * 1024 * 1024


def process_render_with_deadline(backend, rgba, request):
    expired = threading.Event()
    def timeout():
        expired.set()
        controller = getattr(backend, "controller", None)
        if controller is not None:
            controller.cancel.set()
            controller.terminate_processes()
    watchdog = threading.Timer(RENDER_DEADLINE_SECONDS, timeout)
    watchdog.daemon = True
    watchdog.start()
    try:
        try:
            result = backend.process_render_frame(rgba, request["width"], request["height"], frame=request["sequence"])
            if request.get("dynamic"):
                result = backend.stabilize_frame(rgba,result,request["width"],request["height"],
                    key=request.get("temporalKey") or (request["generation"],request["controlRevision"]),
                    reset=request.get("temporalReset",True),sample_time=request.get("sampleTime"))
            else:
                backend.clear_temporal_history()
        except Exception as error:
            if expired.is_set():
                raise Dlss5Error("frame_timeout", "当前游戏画面的连续增强超时。") from error
            raise
        if expired.is_set():
            raise Dlss5Error("frame_timeout", "当前游戏画面的连续增强超时。")
        return result
    finally:
        watchdog.cancel()


def serve_render_frames(connection, backend, stop, control_gate, budget):
    """One request/response at a time. No asset/video work can share this worker."""
    last_sequence = -1
    delivered = VerifiedOutputLedger()
    cadence = RenderCadence()
    while not stop.is_set():
        diagnostic_stage("receive_header")
        header = read_header(connection)
        kind = header.get("type")
        if kind == "stop":
            return
        if serve_video_command(connection,header,backend): continue
        if kind == "ping":
            send_message(connection, {"type": "pong", "protocolVersion": PROTOCOL})
            continue
        if kind == "display_state":
            acknowledgement = control_gate.display_ack(header)
            if acknowledgement is not None and acknowledgement["scope"] == "frame":
                emit("display_state", **acknowledgement, gameNotifications=header.get("gameNotifications") is True)
            continue
        if kind == "unsupported":
            emit("failed", reason="renderer_unsupported", message="当前游戏渲染器无法接入连续增强。")
            return
        if kind == "render_failed":
            diagnostic_stage("bridge_render_failure")
            reason = header.get("reason")
            allowed = {"frame_capture_failed", "frame_upload_failed", "frame_size_unsupported",
                       "renpy_version_unsupported", "renpy_api_unsupported", "video_processing_failed",
                       "renderer_unsupported", "frame_identity_mismatch", "frame_protocol_failed",
                       "frame_wait_interrupted", "frame_timeout"}
            if (type(reason) is not str or reason not in allowed
                    or type(header.get("bytes", 0)) is not int or header.get("bytes", 0) != 0):
                raise Dlss5Error("frame_protocol_invalid", "游戏连续增强故障回执无效。")
            record_bridge_failure(header,reason)
            emit("failed", reason=reason, message="游戏连续增强绘制入口发生错误。",
                 gameNotifications=header.get("gameNotifications") is True)
            return
        if kind == "presented":
            accepted = delivered.acknowledge(header,("sequence","generation","controlRevision","sourceHash"),control_gate)
            if accepted is not None:
                proof,display_revision = accepted
                emit("presented", **render_identity(proof["request"]), processedFrames=proof["processedFrames"],
                     feature18Verified=proof["feature18Verified"], mode="render",displayRevision=display_revision,
                     gameNotifications=header.get("gameNotifications") is True)
            continue
        request = validate_render_request(header, last_sequence)
        diagnostic_stage("admission", request)
        last_sequence = request["sequence"]
        reserve = render_reservation(request["width"], request["height"])
        admitted = budget.reserve(reserve)
        if not admitted or not memory_available(reserve):
            if admitted:
                budget.release(reserve)
            discard_exact(connection, request["bytes"])
            reason = "frame_budget" if not admitted else "memory_pressure"
            emit("failed", reason=reason, message="系统内存不足，连续增强已停止。")
            send_message(connection, {"type": "error", "protocolVersion": PROTOCOL,
                **render_identity(request), "bytes": 0, "reason": reason})
            return
        rgba = result = None
        try:
            if not control_gate.active(request):
                discard_exact(connection, request["bytes"])
                send_message(connection, {"type": "error", "protocolVersion": PROTOCOL,
                    **render_identity(request), "bytes": 0, "reason": "cancelled"})
                continue
            diagnostic_stage("receive_frame", request)
            rgba = read_exact(connection, request["bytes"])
            diagnostic_stage("verify_source", request)
            if hashlib.sha256(rgba).hexdigest() != request["sourceHash"]:
                raise Dlss5Error("frame_source_mismatch", "游戏画面数据与请求标识不一致。")
            started = time.monotonic()
            diagnostic_stage("native_process", request)
            result = process_render_with_deadline(backend, rgba, request)
            elapsed = round((time.monotonic() - started) * 1000, 2)
            diagnostic_stage("verify_output", request)
            if not control_gate.active(request) or stop.is_set():
                send_message(connection, {"type": "error", "protocolVersion": PROTOCOL,
                    **render_identity(request), "bytes": 0, "reason": "cancelled"})
                continue
            if len(result) != request["bytes"] or not backend.feature_evidence or backend.frames_processed <= 0:
                raise Dlss5Error("nr_unverified", "当前游戏画面未取得有效的连续增强结果。")
            diagnostic_stage("send_frame", request)
            send_message(connection, {"type": "render_frame", "protocolVersion": PROTOCOL,
                **render_identity(request), "bytes": len(result), "feature18Verified": True,
                "processedFrames": backend.frames_processed, "processMs": elapsed,
                "recommendedIntervalMs":cadence.observe(elapsed),
                "temporalCorrection":"source-gated-residual-v1" if request.get("dynamic") else "none"}, result)
            delivered.retain(request,backend.frames_processed,True)
            emit("frame", **render_identity(request), mode="render", processedFrames=backend.frames_processed,
                 feature18Verified=True, processMs=elapsed, reservedBytes=reserve, peakReservedBytes=budget.peak)
        except BridgeConnectionError:
            raise
        except Exception as error:
            reason = failure_reason(error)
            record_exception(error, reason)
            emit("failed", reason=reason, message="当前游戏画面的连续增强失败。")
            send_message(connection, {"type": "error", "protocolVersion": PROTOCOL,
                **render_identity(request), "bytes": 0, "reason": reason})
            return
        finally:
            rgba = result = None
            budget.release(reserve)
            controller = getattr(backend, "controller", None)
            if controller is not None and hasattr(controller, "prune"):
                controller.prune()


def validate_asset_request(header, last_request, canvas):
    request_id = header.get("requestId")
    generation = header.get("generation")
    kind = header.get("kind", "video" if header.get("type") == "video" else "image")
    key, path = header.get("assetKey"), header.get("path")
    size = header.get("bytes")
    if (header.get("type") not in ("asset", "video")
            or type(request_id) is not int or request_id <= last_request
            or type(generation) is not int or generation < 0
            or type(size) is not int or not 0 < size <= MAX_ENCODED_ASSET
            or type(key) is not str or not 0 < len(key) <= 2304 or "\0" in key
            or type(path) is not str or not 0 < len(path) <= 2048 or "\0" in path
            or path.startswith(("/", "\\")) or ":" in path or ".." in path.replace("\\", "/").split("/")
            or kind not in ("image", "video")
            or (header.get("type") == "video") != (kind == "video")
            or type(header.get("canvasWidth")) is not int or type(header.get("canvasHeight")) is not int
            or (header["canvasWidth"], header["canvasHeight"]) != canvas):
        raise ValueError("Invalid DLSS5 asset request identity, path, size or canvas.")
    return {"requestId": request_id, "generation": generation, "assetKey": key,
            "path": path, "kind": kind, "bytes": size}


def response_identity(request):
    return {"protocolVersion": PROTOCOL, "requestId": request["requestId"],
            "sequence": request["requestId"], "generation": request["generation"],
            "assetKey": request["assetKey"], "kind": request["kind"]}


def prepare_asset(backend, request, encoded, cancelled):
    if request["kind"] == "image":
        return backend.process_asset(encoded, cancelled=cancelled)
    from video_buffer import render_video

    def process_frame(rgba, width, height, index):
        if cancelled():
            raise Dlss5Error("cancelled", "剧情位置已变化，停止本项预取。")
        result = backend.process_asset_rgba(rgba, width, height, frame=index)
        result = backend.stabilize_frame(rgba,result,width,height,
            key=(request["generation"],request["assetKey"]),reset=index==0)
        if cancelled():
            raise Dlss5Error("cancelled", "剧情位置已变化，停止本项预取。")
        return result

    return render_video(encoded, backend.runtime_dir, backend.session_dir,
                        process_frame=process_frame, register_process=backend.controller.register,
                        cancelled=cancelled)


def parent_alive(pid):
    if os.name != "nt":
        try:
            os.kill(pid, 0)
            return True
        except OSError:
            return False
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.restype = ctypes.c_void_p
    kernel.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_ulong)]
    kernel.CloseHandle.argtypes = [ctypes.c_void_p]
    handle = kernel.OpenProcess(0x1000, False, pid)
    if not handle:
        return False
    try:
        code = ctypes.c_ulong()
        return bool(kernel.GetExitCodeProcess(handle, ctypes.byref(code))) and code.value == 259
    finally:
        kernel.CloseHandle(handle)


def serve_assets(connection, backend, stop, plan_gate, budget, canvas):
    last_request = -1
    delivered = OrderedDict()
    while not stop.is_set():
        header = read_header(connection)
        kind = header.get("type")
        if kind == "stop":
            break
        if kind == "unsupported":
            emit("failed", reason="renderer_unsupported", message="当前游戏渲染器暂不支持预增强资源，已保留原画面。")
            return
        if kind == "ping":
            send_message(connection, {"type": "pong", "protocolVersion": PROTOCOL})
            continue
        if kind == "display_state":
            acknowledgement = plan_gate.display_ack(header)
            if acknowledgement is not None:
                emit("display_state", **acknowledgement)
            continue
        if kind == "presented":
            request_id = header.get("requestId", header.get("sequence"))
            if type(request_id) is not int or type(header.get("generation")) is not int or type(header.get("assetKey")) is not str:
                continue
            identity = delivered.get(request_id)
            if (identity is None or identity[0] != header.get("generation")
                    or identity[1] != header.get("assetKey")):
                # A bridge cache lease may outlive the bounded proof ledger.
                # Unknown ACKs prove nothing, but do not kill a valid session.
                continue
            emit("presented", processedFrames=backend.frames_processed,
                 sequence=request_id, requestId=request_id, generation=identity[0],
                 assetKey=identity[1], feature18Verified=bool(backend.feature_evidence))
            continue
        request = validate_asset_request(header, last_request, canvas)
        last_request = request["requestId"]
        reserve = required_reservation(request["bytes"], *canvas, request["kind"])
        admitted = budget.reserve(reserve)
        cancelled = lambda: stop.is_set() or not plan_gate.active(request) or not memory_available()
        pressure = not memory_available(reserve)
        if not admitted or pressure or cancelled():
            if admitted:
                budget.release(reserve)
            discard_exact(connection, request["bytes"])
            send_message(connection, {"type": "error", **response_identity(request), "bytes": 0,
                "reason": "budget" if not admitted else "memory_pressure" if pressure else "cancelled"})
            continue
        encoded = output = None
        try:
            encoded = read_exact(connection, request["bytes"])
            started = time.monotonic()
            output, metadata = prepare_asset(backend, request, encoded, cancelled)
            if cancelled():
                raise Dlss5Error("cancelled", "剧情位置已变化，停止本项预取。")
            elapsed = round((time.monotonic()-started)*1000, 2)
            if request["kind"] == "image":
                if len(output) != metadata["width"]*metadata["height"]*4:
                    raise Dlss5Error("output_invalid", "增强图片尺寸无效。")
            elif not 0 < len(output) <= MAX_OUTPUT_VIDEO:
                raise Dlss5Error("output_size", "增强短片超出缓冲上限。")
            if not backend.feature_evidence:
                raise Dlss5Error("nr_unverified", "未验证真实 NR。")
            send_message(connection, {"type": "video" if request["kind"] == "video" else "asset",
                **metadata, **response_identity(request), "bytes": len(output), "processingMs": elapsed,
                "feature18Verified": True, "processedFrames": backend.frames_processed}, output)
            delivered[request["requestId"]] = (request["generation"], request["assetKey"])
            while len(delivered) > 256:
                delivered.popitem(last=False)
            emit("frame", **{key: value for key, value in response_identity(request).items() if key != "protocolVersion"},
                 processedFrames=backend.frames_processed, processMs=elapsed, feature18Verified=True,
                 reservedBytes=reserve, peakReservedBytes=budget.peak)
        except (EOFError, OSError):
            raise
        except Exception as error:
            send_message(connection, {"type": "error", **response_identity(request), "bytes": 0,
                "reason": getattr(error, "reason_code", "video_unsupported" if request["kind"] == "video" else "asset_failed")})
            emit("asset_failed", requestId=request["requestId"], assetKey=request["assetKey"],
                 generation=request["generation"], reason=getattr(error, "reason_code", "asset_failed"))
        finally:
            encoded = output = None
            budget.release(reserve)
            controller = getattr(backend, "controller", None)
            if controller is not None and hasattr(controller, "prune"):
                controller.prune()


def main():
    global DIAGNOSTICS
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser()
    parser.add_argument("--runtime-dir", required=True)
    parser.add_argument("--session-dir", required=True)
    parser.add_argument("--parent-pid", required=True, type=int)
    parser.add_argument("--mode", choices=("asset", "render"), default="asset")
    parser.add_argument("--gpu-dll", help="Explicit absolute GPU transport DLL path for isolated validation.")
    parser.add_argument("--canvas-width", type=int, default=1920)
    parser.add_argument("--canvas-height", type=int, default=1088)
    parser.add_argument("--inflight-budget-bytes", type=int)
    args = parser.parse_args()
    if args.gpu_dll is not None and not Path(args.gpu_dll).is_absolute():
        parser.error("--gpu-dll must be an absolute path")
    limit = DEFAULT_RENDER_BUDGET if args.mode == "render" else DEFAULT_INFLIGHT_BUDGET
    if args.inflight_budget_bytes is None:
        args.inflight_budget_bytes = limit
    token = os.environ.pop("EN_CN_LT_DLSS5_TOKEN", "")
    DIAGNOSTICS = SessionDiagnostics(args.session_dir, secrets=(token,))
    if len(token) < 32 or args.parent_pid <= 0 or not 0 < args.inflight_budget_bytes <= limit:
        emit("failed", reason="invalid_session", message="DLSS5 会话参数无效。")
        return 2
    canvas = (args.canvas_width, args.canvas_height)
    stop = threading.Event()
    backend = None
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    connections = []

    def request_stop(reason="host_shutdown"):
        if not stop.is_set():
            DIAGNOSTICS.record("session_stop", reason)
        stop.set()
        for item in list(connections) + [listener]:
            try:
                item.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                item.close()
            except OSError:
                pass
        if backend is not None and backend.controller is not None:
            backend.controller.cancel.set()
            backend.controller.terminate_processes()

    def watch_parent():
        while not stop.wait(1.0):
            if not parent_alive(args.parent_pid):
                request_stop("parent_exited")
                return

    def watch_stdin():
        try:
            for line in sys.stdin:
                if line.strip().lower() in ("stop", "quit"):
                    request_stop("stop_requested")
                    return
        except (OSError, ValueError):
            pass
        request_stop("stdin_closed")

    try:
        diagnostic_stage("backend_initialize")
        backend = Dlss5Backend(Path(args.runtime_dir), Path(args.session_dir), diagnostics=DIAGNOSTICS)
        threading.Thread(target=watch_parent, daemon=True).start()
        threading.Thread(target=watch_stdin, daemon=True).start()
        started = time.monotonic()
        if args.mode == "asset":
            backend.warmup(*canvas)
        if stop.is_set():
            return 0
        if args.mode == "asset":
            emit("warm", canvasWidth=canvas[0], canvasHeight=canvas[1],
                 processMs=round((time.monotonic()-started)*1000, 2), feature18Verified=bool(backend.feature_evidence))
        diagnostic_stage("listener_setup")
        try:
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            listener.settimeout(1.0)
        except OSError as error:
            raise BridgeConnectionError("Game listener setup failed.") from error
        emit("ready", port=listener.getsockname()[1], mode=args.mode,
             canvasWidth=canvas[0], canvasHeight=canvas[1])
        deadline = time.monotonic() + 120
        authenticated = False
        diagnostic_stage("bridge_authenticate")
        while not stop.is_set() and time.monotonic() < deadline:
            try:
                connection, _ = listener.accept()
            except socket.timeout:
                continue
            except OSError as error:
                raise BridgeConnectionError("Game listener accept failed.") from error
            connections.append(connection)
            connection.settimeout(10)
            try:
                hello = read_header(connection)
                supplied = hello.get("token", "")
                if (hello.get("type") != "hello" or hello.get("protocolVersion") != PROTOCOL
                        or not isinstance(supplied, str) or not hmac.compare_digest(supplied, token)
                        or hello.get("mode", "asset") != args.mode
                        or (args.mode == "asset" and (hello.get("canvasWidth", canvas[0]), hello.get("canvasHeight", canvas[1])) != canvas)):
                    connection.close()
                    connections.remove(connection)
                    continue
                authenticated = True
                break
            except (ValueError, EOFError, OSError):
                connection.close()
                connections.remove(connection)
        if not authenticated:
            if not stop.is_set():
                emit("failed", reason="bridge_timeout", message="DLSS5 游戏资源桥未连接，已使用原始画面。")
            return 0
        transport = hello.get("transport","cpu") if args.mode == "render" else "cpu"
        native = None
        bridge_pid = hello.get("bridgePid")
        if transport not in ("cpu","gpu"):
            raise Dlss5Error("frame_protocol_invalid", "游戏原生增强传输类型无效。")
        if transport == "gpu":
            if type(bridge_pid) is not int or not 0 < bridge_pid <= 0xFFFFFFFF or not parent_alive(bridge_pid):
                raise Dlss5Error("frame_protocol_invalid", "游戏进程标识无效。")
            diagnostic_stage("gpu_worker_initialize")
            try:
                native = backend.start_gpu_worker(bridge_pid,args.gpu_dll)
            except Exception as error:
                # A failed initialization has no verified frame. CPU is admitted
                # only after owned native cleanup has completed successfully.
                backend.stop_gpu_worker()
                DIAGNOSTICS.record("transport_fallback",failure_reason(error),error)
                transport = "cpu"
        response = {"type":"hello","protocolVersion":PROTOCOL,"mode":args.mode,"transport":transport,
                    "canvasWidth":canvas[0],"canvasHeight":canvas[1],"warmed":args.mode == "asset",
                    "maxFrameWidth":MAX_RENDER_WIDTH,"maxFrameHeight":MAX_RENDER_HEIGHT,
                    "maxFrameBytes":MAX_RENDER_BYTES,"maxInFlightFrames":1,
                    "maxEncodedBytes":MAX_ENCODED_ASSET,"inflightBudgetBytes":args.inflight_budget_bytes}
        if native is not None: response["native"] = native
        send_message(connection,response)
        emit("attached",renderer=hello.get("renderer","unknown"),mode=args.mode,transport=transport)
        connection.settimeout(120)
        if args.mode == "render":
            connection.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 262144)
            gate = RenderControlGate(args.session_dir)
            if transport == "gpu":
                transport = serve_gpu_frames(connection,backend,stop,gate,bridge_pid,args.gpu_dll)
            if transport == "cpu":
                serve_render_frames(connection, backend, stop, gate, InflightBudget(args.inflight_budget_bytes))
        else:
            serve_assets(connection, backend, stop, BufferPlanGate(args.session_dir),
                         InflightBudget(args.inflight_budget_bytes), canvas)
        return 0
    except BridgeConnectionError as error:
        if not stop.is_set():
            record_exception(error)
            emit("failed", reason="bridge_disconnected", message="DLSS5 游戏渲染连接已结束，已使用原始画面。")
        return 0
    except Exception as error:
        if not stop.is_set():
            record_exception(error)
            emit("failed", reason=failure_reason(error),
                 message="DLSS5 资源增强暂不可用，已使用原始画面。")
        return 1
    finally:
        request_stop()
        if backend is not None:
            try:
                backend.close()
            except Exception:
                pass


if __name__ == "__main__":
    raise SystemExit(main())
