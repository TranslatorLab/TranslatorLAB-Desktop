"""Reuse offline UI labels after the engine has expanded printf fields."""
import unittest
from unittest.mock import patch

import test_offline_ui_reuse as screens


class PercentUiTests(unittest.TestCase):
    def setUp(self):
        self.fixture = screens.OfflineUiReuseTests()
        self.addCleanup(self.fixture.doCleanups)
        self.fixture.setUp()

    def bridge(self, *pairs):
        return self.fixture.bridge("auto", [("ui", a, b) for a, b in pairs])

    def test_preformatted_widget_does_not_schedule_a_new_number(self):
        b = self.bridge(("Slot %d", "存档位 %d"))
        widget = screens.Text("Slot 0042")
        with patch.object(b, "_report_capture") as capture, patch.object(b, "_request") as request:
            b._observe_ui_widget(widget)
        self.assertEqual(["存档位 0042"], widget.text)
        self.assertEqual(["[current_title]"], widget.text_parameter)
        capture.assert_not_called()
        request.assert_not_called()

    def test_numbers_and_style_are_kept_in_order(self):
        b = self.bridge(("Cost: %d GP, missing: %d GP", "费用 %d GP，还差 %d GP"),
                        ("%d likes", "%d 个赞"), ("13:3%d — Pause", "13:3%d — 休息"),
                        ("%d of %d", "%d / %d"))
        self.assertEqual("费用 650 GP，还差 052 GP", b._cached_ui("Cost: 650 GP, missing: 052 GP"))
        self.assertEqual("{i}42 个赞{/i}", b._cached_ui("{i}42 likes{/i}"))
        self.assertEqual("13:34 — 休息", b._cached_ui("13:34 — Pause"))
        self.assertEqual("5 / 25", b._cached_ui("5 of 25"))

    def test_exact_then_active_layer_and_ui_only(self):
        b = self.bridge(("Slot %d", "存档位 %d"), ("Slot 2", "第二格"))
        self.assertEqual("第二格", b._cached_ui("Slot 2"))
        self.assertEqual("存档位 3", b._cached_ui("Slot 3"))
        self.fixture.prefs.language = "german"
        self.assertIsNone(b._cached_ui("Slot 3"))
        b._store_cached("dialogue", "Slot %d", "对话 %d")
        self.assertIsNone(b._cached_ui("Slot 3"))
        b._store_cached("ui", "Slot %d", "位置 %d")
        self.assertEqual("位置 3", b._cached_ui("Slot 3"))
        self.fixture.prefs.language = "english"
        self.assertEqual("存档位 3", b._cached_ui("Slot 3"))

    def test_clock_accepts_only_complete_24_hour_values(self):
        b = self.bridge(("Photo sends at %s", "照片将于%s发送"))
        self.assertEqual("照片将于07:09发送", b._cached_ui("Photo sends at 07:09"))
        for value in ("7:09", "23:60", "24:00", "now", "[name]", "{b}12:30{/b}", "foo()"):
            self.assertIsNone(b._cached_ui("Photo sends at " + value))

    def test_styled_balance_does_not_capture_arbitrary_text(self):
        src = "%d GP {size=17}{color=#BBBBCC}of %d GP %s{/color}{/size}"
        dst = "%d GP {size=17}{color=#BBBBCC}/ %d GP %s{/color}{/size}"
        b = self.bridge((src, dst))
        for label in ("rent", "due"):
            values = (450, 650, label)
            self.assertEqual(dst % values, b._cached_ui(src % values))
        for label in ("a caption", "rent later", "person", "[name]"):
            self.assertIsNone(b._cached_ui(src % (450, 650, label)))
        self.assertIsNone(b._compile_percent_ui(src, dst.replace("GP %s", "%s")))

    def test_damaged_file_time_never_applied_or_recaptured(self):
        stamp = "%d %b %Y · %H:%M"
        b = self.bridge((stamp, "%d %b %Y · %H:分"))
        self.assertIsNone(b._cached_ui(stamp))
        self.assertIsNone(b._cached("ui", stamp))
        self.assertFalse(b._eligible_ui_text(stamp))
        self.assertFalse(b._eligible_ui_text("{#file_time}%Y-%m-%d %H:%M"))
        self.assertTrue(b._eligible_ui_text("Saved on " + stamp))

    def test_conflicting_patterns_are_not_decided_by_insertion_order(self):
        pairs = (("Slot %d", "存档 %d"), ("Slot 1%d", "位置 1%d"))
        for ordered in (pairs, pairs[::-1]):
            b = self.bridge(*ordered)
            self.assertIsNone(b._cached_ui("Slot 12"))
            self.assertEqual("存档 2", b._cached_ui("Slot 2"))
        b = self.bridge(("Slot %d", "存档 %d"), ("Slot {0}", "位置 {0}"))
        self.assertIsNone(b._cached_ui("Slot 2"))

    def test_reject_unsafe_fields_variables_tags_and_fixed_digit_changes(self):
        b = self.bridge()
        for src, dst in (("X %d", "甲"), ("X %d", "%s甲"), ("X %d", "甲%d %d"),
                         ("X %d%s", "甲%d%s"), ("X %d %s", "甲%s %d"),
                         ("X %d", "[name]甲%d"), ("X [name] %d", "甲 [name] %d"),
                         ("X %d", "{i}甲%d{/i}"), ("X {size=%d}hi{/size}", "甲 {size=%d}喂{/size}"),
                         ("13:3%d — Pause", "17:3%d — 休息"), ("X %x", "甲%x"),
                         ("X %d %d %d %d %d", "甲%d %d %d %d %d"), ("%d", "甲%d")):
            with self.subTest(src=src, dst=dst):
                self.assertIsNone(b._compile_percent_ui(src, dst))

    def test_oversized_fields_and_buckets_fail_closed(self):
        b = self.bridge(*[("%d likes " + str(i), "%d 个赞 " + str(i)) for i in range(65)],
                        ("Slot %d", "存档 %d"))
        self.assertIsNone(b._cached_ui("7 likes 0"))
        self.assertIsNone(b._cached_ui("Slot 1234567890123"))
        self.assertEqual("存档 7", b._cached_ui("Slot 7"))
