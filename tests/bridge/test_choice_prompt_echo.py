"""Detect echoed choice instructions without dropping authored menu numbers."""
import importlib.util
import threading
import unittest
from pathlib import Path


spec = importlib.util.spec_from_file_location(
    "worker_choice_echo", Path(__file__).resolve().parents[2] / "tools/offline/worker.py")
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class ChoicePromptEchoTests(unittest.TestCase):
    def setUp(self):
        self.texts = ["I will walk [V001] home.", "I will wait outside."]
        self.bad = [
            "我送[V001]回家。   （呼应提问：可以）   （动作：送行）   （场景：傍晚）"
            "   （简洁自然：可以）   （保留编号、竖线和代号：001）   （译文：我送你回家",
            "我在外面等。   （保留编号、竖线和代号：(002)   （译文：我会等。）",
        ]

    @staticmethod
    def frame(values):
        return "\n".join("%03d|%s" % (i, v) for i, v in enumerate(values, 1))

    def test_rejects_explanations_even_with_correct_ids_and_masks(self):
        raw = self.frame(self.bad)
        for kind in ("choice", "menu", "ui"):
            with self.subTest(kind=kind):
                contexts = [{"kind": kind}] * 2
                self.assertEqual([None, None], worker.game_batch_rows(
                    raw, self.texts, contexts, "zh-CN", True))
                with self.assertRaisesRegex(ValueError, "INVALID_OUTPUT"):
                    worker.game_batch_rows(raw, self.texts, contexts, "zh-CN")
        self.assertEqual([0, 1], worker.chapter_rows(raw, self.texts, "zh-CN")[1])

    def test_recognizes_traditional_labels_and_paired_headings(self):
        for value in (
            "留在這裡。（呼應提問：好）（保留編號、豎線和括號內代號：０１２）",
            "留下。(简洁自然: 好) (保留编号, 竖线和代号: (025))",
            "這裡等你。（保留編號，竪線和代號：（００１） （譯文：等你。）",
        ):
            with self.subTest(value=value):
                self.assertTrue(worker.chapter_instruction_echo("Wait here.", value))

    def test_keeps_real_labels_numbers_and_translation_topics(self):
        for src, value in (
            ("Use room 001", "进入房间（编号：001）（场景：大厅）"),
            ("Pick a card", "选项 002（动作：抽牌）（译文：抽牌）"),
            ("Keep this note", "（保留编号、竖线和代号：001）"),
            ("Take a ticket", "（译文：凭证）（保留编号、竖线和代号：2026）"),
            ("Review the translation.", self.bad[1]),
            ("Keep the subtitles.", self.bad[1]),
            ("Read this （保留编号、竖线和代号：001）", self.bad[1]),
        ):
            with self.subTest(src=src):
                self.assertFalse(worker.chapter_instruction_echo(src, value))
        self.assertEqual(self.bad, worker.game_batch_rows(
            self.frame(self.bad), self.texts, [{"kind": "choice"}] * 2, "zh-CN", True, "fr"))

    def test_retries_batch_preserving_valid_choice(self):
        contexts = [{"kind": "choice", "previous": "Are you leaving?"}] * 2
        seen = []

        def replay(model, prompt, count, event, report):
            seen.append((prompt.retry, count))
            return self.frame(["我送[V001]回家。", "我现在出发。"] if prompt.retry
                              else [self.bad[0], "我在外面等。"])

        result = worker.translate_game_batch(None, self.texts, contexts, "auto", "zh-CN",
                                             threading.Event(), stream=replay, isolate_ui=True)
        self.assertEqual([(False, 2), (True, 2)], seen)
        self.assertEqual(["我送[V001]回家。", "我在外面等。"], result)


if __name__ == "__main__":
    unittest.main()
