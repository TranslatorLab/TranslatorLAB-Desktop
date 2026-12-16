"""Failure-injection tests, no real runtime, GPU, game or user profile."""
import json
import os
from pathlib import Path
import sys
import tempfile
import threading
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools/dlss5"))
import host
from runtime_adapter import Dlss5Backend, Dlss5Error, SessionDiagnostics, recording_controller_class
from test_dlss5_render_frames import server, frame, receive, Backend

WORK = Path(os.environ.get("DLSS5_TEST_WORK", Path(__file__).resolve().parents[3] / "work/dlss5-stability-20260908/diagnostics/python-tests"))
WORK.mkdir(parents=True, exist_ok=True)


class DiagnosticsTests(unittest.TestCase):
    def test_bridge_native_error_is_local_bounded_redacted_and_not_sent_to_ui(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            secret = "test-private-bridge-credential"
            log = SessionDiagnostics(directory, secrets=(secret,))
            message = {"type":"render_failed", "reason":"frame_upload_failed", "bytes":0,
                "diagnosticStage":"gpu_copy", "diagnosticDetail":"RuntimeError: copy failed " + secret + "\n" + "x "*1000,
                "gpuNativeState":-1, "gpuNativeError":"driver error 0x1234"}
            with patch.object(host,"DIAGNOSTICS",log):
                with server() as (connection, _, _, _, events, errors):
                    host.send_message(connection,message)
                    # The service exits after an explicit bridge failure.
                    self.assertEqual(connection.recv(1),b"")
                    self.assertFalse(errors)
                records=[json.loads(line) for line in log.path.read_text(encoding="utf-8").splitlines()]
            failure=next(item for item in records if item["kind"]=="bridge_failure")
            self.assertEqual(failure["stage"],"gpu_copy")
            self.assertIn("driver error 0x1234",failure["diagnostic"])
            self.assertIn("gpuNativeState=-1",failure["diagnostic"])
            self.assertNotIn(secret,json.dumps(failure))
            self.assertLess(len(failure["diagnostic"]),1700)
            self.assertNotIn("driver error",json.dumps(events))
            self.assertEqual(events[0]["reason"],"frame_upload_failed")

    def test_optional_bridge_diagnostics_with_wrong_types_do_not_break_failure_reporting(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            log=SessionDiagnostics(directory)
            with patch.object(host,"DIAGNOSTICS",log):
                host.record_bridge_failure({"diagnosticStage":{"bad":True}, "diagnosticDetail":b"pixels",
                    "gpuNativeError":["not text"], "gpuNativeState":True},"frame_upload_failed")
            record=json.loads(log.path.read_text(encoding="utf-8"))
            self.assertEqual(record["stage"],"bridge_render_failure")
            self.assertEqual(record["diagnostic"],"")

    def test_native_exception_chain_diagnostic_and_last_frame_survive_without_pixels_or_token(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            secret = "private-session-token-123456789"
            log = SessionDiagnostics(directory, secrets=(secret,))
            log.stage("native_process", {"sequence": 426, "generation": 5, "controlRevision": 0, "width": 1920, "height": 1080})
            try:
                try: raise OSError(5, "underlying native pipe failed")
                except OSError as cause:
                    raise Dlss5Error("nr_processing_failed", "native wrapper", "NGX 0x12345678 " + secret) from cause
            except Dlss5Error as error:
                log.record("failure", error.reason_code, error, rgba=b"secret pixels")
            text = log.path.read_text(encoding="utf-8")
            record = json.loads(text)
            self.assertEqual(record["lastSequence"], 426)
            self.assertEqual(record["stage"], "native_process")
            self.assertIn("NGX 0x12345678", record["diagnostic"])
            self.assertIn("underlying native pipe failed", record["traceback"])
            self.assertNotIn(secret, text)
            self.assertNotIn("secret pixels", text)

    def test_rotation_keeps_two_bounded_valid_files_and_latest_failure(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            log = SessionDiagnostics(directory, max_bytes=1024)
            for sequence in range(100):
                log.stage("native_process", {"sequence": sequence})
                log.record("failure", "nr_processing_failed", RuntimeError("short diagnostic"))
            files = list(log.path.parent.iterdir())
            self.assertEqual(len(files), 2)
            self.assertTrue(all(file.stat().st_size <= 1024 for file in files))
            records = [json.loads(line) for line in log.path.read_text(encoding="utf-8").splitlines()]
            self.assertEqual(records[-1]["lastSequence"], 99)

    def test_log_directory_failure_is_nonfatal(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            Path(directory, "logs").write_text("blocks log directory", encoding="utf-8")
            log = SessionDiagnostics(directory)
            log.record("failure", "nr_processing_failed", RuntimeError("details"))
            self.assertEqual(log.write_failures, 1)

    def test_local_native_io_is_not_misclassified_as_a_socket_disconnect(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            log = SessionDiagnostics(directory)
            backend = Backend()
            def fail(*args, **kwargs): raise PermissionError(13, "native file denied")
            backend.process_render_frame = fail
            with patch.object(host, "DIAGNOSTICS", log):
                with server(backend=backend) as (connection, _, _, budget, events, errors):
                    request, source = frame(427)
                    host.send_message(connection, request, source)
                    answer, output = receive(connection)
                    self.assertEqual(answer["reason"], "runtime_io_failed")
                    self.assertEqual(output, b"")
                    self.assertFalse(errors)
            record = json.loads(log.path.read_text(encoding="utf-8").splitlines()[0])
            self.assertEqual(record["lastSequence"], 427)
            self.assertEqual(record["stage"], "native_process")
            self.assertEqual(record["errno"], 13)

    def test_socket_error_preserves_its_cause_and_connection_classification(self):
        def receive_error(*args): raise OSError(10054, "connection reset")
        connection = SimpleNamespace(recv_into=receive_error)
        with self.assertRaises(host.BridgeConnectionError) as caught: host.read_exact(connection, 4)
        self.assertEqual(host.failure_reason(caught.exception), "bridge_disconnected")
        self.assertEqual(caught.exception.__cause__.errno, 10054)

    def test_periodic_evidence_write_failure_does_not_discard_a_successful_native_frame(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            Path(directory, "logs").write_text("blocks log directory", encoding="utf-8")
            backend = object.__new__(Dlss5Backend)
            backend.closed = False
            backend.np = np
            backend._dimensions = (64, 64)
            backend._motion = np.zeros((64,64,2), dtype=np.float16)
            backend._native_frame = 59
            backend.frames_processed = 59
            backend.feature_evidence = ["existing session proof"]
            backend.session_dir = Path(directory)
            backend.diagnostics = SessionDiagnostics(directory)
            backend.session = SimpleNamespace(process=lambda **args: (args["rgba"].copy(), None), worker_logs=[], worker=SimpleNamespace(pid=123))
            _, rgba = frame()
            self.assertEqual(backend.process(rgba, 64, 64), rgba)
            self.assertEqual(backend.frames_processed, 60)
            self.assertEqual(backend.diagnostics.write_failures, 1)

    def test_manifest_only_changes_when_process_identity_changes(self):
        class Base:
            def __init__(self): self._lock = threading.Lock(); self._processes = []
            def register(self, process): self._processes.append(process)
            def unregister(self, process): self._processes.remove(process)
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            controller = recording_controller_class(Base, directory)()
            process = SimpleNamespace(pid=123, poll=lambda: None)
            original = Path.replace
            with patch.object(Path, "replace", autospec=True, side_effect=original) as replace:
                controller.register(process)
                for _ in range(100): controller.prune()
                self.assertEqual(replace.call_count, 1)
                controller.unregister(process)
                self.assertEqual(replace.call_count, 2)
            self.assertEqual(json.loads(Path(directory, "owned-processes.json").read_text())["workerPids"], [])

    def test_manifest_io_failure_is_nonfatal_and_retries_are_throttled(self):
        class Base:
            def __init__(self): self._lock = threading.Lock(); self._processes = []
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            log = SessionDiagnostics(directory)
            controller = recording_controller_class(Base, directory, log)()
            with patch.object(Path, "replace", side_effect=PermissionError("injected sharing failure")) as replace:
                for _ in range(100): controller.prune()
                self.assertEqual(replace.call_count, 1)
            self.assertIn("ownership_manifest_write_failed", log.path.read_text(encoding="utf-8"))

    def test_process_poll_diagnostic_failure_does_not_end_rendering(self):
        def broken_poll(): raise OSError(6, "injected unavailable process handle")
        class Base:
            def __init__(self):
                self._lock = threading.Lock()
                self._processes = [SimpleNamespace(pid=123, poll=broken_poll)]
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            log = SessionDiagnostics(directory)
            controller = recording_controller_class(Base, directory, log)()
            controller.prune()
            self.assertIn("injected unavailable process handle", log.path.read_text(encoding="utf-8"))

    def test_primary_native_failure_is_not_replaced_when_evidence_log_write_also_fails(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            Path(directory, "logs").write_text("blocks log directory", encoding="utf-8")
            backend = object.__new__(Dlss5Backend)
            backend.closed = False
            backend.np = np
            backend._dimensions = (64, 64)
            backend._motion = np.zeros((64,64,2), dtype=np.float16)
            backend._native_frame = 426
            backend.frames_processed = 426
            backend.feature_evidence = ["proof"]
            backend.session_dir = Path(directory)
            backend.diagnostics = SessionDiagnostics(directory)
            def native_failure(**kwargs): raise RuntimeError("NGX result 0xDEADBEEF")
            backend.session = SimpleNamespace(process=native_failure, worker_logs=[], worker=SimpleNamespace(pid=123))
            _, rgba = frame()
            with self.assertRaises(Dlss5Error) as caught: backend.process(rgba, 64, 64)
            self.assertEqual(caught.exception.reason_code, "nr_processing_failed")
            self.assertIn("0xDEADBEEF", caught.exception.diagnostic)


if __name__ == "__main__": unittest.main()
