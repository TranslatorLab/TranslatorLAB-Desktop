"""CPU-only GPU receipt/ownership failure injection. Never loads a native DLL."""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import socket
import sys
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"tools/dlss5"))
import host
from gpu_runtime import Dlss5GpuWorker, GpuLogEvidence
from runtime_adapter import Dlss5Backend, Dlss5Error, SessionDiagnostics

WORK = Path(os.environ.get("DLSS5_TEST_WORK",Path(__file__).resolve().parents[3]/"work/dlss5-stability-20260908/gpu-integration/unit"))
WORK.mkdir(parents=True,exist_ok=True)


def receipt(sequence=1, **changes):
    value={"type":"gpu_frame","bytes":0,"sequence":sequence,"generation":3,"controlRevision":0,
           "sourceToken":"scene:three","width":1920,"height":1080,"workerPid":123,
           "fenceHandle":456,"fenceValue":sequence,"adapterLuid":789}
    value.update(changes)
    return value


class Gate:
    revision=0
    paused=False
    def active(self,request): return not self.paused and request["controlRevision"]==self.revision
    def display_ack(self,header): return None


class FakeBackend:
    def __init__(self):
        self.frames_processed=0
        self.feature_evidence=[]
        self.stops=0
        self.starts=0
        self.gpu_worker=SimpleNamespace(worker=SimpleNamespace(pid=123),verify=self.verify,
            check_alive=lambda:None,log=SimpleNamespace(read=lambda:True),save_evidence=lambda:None)
    def verify(self,request):
        self.frames_processed+=1
        self.feature_evidence=["injected evidence"]
        return request["fenceValue"]
    def stop_gpu_worker(self): self.stops+=1
    def start_gpu_worker(self,*args):
        self.starts+=1
        self.gpu_worker.worker.pid+=1
        return {"workerPid":self.gpu_worker.worker.pid}


@contextmanager
def server(backend=None,gate=None):
    client,accepted=socket.socketpair()
    client.settimeout(3)
    accepted.settimeout(3)
    backend,gate=backend or FakeBackend(),gate or Gate()
    events,errors,results=[],[],[]
    stop=threading.Event()
    def run():
        try: results.append(host.serve_gpu_frames(accepted,backend,stop,gate,42))
        except Exception as error: errors.append(error)
        finally: accepted.close()
    with patch.object(host,"emit",lambda event,**fields:events.append(dict(event=event,**fields))):
        worker=threading.Thread(target=run,daemon=True)
        worker.start()
        try: yield client,backend,gate,events,errors,results
        finally:
            stop.set()
            try: host.send_message(client,{"type":"stop"})
            except OSError: pass
            client.close()
            worker.join(3)
            accepted.close()
            if worker.is_alive(): raise AssertionError("GPU service did not stop")


def ping(client):
    host.send_message(client,{"type":"ping"})
    assert host.read_header(client)["type"]=="pong"


