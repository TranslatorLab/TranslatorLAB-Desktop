"""Unexpected English clauses after otherwise Chinese dialogue."""
import importlib.util
import threading
import unittest
from pathlib import Path


spec = importlib.util.spec_from_file_location(
    "worker_english_tail", Path(__file__).resolve().parents[2] / "tools/offline/worker.py")
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class DialogueTailTests(unittest.TestCase):
    source = "I left my coat by the door."
    answer = "我把外套放在门边了。"
    tail = "We should catch the last train."

    def test_added_english_after_chinese_with_or_without_authored_parentheses(self):
        for source, value in (
            (self.source, self.answer + ") (" + self.tail + ")"),
            ("(" + self.source + ")", "(" + self.answer + ")\t(" + self.tail),
            ("Ask [V001] where I left my coat.",
             "请问问[V001]我的外套在哪儿。)  (Wait for me.) (I will return.)"),
            ("(I left my coat by [V001].)", "(我的外套放在◆旁边。) (We should catch ◆ the last train.)"),
            ("{b}I left my coat at home.{/b}",
             "{b}我把外套留在家里了。{/b}) (We've seen Ben's new bike.)"),
        ):
            with self.subTest(value=value):
                self.assertTrue(worker.spliced_dialogue(source, value))

    def test_authored_bilingual_technical_and_title_contexts_survive(self):
        value = self.answer + ") (" + self.tail + ")"
        for source in (
            "Show the original English sentence here.",
            "This bilingual sign has two languages.",
            "Read the translation of the letter.",
            "The next subtitles switch to French.",
            "The title of the book was printed here.",
            "We should check the proper names again.",
            "These quotations are from the first page.",
            "I saved a photo of the phone message.",
            "This text message was sent today.",
            "Please read this SMS out loud.",
            "The guide is available at https://example.org/",
            "I left my coat near the café.",
        ):
            with self.subTest(source=source):
                self.assertFalse(worker.spliced_dialogue(source, value))
        self.assertFalse(worker.spliced_dialogue(self.source, value + " www.example.org"))

    def test_no_crossing_control_boundaries_or_authored_groups(self):
        for s, v in (
            ("(" + self.source + ") (Stay here.)", "(" + self.answer + ") (" + self.tail + ")"),
            ("I left my coat (the blue one) by the door.", self.answer + ") (" + self.tail + ")"),
            ("(" + self.source + ")", self.answer + ") (" + self.tail + ")"),
            (self.source, "(" + self.answer + ") (" + self.tail + ")"),
            (self.source, "我把外套（蓝色的）放下。) (" + self.tail + ")"),
            (self.source, self.answer + ") [V004] (" + self.tail + ")"),
            (self.source, self.answer + ") ◆ (" + self.tail + ")"),
            (self.source, self.answer + ")[tag] (" + self.tail + ")"),
            (self.source, self.answer + ")(" + self.tail + ")"),
            (self.source, self.answer + "） （" + self.tail + "）"),
            (self.source, self.answer + ") ({" + self.tail + "})"),
        ):
            with self.subTest(value=v):
                self.assertFalse(worker.spliced_dialogue(s, v))

    def test_minimum_evidence_for_an_english_sentence(self):
        for s, head, tail in (
            (self.source, self.answer, "It’s my friend's hat."),
            (self.source, self.answer, "We can, we can, we can!"),
            (self.source, self.answer, "The House Of The Rising Sun"),
            (self.source, self.answer, "quiet silver coastal railway station"),
            (self.source, "放下外套。", self.tail),
            (self.source, "我把外套放在Hall门边了。", self.tail),
            ("This is Tom's coat.", self.answer, self.tail),
            (self.source + " " * 4097, self.answer, self.tail),
            (self.source, self.answer, self.tail + " " * 8193),
        ):
            with self.subTest(head=head, tail=tail[:40]):
                self.assertFalse(worker.spliced_dialogue(s, head + ") (" + tail + ")"))

    def test_rejects_bad_chapter_and_restores_clean_retry(self):
        attempts = []

        def replay(backend, prompt, count, event, report):
            attempts.append(prompt.retry)
            tail = "" if prompt.retry else ") (" + self.tail + ")"
            return "001|" + self.answer + tail + "\n002|等我一下。"

        result = worker.translate_chapter(None, [self.source, "Wait for me."], "zh-CN", "",
                                          threading.Event(), None, stream=replay)
        self.assertEqual([False, True], attempts)
        self.assertEqual([self.answer, "等我一下。"], result)

        def broken(*args):
            return "001|" + self.answer + ") (" + self.tail + ")"

        with self.assertRaises(worker.ChapterRejection) as caught:
            worker.translate_chapter(None, [self.source], "zh-TW", "", threading.Event(), None, stream=broken)
        self.assertEqual("CHAPTER_REPEAT", caught.exception.reason)


if __name__ == "__main__":
    unittest.main()
