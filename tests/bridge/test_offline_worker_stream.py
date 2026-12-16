"""Local worker ordering and cancellation using controlled inference, with no model process."""
import importlib.util
from pathlib import Path
import threading
import unittest


spec = importlib.util.spec_from_file_location("offline_worker_stream_test",
    Path(__file__).resolve().parents[2] / "tools" / "offline" / "worker.py")
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class OfflineWorkerStreamingTests(unittest.TestCase):
    def test_hy_fast_item_publishes_before_slow_item_and_final_order_is_preserved(self):
        backend = object.__new__(worker.HyMt)
        release = threading.Event()
        fast_ready = threading.Event()
        def infer(path, payload):
            slow = payload["messages"][0]["content"].endswith("slow")
            if slow and not release.wait(5):
                raise AssertionError("Slow inference was not released")
            return {"choices": [{"finish_reason": "stop", "message": {"content": "慢句" if slow else "快句"}}]}
        backend._http = infer
        delivered = []
        def completed(index, text):
            delivered.append((index, text))
            if index == 1:
                fast_ready.set()
        with worker.concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
            result = pool.submit(backend.translate, ["slow", "fast"], threading.Event(), completed)
            try:
                self.assertTrue(fast_ready.wait(3))
                self.assertFalse(result.done())
                self.assertEqual([(1, "快句")], delivered)
            finally:
                release.set()
            self.assertEqual(["慢句", "快句"], result.result(timeout=5))
        self.assertEqual([(1, "快句"), (0, "慢句")], delivered)

    def test_hy_cancelled_result_does_not_publish_or_send_queued_fragments(self):
        backend = object.__new__(worker.HyMt)
        cancelled = threading.Event()
        entered = []
        def infer(path, payload):
            entered.append(payload)
            cancelled.set()
            return {"choices": [{"finish_reason": "stop", "message": {"content": "过期"}}]}
        backend._http = infer
        delivered = []
        self.assertIsNone(backend.translate(["text " + str(i) for i in range(40)], cancelled,
            lambda *item: delivered.append(item)))
        self.assertLessEqual(len(entered), 4)
        self.assertEqual([], delivered)

    def test_worker_rejects_retired_model_before_loading_any_model(self):
        import subprocess, sys
        result = subprocess.run([sys.executable, str(Path(worker.__file__)),
            "--root", str(Path(worker.__file__).parent), "--model", "opus-en-zh"],
            capture_output=True, text=True, timeout=10)
        self.assertEqual(2, result.returncode)
        self.assertIn("invalid choice", result.stderr)
        self.assertEqual("", result.stdout)

    def test_worker_has_only_hy_backend_and_no_ct2_dependency(self):
        self.assertFalse(hasattr(worker, "Opus"))
        import ast
        tree = ast.parse(Path(worker.__file__).read_text(encoding="utf-8"))
        modules = {node.module for node in ast.walk(tree) if isinstance(node, ast.ImportFrom)}
        modules.update(alias.name for node in ast.walk(tree) if isinstance(node, ast.Import) for alias in node.names)
        self.assertNotIn("ctranslate2", modules)
        self.assertNotIn("sentencepiece", modules)


if __name__ == "__main__":
    unittest.main()