class GpuProtocolTests(unittest.TestCase):
    def test_gpu_identity_is_typed_bounded_and_never_a_pixel_hash(self):
        value=receipt()
        self.assertNotIn("sourceHash",host.validate_gpu_request(value,0))
        for key,wrong in (("sequence",True),("sequence",0),("generation",-1),("bytes",1),
            ("sourceToken",""),("sourceToken","x"*129),("sourceToken","line\nbreak"),
            ("workerPid",0),("fenceHandle",0),("fenceValue",True),("fenceValue",2**64),
            ("adapterLuid",-1),("width",3841),("height",63)):
            with self.subTest(key=key),self.assertRaises(Dlss5Error):
                host.validate_gpu_request(dict(value,**{key:wrong}),0)

    def test_frame_is_verified_before_any_presentation_and_forged_ack_ignored(self):
        with server() as (client,backend,gate,events,errors,results):
            value=receipt()
            host.send_message(client,value)
            reply=host.read_header(client)
            self.assertEqual(reply["type"],"gpu_verified")
            self.assertEqual(reply["bytes"],0)
            self.assertTrue(reply["feature18Verified"])
            self.assertFalse(any(item["event"]=="presented" for item in events))
            host.send_message(client,dict(value,type="gpu_present",fenceHandle=999))
            ping(client)
            self.assertFalse(any(item["event"]=="presented" for item in events))
            for _ in range(2): host.send_message(client,dict(value,type="gpu_present"))
            ping(client)
            self.assertEqual(sum(item["event"]=="presented" for item in events),1)
            self.assertFalse(errors)

    def test_cached_verified_frame_can_present_under_new_display_revision(self):
        with server() as (client,backend,gate,events,errors,results):
            value=receipt()
            host.send_message(client,value)
            host.read_header(client)
            gate.revision=2
            host.send_message(client,dict(value,type="gpu_present"))
            ping(client)
            self.assertFalse(any(item["event"]=="presented" for item in events))
            host.send_message(client,dict(value,type="gpu_present",displayRevision=2))
            ping(client)
            shown=[item for item in events if item["event"]=="presented"]
            self.assertEqual(len(shown),1)
            self.assertEqual(shown[0]["controlRevision"],0)
            self.assertEqual(shown[0]["displayRevision"],2)

    def test_warming_carrier_never_emits_frame_or_presentation(self):
        backend=FakeBackend()
        backend.gpu_worker.verify=lambda request:None
        with server(backend) as (client,_,gate,events,errors,results):
            value=receipt()
            host.send_message(client,value)
            self.assertEqual(host.read_header(client)["type"],"gpu_warming")
            host.send_message(client,dict(value,type="gpu_present"))
            ping(client)
            self.assertEqual(events,[])
            self.assertEqual(backend.frames_processed,0)

    def test_pause_cancels_metadata_and_does_not_evaluate_or_report_failure(self):
        with server() as (client,backend,gate,events,errors,results):
            gate.paused=True
            host.send_message(client,receipt())
            self.assertEqual(host.read_header(client)["reason"],"cancelled")
            self.assertEqual(backend.frames_processed,0)
            self.assertEqual(events,[])

    def test_expired_ledger_ack_is_ignored_while_prior_recent_frame_is_accepted(self):
        with server() as (client,backend,gate,events,errors,results):
            for sequence in range(1,host.MAX_PRESENTATION_IDENTITIES+3):
                host.send_message(client,receipt(sequence,dynamic=True))
                host.read_header(client)
            host.send_message(client,dict(receipt(1),type="gpu_present"))
            host.send_message(client,dict(receipt(sequence),type="gpu_present"))
            ping(client)
            self.assertEqual([item["sequence"] for item in events if item["event"]=="presented"],[sequence])

    def test_reconfigure_closes_worker_but_retains_verified_copied_texture_proof(self):
        with server() as (client,backend,gate,events,errors,results):
            host.send_message(client,receipt())
            host.read_header(client)
            host.send_message(client,{"type":"gpu_reconfigure","workerPid":123,"bytes":0})
            reply=host.read_header(client)
            self.assertEqual(reply["native"]["workerPid"],124)
            self.assertEqual((backend.stops,backend.starts),(1,1))
            host.send_message(client,dict(receipt(),type="gpu_present"))
            ping(client)
            self.assertEqual([item["sequence"] for item in events if item["event"]=="presented"],[1])

    def test_initial_fallback_closes_gpu_before_admitting_cpu(self):
        with server() as (client,backend,gate,events,errors,results):
            host.send_message(client,{"type":"gpu_fallback","workerPid":123,"bytes":0})
            self.assertEqual(host.read_header(client)["type"],"cpu_configured")
            self.assertEqual(backend.stops,1)
        self.assertEqual(results,["cpu"])

    def test_evaluation_failure_keeps_reason_and_never_reports_verified(self):
        backend=FakeBackend()
        def fail(request): raise Dlss5Error("nr_processing_failed","test-only","NGX failure")
        backend.gpu_worker.verify=fail
        with server(backend) as (client,_,gate,events,errors,results):
            host.send_message(client,receipt())
            self.assertEqual(host.read_header(client)["reason"],"nr_processing_failed")
        self.assertEqual([item["event"] for item in events],["failed"])


