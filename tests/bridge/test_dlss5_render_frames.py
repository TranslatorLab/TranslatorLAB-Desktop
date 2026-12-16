"""Continuous frame protocol contracts. CPU-only; no real game, worker or GPU."""
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import socket
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

import numpy as np

SOURCE = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(SOURCE / "tools/dlss5"))
import host
from runtime_adapter import Dlss5Backend, Dlss5Error

WORK = Path(os.environ.get("DLSS5_TEST_WORK", SOURCE.parent / "work/dlss5-engine-20260908/unit"))
WORK.mkdir(parents=True, exist_ok=True)


def frame(sequence=0, width=64, height=64, **changes):
    rgba = bytes((x % 256 for x in range(width * height * 4)))
    header = {"type": "render_frame", "sequence": sequence, "generation": 7, "controlRevision": 0,
              "width": width, "height": height, "bytes": len(rgba), "sourceHash": hashlib.sha256(rgba).hexdigest()}
    header.update(changes)
    return header, rgba


class Gate:
    enabled = True
    def active(self, request): return self.enabled
    def display_ack(self, header): return None


class Backend:
    def __init__(self):
        self.feature_evidence = ["test-only"]
        self.frames_processed = 0
        self.calls = []
        self.after_process = lambda: None
    def clear_temporal_history(self): pass
    def stabilize_frame(self,source,enhanced,*args,**kwargs): return enhanced
    def process_render_frame(self, rgba, width, height, frame):
        self.calls.append((width, height, frame))
        self.frames_processed += 1
        self.after_process()
        return bytes(value ^ (0 if index % 4 == 3 else 1) for index, value in enumerate(rgba))


@contextmanager
def server(backend=None, gate=None, budget=None):
    client, accepted = socket.socketpair()
    client.settimeout(3)
    accepted.settimeout(3)
    stop = threading.Event()
    backend = backend or Backend()
    gate = gate or Gate()
    budget = budget or host.InflightBudget(host.DEFAULT_RENDER_BUDGET)
    events, errors = [], []
    def run():
        try: host.serve_render_frames(accepted, backend, stop, gate, budget)
        except Exception as error: errors.append(error)
        finally: accepted.close()
    with patch.object(host, "emit", lambda event, **fields: events.append({"event": event, **fields})), \
         patch.object(host, "memory_available", return_value=True), \
         patch.object(host, "prepare_asset", side_effect=AssertionError("Asset work must not run in frame mode")):
        worker = threading.Thread(target=run, daemon=True)
        worker.start()
        try:
            yield client, backend, gate, budget, events, errors
        finally:
            stop.set()
            try: host.send_message(client, {"type": "stop"})
            except OSError: pass
            client.close()
            worker.join(3)
            accepted.close()
            if worker.is_alive(): raise AssertionError("Frame service did not stop")


def receive(connection):
    header = host.read_header(connection)
    return header, host.read_exact(connection, header.get("bytes", 0))


def ping(connection):
    host.send_message(connection, {"type": "ping"})
    assert host.read_header(connection)["type"] == "pong"


