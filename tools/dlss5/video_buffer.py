"""Bounded video lookahead for the active render path and legacy clip preparation.

Only the final encoded clip lives in the game's RAM cache. Decoder and encoder
are separate owned processes; one raw frame is processed at a time. The input
is a bounded private temporary file because demuxers may seek. Unsupported
audio, alpha, VFR, long or large clips stay on the legacy original playback path.
AheadVideoDecoder is the active render protocol: two future RGBA frames, CFR
normalization and source PTS, with original audio kept on Ren'Py's own channel.
"""
from __future__ import annotations

from fractions import Fraction
import io
import json
import math
import queue
from pathlib import Path
import subprocess
import threading
import time
import uuid

MAX_ENCODED_BYTES = 24 * 1024 * 1024
MAX_FRAMES = 256
MAX_SECONDS = 8.0
MAX_WIDTH, MAX_HEIGHT = 1920, 1088
MAX_WORK_SECONDS = 45.0
MAX_STREAM_SOURCE_BYTES = 64 * 1024 * 1024
MAX_STREAM_SECONDS = 600.0
MAX_SOURCE_EDGE = 8192
MAX_SOURCE_PIXELS = 8192 * 4320


class VideoUnsupported(ValueError):
    def __init__(self, reason, details=None):
        super().__init__(reason)
        self.details = details or {}
        self.diagnostic = json.dumps(self.details, ensure_ascii=False)


