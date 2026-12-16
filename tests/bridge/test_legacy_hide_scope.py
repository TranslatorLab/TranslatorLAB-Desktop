"""Exercise production initialization with Ren'Py's separate hide dictionaries."""
import base64
import builtins
import json
import os
import sys
import threading
import textwrap
import types
import unittest
from unittest import mock

from test_bridge_static import BRIDGE, embedded_python


class _RecordedThread:
    def __init__(self, target, name):
        self.target = target
        self.name = name
        self.daemon = False
        self.started = False

    def start(self):
        self.started = True


class LegacyHideScopeTests(unittest.TestCase):
    def execute_hidden(self, enabled=False, stripped_queue=False, conflicting_store=False,
                       modern_closure=False, python2_backport=False):
        engine = types.SimpleNamespace(
            config=types.SimpleNamespace(periodic_callbacks=[], gamedir=""),
            game=types.SimpleNamespace(preferences=types.SimpleNamespace(language="english"),
                script=types.SimpleNamespace(translator=types.SimpleNamespace(strings={}, language_translates={}))),
            store=types.SimpleNamespace(),
            is_skipping=lambda: False)
        store = {"__builtins__": builtins, "__name__": "store", "renpy": engine,
                 "player": object()}
        if conflicting_store:
            for name in ("os", "json", "queue", "re", "threading", "_lt_text_types",
                         "_lt_python_dict", "_EnCnLiveTranslatorBridge"):
                store[name] = object()
        before = dict(store)
        hidden = {}
        original_import = builtins.__import__
        backport = types.ModuleType("builtins")

        def import_module(name, *args, **kwargs):
            if python2_backport and name in ("builtins", "__builtin__"):
                return backport if name == "builtins" else builtins
            if stripped_queue and name in ("queue", "Queue"):
                raise ImportError(name)
            return original_import(name, *args, **kwargs)

        environment = {"EN_CN_LT_SOURCE_LANGUAGE": "auto", "EN_CN_LT_TARGET_LANGUAGE": "zh-CN"}
        if enabled:
            environment["EN_CN_LT_PORT"] = "38123"
        with mock.patch.dict(os.environ, environment, clear=True), \
                mock.patch("threading.Thread", _RecordedThread), \
                mock.patch("builtins.__import__", side_effect=import_module):
            body = embedded_python()
            if modern_closure:
                body = ("def _fixture_modern_hide():\n" + textwrap.indent(body, "    ") +
                        "\n    return locals()\n")
            exec(compile(body, str(BRIDGE), "exec"), store, hidden)
            if modern_closure:
                hidden = hidden["_fixture_modern_hide"]()
        self.assertEqual(before, store)
        return store, hidden, hidden["_en_cn_live_translator_bridge"]

    def test_constructor_uses_hidden_imports_and_preserves_game_store(self):
        store, hidden, bridge = self.execute_hidden(conflicting_store=True)
        self.assertEqual(("auto", "zh-CN", False),
                         (bridge.source_language, bridge.target_language, bridge.enabled))
        self.assertIs(bridge.__init__.__globals__, hidden)
        self.assertIs(hidden["renpy"], store["renpy"])
        self.assertIs(hidden["os"], os)
        self.assertIsNot(hidden["os"], store["os"])
        self.assertNotIn("player", hidden)

    def test_python2_backport_does_not_supply_private_builtins(self):
        with mock.patch.object(sys, "version_info", (2, 7, 18)):
            _, hidden, bridge = self.execute_hidden(python2_backport=True)
        self.assertIs(builtins.__dict__, hidden["__builtins__"])
        self.assertIs(builtins.dict, hidden["_lt_python_dict"])
        self.assertEqual("译文", bridge._literal_translation('"译文"'))

    def test_bridge_prefers_lossless_cache_path_and_keeps_legacy_fallback(self):
        _, _, bridge = self.execute_hidden()
        path = r"E:\Example🍀\LiveTranslatorData\translations.json"
        encoded = base64.b64encode(path.encode("utf-8")).decode("ascii")
        with mock.patch.dict(os.environ, {"EN_CN_LT_CACHE_PATH": "legacy.json",
                                          "EN_CN_LT_CACHE_PATH_UTF8": encoded}, clear=True):
            self.assertEqual(path, bridge._read_cache_path())
        with mock.patch.dict(os.environ, {"EN_CN_LT_CACHE_PATH": path}, clear=True):
            self.assertEqual(path, bridge._read_cache_path())

    def test_modern_hide_enclosing_closure_and_private_globals_both_work(self):
        store, hidden, bridge = self.execute_hidden(enabled=True, conflicting_store=True,
                                                   modern_closure=True)
        self.assertIsNot(bridge.__init__.__globals__, store)
        self.assertIs(bridge.__init__.__globals__["os"], os)
        self.assertEqual("译文", bridge._literal_translation('"译文"'))
        self.assertTrue(bridge.thread.started)
        store["renpy"].game.preferences.language = "russian"
        store["renpy"].config.periodic_callbacks[0]()
        self.assertEqual(2, bridge.language_revision)

    def test_enabled_start_and_later_periodic_callback_use_private_globals(self):
        store, hidden, bridge = self.execute_hidden(enabled=True, conflicting_store=True)
        self.assertTrue(bridge.thread.started)
        self.assertTrue(bridge.thread.daemon)
        self.assertEqual("EnCnLiveTranslatorRenPyBridge", bridge.thread.name)
        self.assertEqual([bridge.pump], store["renpy"].config.periodic_callbacks)
        self.assertEqual("english", bridge._native_source_layer())
        del hidden["_en_cn_live_translator_bridge"]
        store["renpy"].game.preferences.language = "russian"
        store["renpy"].config.periodic_callbacks[0]()
        self.assertEqual(2, bridge.language_revision)
        messages = []
        while not bridge.outbound.empty():
            messages.append(bridge.outbound.get_nowait())
        self.assertTrue(any(m.get("type") == "native_language_state" and
                            m.get("language") == "russian" for m in messages))

    def test_nested_hook_and_static_and_class_methods_keep_private_namespace(self):
        unused_store, hidden, bridge = self.execute_hidden()
        self.assertEqual("译文", bridge._literal_translation('"译文"'))
        self.assertEqual({"type": "sample"}, bridge._decode_message(b'{"type":"sample"}'))
        compiled = bridge._compile_ui_numeric_template("Gold: {0}", "金币：{0}")
        self.assertIsNotNone(compiled)
        self.assertEqual("7", compiled[0].match("Gold: 7").group("p0"))
        calls = []
        widget = types.SimpleNamespace()
        wrapped = bridge._make_text_set_text_wrapper(
            lambda *args, **kwargs: calls.append((args, kwargs)) or "done")
        self.assertIs(wrapped.__globals__, hidden)
        self.assertEqual("done", wrapped(widget, "Native text", update=False))
        self.assertEqual("Native text", calls[0][0][1])

    def test_deferred_network_target_resolves_modules_after_hide_execution(self):
        unused_store, hidden, bridge = self.execute_hidden(enabled=True)
        sent = []

        class Connection:
            def settimeout(self, timeout):
                pass

            def sendall(self, data):
                sent.append(json.loads(data.decode("utf-8")))

            def recv(self, size):
                bridge.enabled = False
                return b'{"type":"bridge_reset"}\n'

            def close(self):
                pass

        del hidden["_en_cn_live_translator_bridge"]
        connection = Connection()
        with mock.patch("socket.create_connection", return_value=connection) as connect, \
                mock.patch("select.select", return_value=([connection], [], [])) as poll:
            bridge.thread.target()
        connect.assert_called_once_with(("127.0.0.1", 38123), 2.0)
        poll.assert_called_once_with([connection], [], [], 0.08)
        self.assertEqual("bridge_hello", sent[0]["type"])
        self.assertEqual(os.getpid(), sent[0]["pid"])
        self.assertEqual({"type": "bridge_reset"}, bridge.inbound.get_nowait())

    def test_stripped_queue_fallback_initializes_and_remains_thread_safe(self):
        store, hidden, bridge = self.execute_hidden(stripped_queue=True, conflicting_store=True)
        fifo = bridge.outbound
        self.assertIs(fifo.put.__globals__, hidden)
        with self.assertRaises(hidden["queue"].Empty):
            fifo.get_nowait()
        producers = [threading.Thread(target=lambda key=key:
                     [fifo.put((key, n)) for n in range(100)]) for key in range(4)]
        for producer in producers:
            producer.start()
        for producer in producers:
            producer.join()
        received = [fifo.get_nowait() for unused in range(400)]
        self.assertEqual(400, len(set(received)))
        for key in range(4):
            self.assertEqual(list(range(100)), [n for k, n in received if key == k])
        with self.assertRaises(hidden["queue"].Empty):
            fifo.get_nowait()
        self.assertIsNot(hidden["queue"], store["queue"])


if __name__ == "__main__":
    unittest.main()
