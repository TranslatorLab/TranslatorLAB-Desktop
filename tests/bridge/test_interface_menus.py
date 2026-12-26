import base64
import json
import os
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from test_bridge_static import load_bridge_class, force_cache_poll


class InterfaceMenuTests(unittest.TestCase):
    def setUp(self):
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.path = Path(root.name) / 'translations.json'
        self.namespace, self.klass = load_bridge_class()
        self.prefs = SimpleNamespace(language="english")
        self.namespace["renpy"] = SimpleNamespace(game=SimpleNamespace(preferences=self.prefs),
                                                 predicting=lambda: False, redraw=lambda *_: None)
        self.revision = 0

    def open(self):
        env = {"EN_CN_LT_PORT": "38123", "EN_CN_LT_CACHE_PATH": str(self.path),
               "EN_CN_LT_SOURCE_LANGUAGE": "auto", "EN_CN_LT_TARGET_LANGUAGE": "zh-CN",
               "EN_CN_LT_DISCOVERY_MODE": "directory"}
        with patch.dict(os.environ, env, clear=True):
            return self.klass()

    @staticmethod
    def key(text, kind="menu", context=""):
        encoded = base64.b64encode(context.encode('utf8')).decode('ascii')
        return "\x1e".join(('auto', 'zh-CN', kind, 'renpy-native-v1:ZW5nbGlzaA==:' + encoded, text))

    def save(self, entries, keys):
        self.revision += 1
        self.path.write_text(json.dumps({"version": 5, "revision": self.revision, "entries": entries,
                                         "interfaceMenus": keys}), encoding="utf8")

    def test_only_declared_screen_buttons_reuse_menu_and_refresh_after_edit(self):
        button = self.key("Take camera")
        choice = self.key("Go back")
        ui = self.key("Take camera", "ui")
        self.save({button: "拿相机", choice: "回去"}, [button])
        bridge = self.open()
        self.assertEqual("拿相机", bridge._cached_ui("Take camera"))
        self.assertIsNone(bridge._cached_ui("Go back"))
        self.save({button: "举起相机"}, [button])
        self.assertTrue(force_cache_poll(bridge))
        self.assertEqual("举起相机", bridge._cached_ui("Take camera"))
        self.save({button: "举起相机", ui: "拿起相机"}, [button])
        self.assertTrue(force_cache_poll(bridge))
        self.assertEqual("拿起相机", bridge._cached_ui("Take camera"))
        self.prefs.language = "french"
        self.assertIsNone(bridge._cached_ui("Take camera"))

    def test_ill_typed_or_contextual_keys_are_not_interface_buttons(self):
        choice = self.key("Stay", context="choice:yes")
        story = self.key("Go", "dialogue")
        bad = self.key("Look [player]")
        self.save({choice: "等一下", story: "走吧", bad: "看他"},
                  [choice, story, bad, None, {}, 42, "missing"])
        bridge = self.open()
        self.assertIsNone(bridge._cached_ui("Stay"))
        self.assertIsNone(bridge._cached_ui("Go"))
        self.assertIsNone(bridge._cached_ui("Look [player]"))
        self.assertEqual("走吧", bridge._cached("dialogue", "Go"))

    def test_machine_echo_only_and_no_rewrite_of_saved_ui(self):
        button = self.key("Sync now")
        ui = self.key("Sync now", "ui")
        for quality in (0, 100, 200, None, False):
            payload = {"version": 5, "revision": 1, "interfaceMenus": [button],
                       "entries": {button: "立即同步", ui: "Sync  now"}, "qualities": {ui: quality}}
            self.path.write_text(json.dumps(payload), encoding="utf8")
            bridge = self.open()
            expected = "立即同步" if quality == 0 and quality is not False else "Sync  now"
            self.assertEqual(expected, bridge._cached("ui", "Sync now"))
            self.assertEqual(payload, json.loads(self.path.read_bytes()))

    def test_rendered_button_uses_offline_menu_without_miss(self):
        button = self.key("Show gallery")
        self.save({button: "显示相册"}, [button])
        bridge = self.open()

        class Widget:
            tokenized = False
            mask = None

            def set_text(self, value, scope=None, substitute=False, update=True):
                self.text = [value] if isinstance(value, str) else value
                self.text_parameter = self.text
                return True

            def render(self, *_):
                pass

        Widget.set_text = bridge._make_text_set_text_wrapper(Widget.set_text)
        Widget.render = bridge._make_text_render_wrapper(Widget.render)
        widget = Widget()
        widget.set_text('Show gallery')
        with patch.object(bridge, '_request') as request:
            widget.render(100, 100, 0, 0)
            self.assertEqual(["显示相册"], widget.text)
            request.assert_not_called()
