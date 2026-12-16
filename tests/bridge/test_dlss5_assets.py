"""CPU-only bounded media protocol/decoder tests; no runtime or game is opened."""
from contextlib import contextmanager
import io
import json
import os
from pathlib import Path
import socket
import struct
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch

import cv2
import numpy as np
from PIL import Image

SOURCE = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(SOURCE / "tools/dlss5"))
import host
from runtime_adapter import Dlss5Backend, Dlss5Error, image_dimensions, recording_controller_class

WORK = Path(os.environ.get("DLSS5_TEST_WORK", SOURCE.parent / "work/dlss5-buffer-20260908/unit"))
WORK.mkdir(parents=True, exist_ok=True)


def encoded_image(format="PNG", width=93, height=67):
    values = np.zeros((height, width, 4), dtype=np.uint8)
    values[..., 0] = 80; values[..., 1] = 140; values[..., 2] = 200
    values[..., 3] = np.arange(width, dtype=np.uint8)[None, :]
    image = Image.fromarray(values)
    if format == "JPEG": image = image.convert("RGB")
    target = io.BytesIO()
    image.save(target, format=format, lossless=True)
    return target.getvalue(), values


def request(index=0, **updates):
    value = {"type": "asset", "requestId": index, "generation": 2, "assetKey": "image:images/a.webp",
             "path": "images/a.webp", "kind": "image", "bytes": 1,
             "canvasWidth": 64, "canvasHeight": 64}
    value.update(updates)
    return value


class HeaderTests(unittest.TestCase):
    def test_supported_headers_odd_dimensions(self):
        for format in ("PNG", "WEBP", "JPEG"):
            with self.subTest(format=format):
                data, _ = encoded_image(format)
                self.assertEqual(image_dimensions(data)[:2], (93, 67))

    def test_reject_oversize_compressed_before_decoder(self):
        with self.assertRaises(Dlss5Error): image_dimensions(b"x"*(host.MAX_ENCODED_ASSET+1))

    def test_reject_unknown_and_truncated(self):
        for data in (b"", b"GIF89a", b"\xff\xd8", b"\x89PNG\r\n\x1a\n"):
            with self.subTest(data=data), self.assertRaises(Dlss5Error): image_dimensions(data)

    def test_reject_animated_webp(self):
        output = io.BytesIO()
        Image.new("RGB", (64,64), "red").save(output, format="WEBP", save_all=True,
            append_images=[Image.new("RGB", (64,64), "blue")], duration=100, loop=0)
        with self.assertRaises(Dlss5Error): image_dimensions(output.getvalue())

    def test_reject_animated_png(self):
        output = io.BytesIO()
        Image.new("RGBA", (64,64), "red").save(output, format="PNG", save_all=True,
            append_images=[Image.new("RGBA", (64,64), "blue")], duration=100, loop=0)
        with self.assertRaises(Dlss5Error): image_dimensions(output.getvalue())

    def test_reject_webp_length_mismatch(self):
        data, _ = encoded_image("WEBP")
        with self.assertRaises(Dlss5Error): image_dimensions(data+b"extra")


class AdapterTests(unittest.TestCase):
    def backend(self):
        instance = object.__new__(Dlss5Backend)
        instance.np = np
        instance._canvas_dimensions = (128, 80)
        instance.calls = []
        def process(data, width, height, **kwargs):
            instance.calls.append((width,height,kwargs))
            return data
        instance.process = process
        return instance

    def test_padding_crops_exact_rgba_and_alpha(self):
        data, source = encoded_image()
        instance = self.backend()
        output, metadata = instance.process_asset(data)
        self.assertEqual((metadata["width"],metadata["height"]), (93,67))
        self.assertEqual(output, source.tobytes())
        self.assertEqual(instance.calls[0][:2], (128,80))

    def test_smaller_and_canvas_images_never_change_worker_dimensions(self):
        instance = self.backend()
        for width,height in ((1,1),(93,67),(128,80)):
            self.assertEqual(len(instance.process_asset_rgba(bytes(width*height*4),width,height)),width*height*4)
        self.assertTrue(all(call[:2] == (128,80) for call in instance.calls))

    def test_oversize_header_rejected_before_native_decode(self):
        data, _ = encoded_image(width=129)
        with patch.object(cv2,"imdecode",side_effect=AssertionError("decoder must not run")):
            with self.assertRaisesRegex(Dlss5Error,"画布"): self.backend().process_asset(data)

    def test_plan_cancellation_before_decode_and_after_processing(self):
        data, _ = encoded_image()
        instance = self.backend()
        with patch.object(cv2,"imdecode",side_effect=AssertionError("decoder must not run")):
            with self.assertRaises(Dlss5Error): instance.process_asset(data,cancelled=lambda: True)
        calls = iter((False,False,True))
        with self.assertRaises(Dlss5Error): instance.process_asset(data,cancelled=lambda: next(calls))
        self.assertEqual(len(instance.calls),1)

    def test_warmup_is_real_process_but_not_game_count(self):
        instance = self.backend(); instance._canvas_dimensions = None
        instance.warmup(128,80); instance.warmup(128,80)
        self.assertEqual(len(instance.calls),1)
        self.assertFalse(instance.calls[0][2]["count_frame"])
        with self.assertRaises(Dlss5Error): instance.warmup(64,64)