class GpuEvidenceTests(unittest.TestCase):
    def test_fresh_native_evidence_incremental_and_hook_warnings_do_not_fake_fatal(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            path=Path(directory,"ReShade.log")
            path.write_text("vtable::Hook ERROR Failed to find EvaluateFeature\n"+"\n".join(GpuLogEvidence.markers)+"\n",encoding="utf-8")
            log=GpuLogEvidence(directory)
            self.assertTrue(log.read())
            self.assertTrue(log.read())
            self.assertEqual(len(log.evidence),3)
            with Path(directory,"dlss5-feed-host.log").open("a") as stream: stream.write("[host] evaluate failed 0xDEAD (failure)\n")
            with self.assertRaises(Dlss5Error) as caught: log.read()
            self.assertIn("0xDEAD",caught.exception.diagnostic)

    def test_copy_only_carrier_is_rejected_even_with_completed_fence(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            Path(directory,"dlss5-feed-host.log").write_text("[host] transport-only mode: Color will be copied to Output, no evaluate\n",encoding="utf-8")
            with self.assertRaises(Dlss5Error): GpuLogEvidence(directory).read()

    def make_worker(self,directory,log_ready=True,completed=1):
        backend=SimpleNamespace(frames_processed=0,feature_evidence=[],session_dir=Path(directory),diagnostics=SessionDiagnostics(directory))
        worker=object.__new__(Dlss5GpuWorker)
        worker.backend=backend
        worker.closed=False
        worker.worker=SimpleNamespace(pid=123,poll=lambda:None)
        worker.last_fence=0
        worker.warmup_count=0
        worker.warmup_started_at=None
        worker.bridge_pid=42
        worker.verifier=None
        worker.verifier_identity=None
        worker.dll=SimpleNamespace(dlss5_gpu_verifier_create=Mock(return_value=1),dlss5_gpu_verifier_completed=Mock(return_value=completed))
        worker.log=SimpleNamespace(read=lambda:log_ready,evidence=["fake injected evidence"])
        worker.save_evidence=lambda:None
        return worker

    def test_fence_is_read_independently_and_worker_identity_cannot_change(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            worker=self.make_worker(directory)
            self.assertEqual(worker.verify(receipt()),1)
            worker.dll.dlss5_gpu_verifier_completed.assert_called_once_with(1)
            self.assertEqual(worker.backend.frames_processed,1)
            with self.assertRaises(Dlss5Error): worker.verify(receipt(2,workerPid=124))
            with self.assertRaises(Dlss5Error): worker.verify(receipt(2,fenceHandle=777))

    def test_incomplete_or_device_removed_fence_rejects_unverified_result(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            for completed in (0,2**64-1):
                worker=self.make_worker(directory,completed=completed)
                with self.assertRaises(Dlss5Error): worker.verify(receipt())
                self.assertEqual(worker.backend.frames_processed,0)

    def test_warmup_bounded_by_count_and_time_and_not_counted_as_nr(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            worker=self.make_worker(directory,log_ready=False,completed=9)
            for sequence in range(1,4): self.assertIsNone(worker.verify(receipt(sequence)))
            with self.assertRaises(Dlss5Error): worker.verify(receipt(4))
            self.assertEqual(worker.backend.frames_processed,0)
            worker=self.make_worker(directory,log_ready=False,completed=9)
            worker.warmup_started_at=time.monotonic()-21
            with self.assertRaises(Dlss5Error): worker.verify(receipt())

    def test_title_screen_idle_does_not_spend_actual_carrier_warmup_deadline(self):
        with tempfile.TemporaryDirectory(dir=WORK) as directory:
            worker=self.make_worker(directory,log_ready=False,completed=9)
            # No carrier frame exists during the title-screen wait.
            with patch('gpu_runtime.time.monotonic',return_value=600):
                self.assertIsNone(worker.verify(receipt()))
            self.assertEqual(worker.warmup_started_at,600)
            self.assertEqual(worker.backend.frames_processed,0)
            with patch('gpu_runtime.time.monotonic',return_value=621):
                with self.assertRaises(Dlss5Error): worker.verify(receipt(2))

    def test_cpu_session_is_never_created_while_gpu_worker_owned(self):
        backend=object.__new__(Dlss5Backend)
        backend.gpu_worker=object()
        with self.assertRaises(Dlss5Error) as caught: backend._open_session(64,64)
        self.assertEqual(caught.exception.reason_code,"runtime_busy")


if __name__=="__main__": unittest.main()
