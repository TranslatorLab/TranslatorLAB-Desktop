"""Dialogue collapse across several clauses, including repeated fragments in one reply."""
import importlib.util
import unittest
import threading
from pathlib import Path


spec = importlib.util.spec_from_file_location(
    "worker_phrase", Path(__file__).resolve().parents[2] / "tools/offline/worker.py")
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class CollapsedPhraseTests(unittest.TestCase):
    phrase = "我已经把它交给你"
    people = ("Alice Ben Clara David Eva Fred George Hannah Irene Jack Kim Leon Molly Nick "
              "Omar Polly Quincy Rose Sam Tina Una Victor Wendy Zack").split()
    verbs = "painted saw remembered found liked kept cleaned noticed".split()
    things = ("tower garden tree barn lantern roof clock clockwork door arch bridge "
              "lake mountain valley path hall wall chair mirror box key window hut station").split()
    labels = "山 水 草 木 雨 雪 风 云 星 月 光 烟 雾 石 沙 田 车 灯 墙 纸 船 门 花 窗".split()

    def sample(self, size=20, doubled=8, phrase=None):
        p = phrase or self.phrase
        sources, values = [], []
        for i in range(size):
            sources.append(f"{self.people[i]} {self.verbs[i % 8]} the {self.things[i]} near {self.things[i-1]}.")
            extra = "我看见" + self.labels[i] + "了。"
            row = p + "…… " + extra if i % 2 == 0 else extra + p + "！"
            values.append(row + (p + "……" if i < doubled else ""))
        return sources, values

    def test_multiple_distinct_sources_with_repeated_clauses(self):
        texts, values = self.sample()
        self.assertFalse(worker.collapsed_dialogue(texts, values))
        self.assertTrue(worker.collapsed_phrase(texts, values))
        self.assertTrue(worker.collapsed_phrase(["#"] * 30 + texts, ["#"] * 30 + values))
        self.assertTrue(worker.collapsed_phrase(*self.sample(phrase="我还会在这里等你回来")))

    def test_requires_distinct_english_sources_and_repeated_rows(self):
        for n, doubled in [(19, 19), (20, 7), (24, 0)]:
            with self.subTest(n=n, doubled=doubled):
                self.assertFalse(worker.collapsed_phrase(*self.sample(n, doubled)))
        texts, values = self.sample()
        self.assertFalse(worker.collapsed_phrase(texts * 4, (values[:7] + values[8:] + ["谢谢。"]) * 4))
        self.assertFalse(worker.collapsed_phrase([texts[0] + f" [V{i:03}]" for i in range(20)], values))
        self.assertFalse(worker.collapsed_phrase(["Please wait!"] * 20, values))
        self.assertFalse(worker.collapsed_phrase(["é " + s for s in texts], values))

    def test_excludes_names_short_utterances_and_control_contents(self):
        for p in ("东方大陆魔法研究所", "我把它交给你了", "你我他你我他你我",
                  "[" + self.phrase + "]", "{b=" + self.phrase + "}",
                  "我还会在这里等你回来" * 5):
            with self.subTest(phrase=p):
                self.assertFalse(worker.collapsed_phrase(*self.sample(phrase=p)))
        texts, values = self.sample()
        varied = [v.replace(self.phrase, self.labels[i] + self.phrase) for i, v in enumerate(values)]
        self.assertFalse(worker.collapsed_phrase(texts, varied))

    def test_rejects_only_diverse_outputs_with_varied_positions(self):
        texts, values = self.sample()
        self.assertFalse(worker.collapsed_phrase(texts, ["这里。" + v for v in values]))
        self.assertFalse(worker.collapsed_phrase(texts, [self.phrase + "。" + v for v in values]))
        copies = [values[i % 4] + f"[V{i:03}]" for i in range(len(texts))]
        self.assertFalse(worker.collapsed_phrase(texts, copies))
        self.assertFalse(worker.collapsed_phrase(["Someone " + s for s in texts], values))

    def test_full_retry_never_publishes_a_collapsed_chapter(self):
        texts, values = self.sample()
        good = ["路边见到了" + s + "。" for s in self.labels[:len(texts)]]
        for repeat in (True, False):
            turns = []
            def generate(backend, prompt, count, event, progress):
                turns.append(tuple(prompt.sources))
                output = values if repeat or len(turns) == 1 else good
                return "\n".join("%03d|%s" % (i, t) for i, t in enumerate(output, 1))

            def run():
                return worker.translate_chapter(object(), texts, "zh-CN", "", threading.Event(), None, generate)

            if repeat:
                with self.assertRaises(worker.ChapterRejection) as error:
                    run()
                self.assertEqual("CHAPTER_REPEAT", error.exception.reason)
            else:
                self.assertEqual(good, run())
            self.assertEqual([tuple(texts), tuple(texts)], turns)

    def test_duplicate_triples_require_unrelated_originals_with_opposite_lengths(self):
        a = ["Please wait!", "The train will arrive just before noon.", "Do we leave soon?"]
        b = ["We left our bags by the front door!", "Very well!", "Why is the boat already halfway across?"]
        target = ["请在这里等一下！", "那好吧！", "我们要走了吗？"]
        self.assertFalse(worker.repeated_dialogue_block(a+b,target*2,[0,1,3,4,5,6]))
        self.assertFalse(worker.repeated_dialogue_block(a+["#"]*498+b,target+["#"]*498+target))
        self.assertFalse(worker.repeated_dialogue_block(a+b,[target[0],"[V003]"+target[1],target[2]]*2))
        self.assertTrue(worker.repeated_dialogue_block(a+b, target*2))
        self.assertTrue(worker.repeated_dialogue_block(a+["#"]+b, target+["#"]+target))
        self.assertFalse(worker.repeated_dialogue_block(a+b, target+target[:2]+["船在哪儿？"]))
        self.assertFalse(worker.repeated_dialogue_block(a+b, ["嗯。", "好。", "哦。"]*2))
        self.assertFalse(worker.repeated_dialogue_block(a+b, ["那就等天亮再说。"]*6))
        self.assertFalse(worker.repeated_dialogue_block(a+b, target+[target[0], "#", target[2]]))
        for other in (a, [b[0], "Which way should we take now?", b[2]],
                      [b[0], "Train!", b[2]], b[:2]+["Will we leave through the garden gate?"],
                      ["[V001] "+b[0]]+b[1:], [b[0], "#", b[2]], b[:2]+["静かな朝です。"]):
            with self.subTest(other=other):
                self.assertFalse(worker.repeated_dialogue_block(a+other, target*2))

    def test_duplicate_triples_retry_the_whole_chapter_and_preserve_known_rows(self):
        texts = ["Please wait!", "The train will arrive just before noon.", "Do we leave soon?", "Known.",
                 "We left our bags by the front door!", "Very well!", "Why is the boat already halfway across?"]
        bad = ["请在这里等一下！", "那好吧！", "我们要走了吗？"]*2
        good = ["请等等！", "火车会在中午前到站。", "我们快出发了吗？", "我们把包留在前门了！", "好的！", "船怎么已经到河中央了？"]
        for second, target, source in ((good, "zh-CN", "en"), (bad, "zh-TW", "auto"), (bad, "zh-CN", "fr")):
            calls = []
            def generate(backend, prompt, count, event, progress):
                calls.append(list(prompt.sources))
                result = second if len(calls)==2 else bad
                return "\n".join("%03d|%s" % (i, t) for i, t in enumerate(result,1))
            def run():
                return worker.translate_chapter(object(),texts,target,"",threading.Event(),None,
                                                generate,known=[3],source_language=source)
            if source=="auto":
                with self.assertRaises(worker.ChapterRejection) as err:
                    run()
                self.assertEqual("CHAPTER_REPEAT",err.exception.reason)
            else:
                self.assertEqual(second[:3]+["Known."]+second[3:],run())
            self.assertEqual([texts[:3]+texts[4:]]*(1 if source=="fr" else 2),calls)

    def test_common_source_phrase_is_evidence_of_a_refrain(self):
        texts, values = self.sample(size=21)
        for i in range(7):
            texts[i] += " Walk away."
        self.assertTrue(worker.collapsed_phrase(texts, values))
        texts[7] += " Walk away."
        self.assertFalse(worker.collapsed_phrase(texts, values))


if __name__ == "__main__":
    unittest.main()
