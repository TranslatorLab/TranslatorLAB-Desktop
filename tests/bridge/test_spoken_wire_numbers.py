"""Spoken three-digit codes can coincide with the chapter's wire IDs."""
import importlib.util
import threading
import unittest
from pathlib import Path


spec = importlib.util.spec_from_file_location(
    "worker_spoken_numbers", Path(__file__).resolve().parents[2] / "tools/offline/worker.py")
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class SpokenWireNumberTests(unittest.TestCase):
    def test_spoken_code_matching_the_next_row_id(self):
        source = "The door code is two four two."
        answer = "门禁密码是242。"
        ids = [n * 619 % 997 + 1 for n in (1, 2)]
        self.assertEqual(242, ids[1])
        self.assertFalse(worker.leaked_next_id(source, answer, ids[1]))
        self.assertFalse(worker.leaked_anchor_run([source, "Where?"], [answer, "哪里？"], ids))
        self.assertFalse(worker.leaked_next_id(
            "Ask [V242] about TWO\tFOUR  TWO.", "向[V242]询问２４２。", 242))

    def test_spoken_pairs_do_not_form_an_invented_row_list(self):
        for src, answer in (
            ("The doors are marked two oh one and eight two zero.", "门牌是201和820。"),
            ("The two gates are two zero one and eight two oh.", "两扇门是２０１和8２0。"),
            ("Read two zero one then five eight oh.", "先念２０１，再念５８０。"),
            ("Two oh one and eight two zero.", "２０１-第一扇门，８２０-第二扇门。"),
            ("Oh oh one, zero oh two, oh zero three, zero zero four.", "编号001、002、003、004。"),
        ):
            with self.subTest(src=src):
                self.assertFalse(worker.invented_row_list(src, answer))
                self.assertEqual(([answer], []), worker.chapter_rows("001|" + answer, [src], "zh-CN"))

    def test_only_complete_runs_match_and_no_extra_number_is_ignored(self):
        for src in (
            "The door code is two four one.",
            "The door code is two four two five.",
            "The door code is six two four two.",
            "Use two four two or one two three four.",
            "Use two four two and five seven one.",
            "Use two [V001] four two.",
            "Use two four\ntwo.",
            "Use two, four, two.",
            "Use twotwo four two.",
            "Use two four twosome.",
        ):
            with self.subTest(src=src):
                self.assertTrue(worker.leaked_next_id(src, "密码是242。", 242))
        src = "The code is two four two."
        for answer in ("密码是242。242再来。", "密码是242。另有9。", "密码是242。还有1935。",
                       "密码是242。另一个A101。",
                       "密码是242。001接着说。", "密码是242|请进。"):
            with self.subTest(answer=answer):
                self.assertTrue(worker.leaked_next_id(src, answer, 242))

    def test_out_of_order_partial_and_explicit_wire_leaks_still_fail(self):
        pair = "门牌是201和820。"
        for src in (
            "The door is marked two oh one.",
            "The doors are marked eight two oh and two zero one.",
            "The doors are marked two oh one and eight two oh five.",
            "The doors are marked two oh one and eight two one.",
            "There are two doors here.",
        ):
            with self.subTest(src=src):
                self.assertTrue(worker.invented_row_list(src, pair))
        for bar in ("|", "｜", "│", "┃"):
            self.assertTrue(worker.invented_row_list("Read two zero one.", "门牌201" + bar + "请进。"))

    def test_unshuffled_and_adjacent_row_evidence(self):
        texts = ["Read zero zero one.", "Then zero oh two."]
        replies = ["001是第一个。", "002是第二个。"]
        self.assertFalse(worker.leaked_anchor_run(texts, replies, None))
        self.assertTrue(worker.leaked_anchor_run(["Go.", "Stop."], replies, None))
        self.assertFalse(worker.leaked_anchor_run(["Read oh zero two.", "Next."],
                                                 ["002/下一个。", "继续。"], None))
        ids = [620, 242, 861, 483]
        answers = ["编号是861。", "接着是483。"]
        self.assertFalse(worker.leaked_anchor_run(["Read eight six one.", "Then four eight three."],
                                                 answers, ids))
        self.assertTrue(worker.leaked_anchor_run(["Read the label.", "Look at the next one."],
                                                answers, ids))

    def test_replay_compact_chapter_without_retry(self):
        rows = ["The door code is two four two.", "The doors are marked two oh one and eight two zero."]
        answers = ["门禁密码是242。", "门牌是201和820。"]
        rows += ["Do we need another ticket?"] * 10 + ["Already translated."]
        answers += ["我们还需要一张票吗？"] * 10 + ["#"]
        attempts = []

        def replay(backend, prompt, count, event, report):
            attempts.append(prompt.retry)
            self.assertEqual(len(rows), count)
            return "\n".join("%03d|%s" % (key, value) for key, value in zip(prompt.ids, answers))

        result = worker.translate_chapter(None, rows, "zh-CN", "", threading.Event(), None,
                                          replay, known=[len(rows) - 1])
        self.assertEqual([False], attempts)
        self.assertEqual(answers[:-1] + [rows[-1]], result)


if __name__ == "__main__":
    unittest.main()