class PlanBudgetTests(unittest.TestCase):
    def test_controller_discards_exited_processes_and_pid_reuse(self):
        class Base:
            def __init__(self):self._lock=threading.Lock();self._processes=[]
            def register(self,process):
                with self._lock:self._processes.append(process)
            def unregister(self,process):
                with self._lock:
                    if process in self._processes:self._processes.remove(process)
        class Process:
            def __init__(self,pid):self.pid=pid;self.returncode=None
            def poll(self):return self.returncode
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            controller=recording_controller_class(Base,directory)()
            previous=None
            for index in range(1000):
                if previous:previous.returncode=0
                previous=Process(100+(index%10));controller.register(previous)
                self.assertEqual(len(controller._processes),1)
            manifest=Path(directory)/"owned-processes.json"
            self.assertLess(manifest.stat().st_size,256)
            self.assertEqual(json.loads(manifest.read_text())["workerPids"],[previous.pid])
            controller.unregister(previous)
            self.assertEqual(json.loads(manifest.read_text())["workerPids"],[])

    def test_budget_reserves_peak_before_body_and_releases(self):
        needed = host.required_reservation(24*1024*1024,1920,1088,"video")
        self.assertLessEqual(needed,host.DEFAULT_INFLIGHT_BUDGET)
        budget = host.InflightBudget(needed)
        self.assertTrue(budget.reserve(needed)); self.assertFalse(budget.reserve(1))
        budget.release(needed); self.assertEqual(budget.used,0); self.assertEqual(budget.peak,needed)
        with self.assertRaises(ValueError): budget.release(1)

    def test_plan_missing_paused_changed_and_stale_revision(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            gate = host.BufferPlanGate(directory); query=request()
            self.assertFalse(gate.active(query))
            plan = {"protocolVersion":2,"revision":1,"generation":2,"paused":False,
                    "media":[{"assetKey":query["assetKey"],"kind":"image","path":query["path"]}]}
            def write():
                temporary=Path(directory)/"new.json";temporary.write_text(json.dumps(plan),encoding="utf-8")
                temporary.replace(gate.path)
            write();self.assertTrue(gate.active(query))
            plan["revision"]=2;plan["paused"]=True;write();self.assertFalse(gate.active(query))
            plan["revision"]=3;plan["paused"]=False;plan["generation"]=3;write();self.assertFalse(gate.active(query))
            plan["revision"]=1;plan["generation"]=2;write();self.assertFalse(gate.active(query))

    def test_plan_does_not_accept_other_asset_or_path(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            gate=host.BufferPlanGate(directory)
            gate.path.write_text(json.dumps({"protocolVersion":2,"revision":1,"generation":2,"paused":False,
                 "media":[{"assetKey":"image:images/other.webp","kind":"image","path":"images/a.webp"}]}),encoding="utf-8")
            self.assertFalse(gate.active(request()))

    def test_request_rejects_invalid_id_path_canvas_and_old_frame_mode(self):
        for update in ({"requestId":False},{"requestId":0},{"path":"../outside"},{"bytes":host.MAX_ENCODED_ASSET+1},
                       {"canvasHeight":1080},{"type":"frame"},{"generation":-1},{"type":"video","kind":"image"}):
            with self.subTest(update=update), self.assertRaises(ValueError):
                host.validate_asset_request(request(1,**update),0,(64,64))

    def test_duplicate_header_fields_rejected(self):
        left,right=socket.socketpair()
        try:
            body=b'{"type":"asset","type":"frame"}'
            right.sendall(struct.pack("<I",len(body))+body)
            with self.assertRaises(ValueError):host.read_header(left)
        finally:left.close();right.close()


class FakeBackend:
    feature_evidence = ["synthetic CPU test"]
    def __init__(self):self.frames_processed=0
    def process_asset(self, data, cancelled):
        if data == b"bad": raise Dlss5Error("image_decode","Synthetic bad image")
        self.frames_processed+=1
        return bytes((1,2,3,255)),{"width":1,"height":1,"encoding":"rgba"}


class FixedGate:
    def __init__(self, active=True):self.accept=active
    def active(self, request):return self.accept


@contextmanager
def serving(budget_limit=host.DEFAULT_INFLIGHT_BUDGET,gate=None):
    server,client=socket.socketpair();server.settimeout(2);client.settimeout(2)
    backend=FakeBackend();stop=threading.Event();budget=host.InflightBudget(budget_limit);events=[];errors=[]
    def run():
        try:host.serve_assets(server,backend,stop,gate or FixedGate(),budget,(64,64))
        except Exception as error:errors.append(error)
    with patch.object(host,"emit",side_effect=lambda event,**values:events.append((event,values))), patch.object(host,"memory_available",return_value=True):
        thread=threading.Thread(target=run);thread.start()
        try:yield client,backend,budget,events
        finally:
            host.send_message(client,{"type":"stop"})
            thread.join(3);server.close();client.close()
    if thread.is_alive():raise AssertionError("Host thread did not stop")
    if errors:raise errors[0]


class HostFlowTests(unittest.TestCase):
    def test_unsupported_renderer_reports_without_waiting_for_assets(self):
        with serving() as (connection,backend,budget,events):
            host.send_message(connection,{"type":"unsupported"})
            deadline=__import__('time').monotonic()+1
            while not events and __import__('time').monotonic()<deadline:
                __import__('time').sleep(.001)
            self.assertEqual(events[0][0],"failed")
            self.assertEqual(events[0][1]["reason"],"renderer_unsupported")
            self.assertEqual(backend.frames_processed,0)

    def test_system_memory_pressure_rejects_before_decode(self):
        with serving() as (connection,backend,budget,events):
            with patch.object(host,"memory_available",return_value=False):
                host.send_message(connection,request(0),b"x")
                self.assertEqual(host.read_header(connection)["reason"],"memory_pressure")
                self.assertEqual(backend.frames_processed,0)
        self.assertEqual(budget.used,0)

    def test_single_bad_asset_does_not_disconnect_next_good_asset(self):
        with serving() as (connection,backend,budget,events):
            host.send_message(connection,request(0,bytes=3),b"bad")
            self.assertEqual(host.read_header(connection)["reason"],"image_decode")
            host.send_message(connection,request(1),b"x")
            result=host.read_header(connection)
            self.assertEqual(result["type"],"asset");self.assertEqual(host.read_exact(connection,result["bytes"]),bytes((1,2,3,255)))
            self.assertEqual(backend.frames_processed,1)
        self.assertEqual(budget.used,0)

    def test_budget_rejection_drains_body_and_preserves_heartbeat(self):
        with serving(budget_limit=1) as (connection,backend,budget,events):
            host.send_message(connection,request(0),b"x")
            self.assertEqual(host.read_header(connection)["reason"],"budget")
            host.send_message(connection,{"type":"ping"})
            self.assertEqual(host.read_header(connection)["type"],"pong")
            self.assertEqual(backend.frames_processed,0)
        self.assertEqual(budget.used,0)

    def test_paused_plan_rejects_without_processing(self):
        with serving(gate=FixedGate(False)) as (connection,backend,budget,events):
            host.send_message(connection,request(0),b"x")
            self.assertEqual(host.read_header(connection)["reason"],"cancelled")
            self.assertEqual(backend.frames_processed,0)

    def test_presented_requires_matching_key_and_retains_more_than_eight(self):
        with serving() as (connection,backend,budget,events):
            for index in range(40):
                host.send_message(connection,request(index),b"x")
                response=host.read_header(connection);host.read_exact(connection,response["bytes"])
            host.send_message(connection,{"type":"presented","requestId":0,"generation":2,"assetKey":"wrong"})
            host.send_message(connection,{"type":"presented","requestId":0,"generation":2,"assetKey":request()["assetKey"]})
            host.send_message(connection,{"type":"ping"});host.read_header(connection)
            presented=[value for event,value in events if event=="presented"]
            self.assertEqual(len(presented),1);self.assertEqual(presented[0]["requestId"],0)


if __name__ == "__main__":unittest.main()
