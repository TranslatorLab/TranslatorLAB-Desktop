"""Resume only real gaps while keeping chapter validation and cancellation atomic."""
import importlib.util
from pathlib import Path
import threading
from types import SimpleNamespace
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location(
    "resume_worker", Path(__file__).resolve().parents[2] / "tools/offline/worker.py")
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class ResumeTests(unittest.TestCase):
    def setUp(self):
        self.rows = [f"The letter addressed to the city library was returned to mailbox number {i}."
                     for i in range(120)]
        self.known = [i for i in range(120) if i % 4 == 0]
        self.event = threading.Event()

    def test_anchor_progress_counts_only_missing_positions_and_retries_never_regress(self):
        known = self.known + [119]
        progress = []
        attempts = []

        def stream(backend, prompt, count, event, report):
            attempts.append(count)
            for done in (1, 2, 4, 5, 6, 118, 119):
                report(done)
            if len(attempts) == 1:
                raise ValueError("CHAPTER_ALIGNMENT")
            return "\n".join("%03d|%s" % (key, "#" if i in known else "第%d封来信。" % i)
                             for i, key in enumerate(prompt.ids))

        result = worker.translate_chapter(None, self.rows, "zh-CN", "", self.event, progress.append, stream, known)
        self.assertEqual([120, 120], attempts)
        self.assertEqual([32, 34, 35, 119], progress)
        self.assertEqual(self.rows[-1], result[-1])

    def test_resume_never_cuts_an_unbroken_passage_or_a_small_chapter(self):
        self.assertEqual([], worker._resume_spans(self.rows, list(range(70))))
        self.assertEqual([], worker._resume_spans(self.rows, [1, 3, 5] + list(range(20, 85))))
        self.assertEqual([], worker._resume_spans(self.rows[:80], list(range(0, 80, 2))))
        self.assertEqual([], worker._resume_spans(self.rows, [i for i in range(120) if i % 10]))
        self.assertEqual([(i, i+3) for i in range(1, 120, 4)],
                         worker._resume_spans(self.rows, [i for i in range(120) if i not in self.known]))

    def group(self, http, live=False):
        model = SimpleNamespace(usage="game", device="cuda", slots=4, chapter_window=8192,
                                window_limit=8192, compact_slots=False)
        group = worker.GameGroup(model, "hy-mt3", dict(
            id="job", chapters=[dict(texts=self.rows, known=self.known)],
            live=live, report_chapter_errors="v2"), self.event)
        events = []
        with patch.object(worker, "chapter_budget", return_value=(40, 512)), \
                patch.object(worker, "chapter_http", side_effect=http), \
                patch.object(worker, "emit", side_effect=events.append):
            group.run()
        self.assertEqual((0, 0, 0), (group.active, group.reserved, group.tokenizers))
        return events

    def test_only_natural_gaps_reach_decoder_and_one_verified_chapter_is_returned(self):
        submissions = []
        owner = {row: i for i, row in enumerate(self.rows)}
        def http(model, prompt, count, event, report, *args, **kwargs):
            positions = [owner[s] for s in prompt.sources]
            submissions.append(positions)
            self.assertEqual(3, count)
            self.assertEqual(list(range(positions[0], positions[0]+3)), positions)
            self.assertNotIn("#", prompt)
            report(1)
            report(2)
            return "\n".join("%03d|第%d封信已退回图书馆。" % (i, n) for i,n in enumerate(positions,1))

        events = self.group(http)
        self.assertEqual(["chapter", "complete"], [e["type"] for e in events])
        self.assertEqual([i for i in range(120) if i not in self.known],
                         sorted(n for part in submissions for n in part))
        self.assertEqual([s if i in self.known else f"第{i}封信已退回图书馆。"
                          for i,s in enumerate(self.rows)], events[0]["texts"])

    def test_bad_gap_never_publishes_sibling_answers(self):
        def http(model, prompt, count, event, report, *args, **kwargs):
            if self.rows[1] in prompt.sources:
                raise worker.ChapterRejection("CHAPTER_SHIFT")
            return "\n".join("%03d|第%d封信退回。" % (i+1, self.rows.index(s))
                             for i,s in enumerate(prompt.sources))
        events = self.group(http)
        self.assertEqual("CHAPTER_SHIFT", events[0]["error"])
        self.assertTrue(all("texts" not in e for e in events))

    def test_final_alignment_guard_still_runs_across_gaps(self):
        def resume(spans, rows, done):
            return ["测试回信%d。" % i for i in range(len(rows))]
        with patch.object(worker, "shifted_chapter", return_value=True) as guard:
            with self.assertRaises(worker.ChapterRejection):
                worker.translate_chapter(None, self.rows, "zh-CN", "", self.event, None,
                                         known=self.known, resume=resume)
            self.assertEqual(120, len(guard.call_args.args[0]))

    def test_cancel_drains_without_delivering_any_partial_answer(self):
        def http(model, prompt, count, event, report, *args, **kwargs):
            event.set()
            raise worker.TranslationCancelled()
        self.assertEqual([dict(type="complete", id="job", cancelled=True)], self.group(http))

    def test_live_translation_retains_full_context(self):
        counts = []
        def http(model, prompt, count, event, report, *args, **kwargs):
            counts.append(count)
            return "\n".join("%03d|%s" % (key, "#" if i in self.known else "第%d封信已退回。" % i)
                             for i, key in enumerate(prompt.ids))
        events = self.group(http, live=True)
        self.assertEqual([120], counts)
        self.assertEqual(120, len(events[0]["texts"]))