class AheadVideoDecoder:
    """One owned decoder with a two-frame future queue; no second NR worker.

    The bridge consumes future RGBA, enhances on its existing carrier and uses
    the returned PTS against the original Ren'Py movie/audio channel. Decoder
    output does not drive the game clock. A slow enhancer fills this queue and
    back-pressures FFmpeg through its pipe instead of accumulating raw frames.
    """
    queue_capacity = 2

    def __init__(self, encoded, runtime_dir, session_dir, register_process,
                 unregister_process=lambda process: None, max_width=1280,
                 max_height=720, start_seconds=0.0, max_frame_rate=30.0,
                 memory_check=lambda reservation: True):
        self.process = None
        self.reader = self.errors = None
        self.source = None
        self.unregister_process = unregister_process
        self.cancel = threading.Event()
        self.finished = threading.Event()
        self.frames = queue.Queue(maxsize=self.queue_capacity)
        self.frame_count = 0
        self.error = None
        self.last_progress = time.monotonic()
        if type(encoded) is not bytes or not 0 < len(encoded) <= MAX_STREAM_SOURCE_BYTES:
            raise VideoUnsupported("video_source_limit")
        if (type(max_width) is not int or type(max_height) is not int
                or not 320 <= max_width <= MAX_WIDTH or not 180 <= max_height <= MAX_HEIGHT
                or type(start_seconds) not in (int, float) or not math.isfinite(start_seconds)
                or not 0 <= start_seconds < MAX_STREAM_SECONDS
                or type(max_frame_rate) not in (int,float) or not math.isfinite(max_frame_rate)
                or not 1 <= max_frame_rate <= 60):
            raise VideoUnsupported("video_request_invalid")
        binaries = Path(runtime_dir) / "bin" / "ffmpeg" / "bin"
        ffmpeg, ffprobe = binaries / "ffmpeg.exe", binaries / "ffprobe.exe"
        if not ffmpeg.is_file() or not ffprobe.is_file():
            raise VideoUnsupported("video_tools_unavailable")
        jobs = Path(session_dir) / "jobs"
        jobs.mkdir(parents=True, exist_ok=True)
        self.source = jobs / ("ahead-video-"+uuid.uuid4().hex+".input")
        try:
            self.source.write_bytes(encoded)
            metadata = _probe(ffprobe, self.source, register_process, self.cancel.is_set,
                              unregister_process=unregister_process)
            streams = metadata.get("streams", [])
            # Audio, subtitles and an attached cover image are not extra movies.
            # Select the default real video (otherwise the first, like Ren'Py),
            # and explicitly map that stream in the decoder below.
            videos = [stream for stream in streams if stream.get("codec_type") == "video"
                      and not stream.get("disposition", {}).get("attached_pic", 0)]
            if not videos:
                raise VideoUnsupported("video_no_video_stream", {"streamTypes":[s.get("codec_type") for s in streams[:16]]})
            stream = next((s for s in videos if s.get("disposition", {}).get("default", 0)), videos[0])
            stream_index = stream.get("index")
            if type(stream_index) is not int or stream_index < 0:
                raise VideoUnsupported("video_stream_layout_unsupported")
            sw, sh = stream.get("width"), stream.get("height")
            if (type(sw) is not int or type(sh) is not int
                    or not 16 <= sw <= MAX_SOURCE_EDGE or not 16 <= sh <= MAX_SOURCE_EDGE
                    or sw * sh > MAX_SOURCE_PIXELS):
                raise VideoUnsupported("video_dimensions_unsupported", {"sourceWidth":sw,"sourceHeight":sh})
            opaque_formats = {"yuv420p", "yuv422p", "yuv444p", "nv12", "yuvj420p", "yuvj422p", "yuvj444p", "rgb24", "bgr24", "gray", "gbrp"}
            opaque_formats.update(base+str(bits)+endian for base in ("yuv420p", "yuv422p", "yuv444p", "gbrp")
                                  for bits in (9,10,12,14,16) for endian in ("le","be"))
            if (stream.get("pix_fmt") not in opaque_formats
                    or str(stream.get("tags", {}).get("alpha_mode", "0")) != "0"):
                raise VideoUnsupported("video_alpha_unsupported")
            try:
                duration = float(metadata["format"]["duration"])
                fps = Fraction(stream.get("r_frame_rate", "0/1"))
                if not 1 <= fps <= 60:
                    fps = Fraction(stream.get("avg_frame_rate", "0/1"))
            except (KeyError, ValueError, TypeError, ZeroDivisionError) as error:
                raise VideoUnsupported("video_timing_unavailable") from error
            if not math.isfinite(duration) or not 0 < duration <= MAX_STREAM_SECONDS or not 1 <= fps <= 60:
                raise VideoUnsupported("video_duration_or_rate_unsupported")
            source_fps = fps
            # Fix the enhancement sample rate at clip admission. The bridge may
            # choose a sustainable lower rate from recent complete-job cost;
            # presentation and original audio continue on the native clock.
            fps = min(fps,Fraction(str(float(max_frame_rate))).limit_denominator(1001))
            if start_seconds >= duration:
                raise VideoUnsupported("video_seek_out_of_range")
            # Seeking starts at the previous normalized frame, never at a future
            # frame. The bridge drops old PTS using the same native movie clock.
            self.start_seconds = math.floor(float(start_seconds)*float(fps))/float(fps)
            ratio = min(1.0, max_width/sw, max_height/sh)
            width, height = int(sw*ratio)//2*2, int(sh*ratio)//2*2
            if min(width, height) < 64:
                raise VideoUnsupported("video_dimensions_unsupported")
            self.width, self.height, self.fps, self.duration = width, height, fps, duration
            self.frame_bytes = width*height*4
            # Decoder reference surfaces are source-sized even when its output
            # is 720p. Admit against free RAM before launching a larger decoder.
            decode_reservation = sw*sh*32 + self.frame_bytes*4 + len(encoded)*2
            if not memory_check(decode_reservation):
                raise VideoUnsupported("memory_pressure", {"sourceWidth":sw,"sourceHeight":sh,"reservedBytes":decode_reservation})
            self.maximum_frames = int(math.ceil((duration-self.start_seconds)*float(fps)))+3
            self.metadata = {"width":width, "height":height, "sourceWidth":sw, "sourceHeight":sh,
                "streamIndex":stream_index, "videoStreams":len(videos),
                "fpsNumerator":fps.numerator, "fpsDenominator":fps.denominator,
                "sourceFpsNumerator":source_fps.numerator, "sourceFpsDenominator":source_fps.denominator,
                "durationSeconds":duration, "startSeconds":self.start_seconds,
                "audio":any(item.get("codec_type") == "audio" for item in streams),
                "queueCapacity":self.queue_capacity, "normalizedTiming":True,
                "reservedRawBytes":self.frame_bytes*(self.queue_capacity+2), "decodeReservation":decode_reservation}
            filters = "scale=%d:%d:flags=bicubic,fps=%s:round=near:start_time=0,setpts=N/(%s*TB)" % (width,height,fps,fps)
            self.process = _launch([str(ffmpeg), "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
                "-ss", format(self.start_seconds,".9f"), "-protocol_whitelist", "file,pipe", "-i", str(self.source),
                "-map", "0:%d" % stream_index, "-an", "-sn", "-dn", "-vf", filters, "-fps_mode", "passthrough",
                "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1"], register_process,
                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            self.errors = _Collector(self.process.stderr, 16*1024)
            self.reader = threading.Thread(target=self._decode, name="dlss5-video-ahead", daemon=True)
            self.reader.start()
        except BaseException:
            self.close()
            raise

    def _decode(self):
        process = self.process
        try:
            while not self.cancel.is_set():
                raw = process.stdout.read(self.frame_bytes)
                if not raw:
                    process.wait(timeout=5)
                    if process.returncode or not self.frame_count:
                        raise VideoUnsupported("video_decode_failed")
                    return
                if len(raw) != self.frame_bytes or self.frame_count >= self.maximum_frames:
                    raise VideoUnsupported("video_frame_count_mismatch")
                item = (self.frame_count, self.start_seconds+self.frame_count/float(self.fps), raw)
                while not self.cancel.is_set():
                    try:
                        self.frames.put(item, timeout=0.1)
                        break
                    except queue.Full:
                        # A full future queue is normal backpressure. It is not
                        # treated as a stalled decoder or an ever-growing buffer.
                        self.last_progress = time.monotonic()
                self.frame_count += 1
                self.last_progress = time.monotonic()
        except (OSError, ValueError, subprocess.TimeoutExpired) as error:
            self.error = str(error) if isinstance(error, VideoUnsupported) else "video_decode_failed"
        finally:
            self.finished.set()

    def next_frame(self):
        try:
            index, pts, raw = self.frames.get_nowait()
            return {"type":"video_frame", "frameIndex":index, "ptsSeconds":pts,
                    "width":self.width, "height":self.height}, raw
        except queue.Empty:
            if self.finished.is_set():
                if self.error:
                    raise VideoUnsupported(self.error)
                return {"type":"video_eof", "frameCount":self.frame_count,
                        "durationSeconds":self.duration}, b""
            if time.monotonic()-self.last_progress > 20:
                self.close()
                raise VideoUnsupported("video_decode_timeout")
            return {"type":"video_pending", "retryAfterMs":10}, b""

    def close(self):
        self.cancel.set()
        if self.process is not None:
            _kill(self.process)
            try: self.process.wait(timeout=5)
            except subprocess.TimeoutExpired: pass
        if self.reader is not None and self.reader is not threading.current_thread():
            self.reader.join(timeout=3)
        if self.errors is not None:
            self.errors.thread.join(timeout=3)
        if self.process is not None:
            for stream in (self.process.stdout,self.process.stderr):
                if stream is not None and not stream.closed:
                    stream.close()
            if self.process.poll() is not None:
                self.unregister_process(self.process)
            self.process = None
        while True:
            try: self.frames.get_nowait()
            except queue.Empty: break
        if self.source is not None:
            try: self.source.unlink(missing_ok=True)
            except OSError: pass
        self.finished.set()


class _Collector:
    def __init__(self, stream, maximum, terminate=None):
        self.stream, self.maximum, self.terminate = stream, maximum, terminate
        self.buffer = io.BytesIO()
        self.exceeded = False
        self.thread = threading.Thread(target=self._read, daemon=True)
        self.thread.start()

    def _read(self):
        try:
            while True:
                chunk = self.stream.read(65536)
                if not chunk:
                    return
                remaining = self.maximum - self.buffer.tell()
                if len(chunk) > remaining:
                    self.exceeded = True
                    if remaining > 0:
                        self.buffer.write(chunk[:remaining])
                    if self.terminate is not None:
                        self.terminate()
                        return
                elif not self.exceeded:
                    self.buffer.write(chunk)
        except (OSError, ValueError):
            return

    def finish(self):
        self.thread.join(timeout=3)
        if self.thread.is_alive() or self.exceeded:
            raise VideoUnsupported("video_output_limit")
        return self.buffer.getvalue()


def _kill(process):
    try:
        if process.poll() is None:
            process.kill()
    except OSError:
        pass


def _launch(arguments, register_process, **kwargs):
    kwargs["creationflags"] = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    process = subprocess.Popen(arguments, **kwargs)
    try:
        register_process(process)
    except BaseException:
        _kill(process)
        process.wait(timeout=5)
        raise
    return process


def _probe(executable, source, register_process, cancelled, frame_details=False, unregister_process=None):
    arguments = [str(executable), "-v", "error", "-protocol_whitelist", "file,pipe",
                 "-i", str(source)]
    if frame_details:
        arguments += ["-select_streams", "v:0", "-read_intervals", "%+#257",
                      "-show_entries", "frame=best_effort_timestamp_time,pkt_duration_time"]
    else:
        arguments += ["-show_entries",
                      "stream=index,codec_type,width,height,pix_fmt,avg_frame_rate,r_frame_rate:stream_tags=alpha_mode:stream_disposition=default,attached_pic:format=duration"]
    arguments += ["-of", "json"]
    process = _launch(arguments, register_process, stdin=subprocess.DEVNULL,
                      stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    output = _Collector(process.stdout, 256 * 1024, lambda: _kill(process))
    errors = _Collector(process.stderr, 16 * 1024)
    try:
        deadline = time.monotonic() + 12
        while process.poll() is None:
            if cancelled() or time.monotonic() >= deadline:
                raise VideoUnsupported("video_cancelled_or_probe_timeout")
            time.sleep(0.02)
        data = output.finish()
        if process.returncode:
            raise VideoUnsupported("video_probe_failed")
        try:
            return json.loads(data)
        except (ValueError, UnicodeError) as exc:
            raise VideoUnsupported("video_probe_invalid") from exc
    finally:
        _kill(process)
        try:
            process.wait(timeout=5)
            output.thread.join(timeout=3)
            errors.thread.join(timeout=3)
            process.stdout.close()
            process.stderr.close()
        finally:
            # Remove the owned Popen handle on every completed open/seek/loop
            # probe, including errors; never unregister a still-live process.
            if unregister_process is not None and process.poll() is not None:
                unregister_process(process)


def _inspect_stream(metadata):
    streams = metadata.get("streams", [])
    if len(streams) != 1 or streams[0].get("codec_type") != "video":
        raise VideoUnsupported("video_requires_single_silent_stream")
    stream = streams[0]
    width, height = stream.get("width"), stream.get("height")
    if (type(width) is not int or type(height) is not int or
            not 64 <= width <= MAX_WIDTH or not 64 <= height <= MAX_HEIGHT or
            width % 2 or height % 2):
        raise VideoUnsupported("video_dimensions_unsupported")
    # These opaque pixel formats have no alpha component. Reject unknown ones.
    if stream.get("pix_fmt") not in ("yuv420p", "yuv422p", "yuv444p", "nv12", "yuvj420p", "yuvj422p", "yuvj444p"):
        raise VideoUnsupported("video_pixel_format_unsupported")
    if str(stream.get("tags", {}).get("alpha_mode", "0")) != "0":
        raise VideoUnsupported("video_alpha_unsupported")
    try:
        duration = float(metadata["format"]["duration"])
        fps = Fraction(stream["avg_frame_rate"])
        nominal = Fraction(stream["r_frame_rate"])
    except (KeyError, ValueError, TypeError, ZeroDivisionError) as exc:
        raise VideoUnsupported("video_timing_unavailable") from exc
    if (not math.isfinite(duration) or not 0 < duration <= MAX_SECONDS or
            not 1 <= fps <= 60 or fps != nominal or duration * float(fps) > MAX_FRAMES + 0.1):
        raise VideoUnsupported("video_duration_or_rate_unsupported")
    return width, height, fps, duration


def _validate_metadata(metadata, timing):
    width, height, fps, duration = _inspect_stream(metadata)
    try:
        timestamps = [float(frame["best_effort_timestamp_time"]) for frame in timing["frames"]]
    except (KeyError, ValueError, TypeError) as exc:
        raise VideoUnsupported("video_timing_unavailable") from exc
    if not 1 <= len(timestamps) <= MAX_FRAMES or any(not math.isfinite(t) for t in timestamps):
        raise VideoUnsupported("video_duration_or_rate_unsupported")
    # Matroska commonly quantizes PTS to 1 ms. Allow only that quantization,
    # not arbitrary VFR or a missing tail concealed by a false duration.
    interval = float(1 / fps)
    if abs(timestamps[0]) > 0.002:
        raise VideoUnsupported("video_nonzero_start")
    for index, timestamp in enumerate(timestamps):
        if abs(timestamp - index * interval) > 0.002:
            raise VideoUnsupported("video_variable_timing")
    if abs(duration - len(timestamps) * interval) > max(0.003, interval * 0.1):
        raise VideoUnsupported("video_incomplete_timing")
    return width, height, fps, len(timestamps), duration


def render_video(encoded, runtime_dir, session_dir, process_frame, register_process, cancelled):
    """Return (complete WebM bytes, timing metadata), or VideoUnsupported.

    process_frame(rgba, width, height, index) returns native-size RGBA.
    cancelled() must include helper shutdown and current plan eligibility.
    """
    if not isinstance(encoded, bytes) or not 0 < len(encoded) <= MAX_ENCODED_BYTES:
        raise VideoUnsupported("video_source_limit")
    binaries = Path(runtime_dir) / "bin" / "ffmpeg" / "bin"
    ffmpeg, ffprobe = binaries / "ffmpeg.exe", binaries / "ffprobe.exe"
    if not ffmpeg.is_file() or not ffprobe.is_file():
        raise VideoUnsupported("video_tools_unavailable")
    jobs = Path(session_dir) / "jobs"
    jobs.mkdir(parents=True, exist_ok=True)
    identifier = "video-" + uuid.uuid4().hex
    source = jobs / (identifier + ".input")
    destination = jobs / (identifier + ".webm")
    decoder = encoder = None
    readers = []
    stopped = threading.Event()
    deadline = time.monotonic() + MAX_WORK_SECONDS

    def abort():
        if stopped.is_set() or cancelled() or time.monotonic() >= deadline:
            return True
        try:
            return destination.exists() and destination.stat().st_size > MAX_ENCODED_BYTES
        except OSError:
            return True

    def watchdog():
        while not stopped.wait(0.05):
            if abort():
                for process in (decoder, encoder):
                    if process is not None:
                        _kill(process)
                return

    monitor = threading.Thread(target=watchdog, daemon=True)
    try:
        source.write_bytes(encoded)
        metadata = _probe(ffprobe, source, register_process, abort)
        # Reject 4K/long/audio inputs before ffprobe decodes frames for PTS checks.
        _inspect_stream(metadata)
        timing = _probe(ffprobe, source, register_process, abort, frame_details=True)
        width, height, fps, expected_frames, duration = _validate_metadata(metadata, timing)
        if abort():
            raise VideoUnsupported("video_cancelled")
        common = [str(ffmpeg), "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1"]
        decoder = _launch(common + ["-protocol_whitelist", "file,pipe", "-i", str(source),
                         "-map", "0:v:0", "-an", "-sn", "-dn", "-fps_mode", "passthrough",
                         "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1"],
                         register_process, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        encoder = _launch(common + ["-f", "rawvideo", "-pixel_format", "rgba", "-video_size", "%dx%d" % (width, height),
                         "-framerate", str(fps), "-i", "pipe:0", "-an", "-map_metadata", "-1",
                         "-c:v", "libvpx-vp9", "-threads", "1", "-deadline", "realtime", "-cpu-used", "8",
                         "-b:v", "0", "-crf", "24", "-pix_fmt", "yuv420p", "-fs", str(MAX_ENCODED_BYTES),
                         "-f", "webm", str(destination)],
                         register_process, stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
        readers = [_Collector(decoder.stderr, 16 * 1024), _Collector(encoder.stderr, 16 * 1024)]
        monitor.start()
        frame_bytes = width * height * 4
        count = 0
        while True:
            if abort():
                raise VideoUnsupported("video_cancelled_or_timeout")
            raw = decoder.stdout.read(frame_bytes)
            if not raw:
                break
            if len(raw) != frame_bytes or count >= expected_frames or count >= MAX_FRAMES:
                raise VideoUnsupported("video_frame_count_mismatch")
            enhanced = process_frame(raw, width, height, count)
            if len(enhanced) != frame_bytes or abort():
                raise VideoUnsupported("video_output_invalid_or_cancelled")
            encoder.stdin.write(enhanced)
            count += 1
        encoder.stdin.close()
        decoder.wait(timeout=5)
        encoder.wait(timeout=max(1, min(10, deadline - time.monotonic())))
        if decoder.returncode or encoder.returncode or count != expected_frames:
            failure = VideoUnsupported("video_encode_failed")
            failure.diagnostic = {"decoderExit": decoder.returncode, "encoderExit": encoder.returncode,
                                  "frames": count, "expected": expected_frames,
                                  "stderr": [reader.buffer.getvalue().decode("utf-8", "replace")[:2048] for reader in readers[:2]]}
            raise failure
        # Seekable output lets the muxer finalize Duration and Cues. A streaming
        # WebM with unknown duration can stall Ren'Py's silent movie clock even
        # though another player decodes it. Check the actual result, then move
        # only its bounded complete bytes into RAM and delete both temporaries.
        output_metadata = _probe(ffprobe, destination, register_process, abort)
        output_timing = _probe(ffprobe, destination, register_process, abort, frame_details=True)
        out_width, out_height, out_fps, out_count, out_duration = _validate_metadata(output_metadata, output_timing)
        if ((out_width, out_height, out_fps, out_count) != (width, height, fps, expected_frames)
                or abs(out_duration-duration) > 0.002):
            raise VideoUnsupported("video_encoded_timing_mismatch")
        with destination.open("rb") as stream:
            blob = stream.read(MAX_ENCODED_BYTES + 1)
        if len(blob) > MAX_ENCODED_BYTES:
            raise VideoUnsupported("video_output_limit")
        if not blob or abort():
            raise VideoUnsupported("video_empty_or_cancelled")
        return blob, {"width": width, "height": height, "frameCount": count,
                      "fpsNumerator": fps.numerator, "fpsDenominator": fps.denominator,
                      "durationSeconds": duration, "encoding": "webm", "audio": False}
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise VideoUnsupported("video_io_or_timeout") from exc
    finally:
        stopped.set()
        for process in (decoder, encoder):
            if process is None:
                continue
            _kill(process)
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                pass
        if monitor.is_alive():
            monitor.join(timeout=3)
        for reader in readers:
            reader.thread.join(timeout=3)
        for process in (decoder, encoder):
            if process is not None:
                for stream in (process.stdin, process.stdout, process.stderr):
                    if stream is not None and not stream.closed:
                        stream.close()
        for temporary in (source, destination):
            try:
                temporary.unlink(missing_ok=True)
            except OSError:
                pass