class RenderFrameValidationTests(unittest.TestCase):
    def test_identity_has_strict_monotonic_sequence_and_typed_fields(self):
        original, _ = frame()
        self.assertEqual(host.validate_render_request(original, -1)["sequence"], 0)
        for key, value in (("sequence", True), ("generation", True), ("controlRevision", True),
                           ("width", True), ("height", 63), ("width", 3841), ("height", 2161),
                           ("bytes", True), ("bytes", 17), ("sourceHash", "x"*64), ("sourceHash", "0"*63),
                           ("sourceHash", 123), ("type", "asset")):
            with self.subTest(key=key, value=value), self.assertRaises(Dlss5Error):
                host.validate_render_request(dict(original, **{key: value}), -1)
        with self.assertRaises(Dlss5Error): host.validate_render_request(original, 0)

    def test_4k_budget_is_bounded_and_not_rejected_by_legacy_asset_budget(self):
        required = host.render_reservation(3840, 2160)
        self.assertGreater(required, host.DEFAULT_INFLIGHT_BUDGET)
        self.assertLess(required, host.DEFAULT_RENDER_BUDGET)
        budget = host.InflightBudget(host.DEFAULT_RENDER_BUDGET)
        self.assertTrue(budget.reserve(required))
        self.assertFalse(budget.reserve(required))
        budget.release(required)
        self.assertEqual(budget.used, 0)

    def test_plot_pause_and_generation_do_not_pause_the_render_pipeline(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            path = Path(directory) / "buffer-plan.json"
            gate = host.RenderControlGate(directory)
            query, _ = frame()
            def publish(**values):
                temporary = path.with_suffix(".tmp")
                temporary.write_text(json.dumps(values), encoding="utf-8")
                temporary.replace(path)
            publish(protocolVersion=2, revision=1, displayPaused=False, controlRevision=0,
                    paused=True, generation=9999, media=[])
            self.assertTrue(gate.active(query))
            # The frame gate does not even require plot generation/media fields.
            publish(protocolVersion=2, revision=2, displayPaused=False, controlRevision=0)
            self.assertTrue(gate.active(query))
            publish(protocolVersion=2, revision=3, displayPaused=True, controlRevision=1)
            self.assertFalse(gate.active(query))
            publish(protocolVersion=2, revision=4, displayPaused=False, controlRevision=2)
            self.assertFalse(gate.active(query))
            self.assertTrue(gate.active(dict(query, controlRevision=2)))

    def test_frame_control_ack_is_bound_to_explicit_control_only(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            path = Path(directory) / "buffer-plan.json"
            path.write_text(json.dumps({"protocolVersion": 2, "revision": 1,
                "controlRevision": 8, "displayPaused": True}), encoding="utf-8")
            gate = host.RenderControlGate(directory)
            ack = {"controlRevision": 8, "displayPaused": True, "applied": True, "scope": "frame"}
            self.assertEqual(gate.display_ack(ack), ack)
            self.assertIsNone(gate.display_ack(dict(ack, controlRevision=7)))
            self.assertIsNone(gate.display_ack(dict(ack, displayPaused=False)))


class RenderFrameServiceTests(unittest.TestCase):
    def test_exact_result_not_source_and_only_verified_matching_ack_is_presented(self):
        with server() as (connection, backend, gate, budget, events, errors):
            request, source = frame()
            host.send_message(connection, request, source)
            reply, output = receive(connection)
            self.assertEqual(reply["type"], "render_frame")
            self.assertNotEqual(output, source)
            self.assertEqual(output[3::4], source[3::4])
            self.assertEqual(len(output), len(source))
            self.assertTrue(reply["feature18Verified"])
            for key in ("sequence", "generation", "controlRevision", "sourceHash", "width", "height"):
                self.assertEqual(reply[key], request[key])
            self.assertFalse(any(item["event"] == "presented" for item in events))
            ack = {"type": "presented", **host.render_identity(request)}
            host.send_message(connection, dict(ack, sourceHash="0"*64))
            host.send_message(connection, dict(ack, generation=8))
            host.send_message(connection, dict(ack, sequence=True))
            ping(connection)
            self.assertFalse(any(item["event"] == "presented" for item in events))
            host.send_message(connection, ack)
            host.send_message(connection, ack)
            ping(connection)
            self.assertEqual(len([item for item in events if item["event"] == "presented"]), 1)
            self.assertEqual(budget.used, 0)
            self.assertFalse(errors)

    def test_expired_ack_cannot_certify_new_frame_and_ledger_is_bounded(self):
        with server() as (connection, backend, gate, budget, events, errors):
            for sequence in range(host.MAX_PRESENTATION_IDENTITIES + 2):
                request, source = frame(sequence)
                host.send_message(connection, request, source)
                receive(connection)
            old, _ = frame(0)
            host.send_message(connection, {"type": "presented", **host.render_identity(old)})
            ping(connection)
            self.assertFalse(any(item["event"] == "presented" for item in events))
            host.send_message(connection, {"type": "presented", **host.render_identity(request)})
            ping(connection)
            self.assertEqual([item["sequence"] for item in events if item["event"] == "presented"], [request["sequence"]])
            self.assertEqual(budget.peak, host.render_reservation(64, 64))
            self.assertEqual(budget.used, 0)

    def test_prior_verified_result_can_be_drawn_after_next_result_arrives(self):
        with server() as (connection, backend, gate, budget, events, errors):
            old, source = frame()
            host.send_message(connection, old, source)
            receive(connection)
            newer, source = frame(1)
            host.send_message(connection, newer, source)
            receive(connection)
            host.send_message(connection, {"type": "presented", **host.render_identity(old)})
            host.send_message(connection, {"type": "presented", **host.render_identity(old)})
            ping(connection)
            self.assertEqual([item["sequence"] for item in events if item["event"] == "presented"], [0])
            gate.enabled = False
            host.send_message(connection, {"type": "presented", **host.render_identity(newer)})
            ping(connection)
            self.assertEqual([item["sequence"] for item in events if item["event"] == "presented"], [0])

    def test_user_control_cancels_before_gpu_and_resume_is_a_fresh_frame(self):
        gate = Gate(); gate.enabled = False
        with server(gate=gate) as (connection, backend, _, budget, events, errors):
            request, source = frame()
            host.send_message(connection, request, source)
            reply, output = receive(connection)
            self.assertEqual(reply["reason"], "cancelled")
            self.assertEqual(output, b"")
            self.assertFalse(backend.calls)
            gate.enabled = True
            request, source = frame(1)
            host.send_message(connection, request, source)
            reply, output = receive(connection)
            self.assertEqual(reply["type"], "render_frame")
            self.assertFalse(any(item["event"] == "failed" for item in events))

    def test_control_change_during_processing_drops_result_without_claiming_success(self):
        gate = Gate()
        backend = Backend(); backend.after_process = lambda: setattr(gate, "enabled", False)
        with server(backend=backend, gate=gate) as (connection, _, _, budget, events, errors):
            request, source = frame()
            host.send_message(connection, request, source)
            reply, output = receive(connection)
            self.assertEqual(reply["reason"], "cancelled")
            self.assertFalse(output)
            ping(connection)
            self.assertFalse(any(item["event"] in ("frame", "presented", "failed") for item in events))
            self.assertEqual(budget.used, 0)

    def test_source_hash_mismatch_fails_without_gpu_or_source_fallback(self):
        with server() as (connection, backend, _, budget, events, errors):
            request, source = frame(sourceHash="0"*64)
            host.send_message(connection, request, source)
            reply, output = receive(connection)
            self.assertEqual(reply["reason"], "frame_source_mismatch")
            self.assertFalse(output)
            self.assertFalse(backend.calls)

    def test_unverified_backend_output_is_never_returned_as_a_render_frame(self):
        backend = Backend(); backend.feature_evidence = []
        with server(backend=backend) as (connection, _, _, budget, events, errors):
            request, source = frame()
            host.send_message(connection, request, source)
            reply, output = receive(connection)
            self.assertEqual(reply["reason"], "nr_unverified")
            self.assertFalse(output)

    def test_short_or_long_backend_response_is_rejected_without_any_frame_bytes(self):
        for delta in (-1, 1):
            with self.subTest(delta=delta):
                backend = Backend()
                backend.frames_processed = 1
                backend.process_render_frame = lambda rgba, *args, **kwargs: rgba[:-1] if delta < 0 else rgba + b"x"
                with server(backend=backend) as (connection, _, _, budget, events, errors):
                    request, source = frame()
                    host.send_message(connection, request, source)
                    reply, output = receive(connection)
                    self.assertEqual(reply["type"], "error")
                    self.assertEqual(reply["bytes"], 0)
                    self.assertEqual(reply["reason"], "nr_unverified")
                    self.assertFalse(output)
                    self.assertEqual(connection.recv(1), b"")
                    self.assertEqual([item["event"] for item in events], ["failed"])
                    self.assertEqual(budget.used, 0)

    def test_rapid_controls_during_old_response_drain_only_allow_latest_frame_and_ack(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            path = Path(directory) / "buffer-plan.json"
            gate = host.RenderControlGate(directory)
            def publish(revision, paused):
                temporary = path.with_suffix(".tmp")
                temporary.write_text(json.dumps({"protocolVersion": 2, "revision": revision + 1,
                    "controlRevision": revision, "displayPaused": paused}), encoding="utf-8")
                temporary.replace(path)
            publish(0, False)
            backend = Backend()
            entered, release = threading.Event(), threading.Event()
            def hold():
                entered.set()
                if not release.wait(2): raise AssertionError("Test processing was not released")
            backend.after_process = hold
            with server(backend=backend, gate=gate) as (connection, _, _, budget, events, errors):
                old, source = frame()
                host.send_message(connection, old, source)
                self.assertTrue(entered.wait(2))
                # Final explicit state is enabled, but the old request's revision
                # must still invalidate its output even if no paused frame drew.
                for revision in range(1, 7): publish(revision, revision % 2 == 1)
                release.set()
                reply, output = receive(connection)
                self.assertEqual(reply["reason"], "cancelled")
                self.assertFalse(output)
                host.send_message(connection, {"type": "presented", **host.render_identity(old)})
                for revision in range(1, 7):
                    host.send_message(connection, {"type": "display_state", "controlRevision": revision,
                        "displayPaused": revision % 2 == 1, "applied": True, "scope": "frame"})
                ping(connection)
                self.assertEqual([(item["event"], item.get("controlRevision")) for item in events],
                                 [("display_state", 6)])
                fresh, source = frame(1, generation=99, controlRevision=6)
                host.send_message(connection, fresh, source)
                reply, output = receive(connection)
                self.assertEqual(reply["type"], "render_frame")
                self.assertEqual(len(output), len(source))
                host.send_message(connection, {"type": "presented", **host.render_identity(old)})
                host.send_message(connection, {"type": "presented", **host.render_identity(fresh)})
                ping(connection)
                self.assertEqual([item["sequence"] for item in events if item["event"] == "presented"], [1])
                self.assertFalse(any(item["event"] == "failed" for item in events))
                self.assertFalse(errors)
                self.assertEqual(budget.used, 0)

    def test_budget_failure_returns_no_original_image(self):
        with server(budget=host.InflightBudget(1)) as (connection, backend, _, budget, events, errors):
            request, source = frame()
            host.send_message(connection, request, source)
            reply, output = receive(connection)
            self.assertEqual(reply["reason"], "frame_budget")
            self.assertFalse(output)
            self.assertFalse(backend.calls)
            self.assertEqual(budget.used, 0)

    def test_memory_pressure_fails_before_backend_without_claiming_original_is_enhanced(self):
        with server() as (connection, backend, _, budget, events, errors):
            with patch.object(host, "memory_available", return_value=False):
                request, source = frame()
                host.send_message(connection, request, source)
                reply, output = receive(connection)
            self.assertEqual(reply["reason"], "memory_pressure")
            self.assertFalse(output)
            self.assertFalse(backend.calls)
            self.assertEqual(budget.used, 0)

    def test_bridge_capture_failure_is_explicit_and_never_becomes_a_render_success(self):
        with server() as (connection, backend, _, budget, events, errors):
            host.send_message(connection, {"type": "render_failed", "reason": "frame_capture_failed", "bytes": 0})
            self.assertEqual(connection.recv(1), b"")
            self.assertEqual(events, [{"event": "failed", "reason": "frame_capture_failed",
                                      "message": "游戏连续增强绘制入口发生错误。", "gameNotifications": False}])
            self.assertFalse(backend.calls)

    def test_ping_and_pause_ack_do_not_fake_processed_or_presented_frames(self):
        class Control(Gate):
            def display_ack(self, header):
                return {"controlRevision": 1, "displayPaused": True, "applied": True, "scope": "frame"}
        with server(gate=Control()) as (connection, backend, _, budget, events, errors):
            for _ in range(3): ping(connection)
            host.send_message(connection, {"type": "display_state"})
            ping(connection)
            self.assertEqual([item["event"] for item in events], ["display_state"])
            self.assertFalse(backend.calls)

    def test_watchdog_marks_timeout_and_terminates_only_backend_owned_worker(self):
        class Controller:
            def __init__(self): self.cancel = threading.Event(); self.terminated = 0
            def terminate_processes(self): self.terminated += 1
        backend = Backend(); backend.controller = Controller()
        def blocked(*args, **kwargs):
            backend.controller.cancel.wait(1)
            raise RuntimeError("owned worker stopped")
        backend.process_render_frame = blocked
        request, source = frame()
        with patch.object(host, "RENDER_DEADLINE_SECONDS", 0.01):
            with self.assertRaises(Dlss5Error) as caught:
                host.process_render_with_deadline(backend, source, request)
        self.assertEqual(caught.exception.reason_code, "frame_timeout")
        self.assertEqual(backend.controller.terminated, 1)


class RenderFrameBackendTests(unittest.TestCase):
    def backend(self):
        instance = object.__new__(Dlss5Backend)
        instance.np = np
        instance.calls = []
        instance.process = lambda data, width, height, **args: (instance.calls.append((width, height)) or data)
        return instance

    def test_odd_frame_padding_and_crop_preserve_every_source_pixel_without_resizing(self):
        instance = self.backend()
        _, rgba = frame(width=93, height=67)
        self.assertEqual(instance.process_render_frame(rgba, 93, 67), rgba)
        self.assertEqual(instance.calls, [(94, 68)])

    def test_matching_even_dimensions_do_not_route_through_asset_canvas(self):
        instance = self.backend()
        instance._canvas_dimensions = (1920, 1088)
        _, rgba = frame(width=128, height=72)
        instance.process_render_frame(rgba, 128, 72)
        instance.process_render_frame(rgba, 128, 72)
        self.assertEqual(instance.calls, [(128, 72), (128, 72)])

    def test_frame_size_limit_rejects_without_native_work(self):
        instance = self.backend()
        for width, height in ((3841, 64), (64, 2161), (1, 1)):
            with self.assertRaises(Dlss5Error): instance.process_render_frame(b"", width, height)
        self.assertFalse(instance.calls)


if __name__ == "__main__":
    unittest.main()
