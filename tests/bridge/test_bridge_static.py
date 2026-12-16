import base64
import json
import os
import pathlib
import tempfile
import types
import unittest
from unittest import mock


ROOT = pathlib.Path(__file__).resolve().parents[2]
BRIDGE = ROOT / "bridge" / "renpy8" / "bridge.rpy"
BRIDGE_SERVER = ROOT / "src" / "EnCn.LiveTranslator.Core" / "BridgeServer.cs"


def embedded_python(path=BRIDGE):
    lines = path.read_text(encoding="utf-8").splitlines()
    return "\n".join(line[4:] if line.startswith("    ") else line for line in lines[1:])


def load_bridge_class(path=BRIDGE):
    namespace = {}
    with mock.patch.dict("os.environ", {}, clear=True):
        exec(compile(embedded_python(path), str(path), "exec"), namespace)
    return namespace, namespace["_EnCnLiveTranslatorBridge"]


def cache_key(kind, text, context=None):
    parts = ["en", "zh-CN", kind]
    if context:
        parts.append(context)
    parts.append(text)
    return "\x1e".join(parts)


def write_cache(path, entries, revision=None, padding=0, malformed=False, timestamp_ns=None):
    document = {"version": 2}
    if padding:
        document["padding"] = "x" * padding
    if revision is not None:
        document["revision"] = revision
    document["entries"] = entries
    payload = json.dumps(document, ensure_ascii=False, separators=(",", ":"))
    if malformed:
        payload = payload[:-1] + "!"
    temporary = path.with_name(path.name + ".tmp")
    temporary.write_text(payload, encoding="utf-8")
    os.replace(str(temporary), str(path))
    if timestamp_ns is not None:
        os.utime(str(path), ns=(timestamp_ns, timestamp_ns))


def directory_bridge(cache_path):
    namespace, bridge_type = load_bridge_class()
    with mock.patch.dict(
        "os.environ",
        {
            "EN_CN_LT_PORT": "38123",
            "EN_CN_LT_SOURCE_LANGUAGE": "en",
            "EN_CN_LT_TARGET_LANGUAGE": "zh-CN",
            "EN_CN_LT_CACHE_PATH": str(cache_path),
            "EN_CN_LT_DISCOVERY_MODE": "directory",
        },
        clear=True,
    ):
        bridge = bridge_type()
        bridge.enabled = True
    return namespace, bridge


def force_cache_poll(bridge):
    bridge.next_cache_poll = 0.0
    return bridge._reload_cache_if_changed()


def catalog_pairs(entries):
    return [(entry["kind"], entry["text"]) for entry in entries]


class BridgeStaticTests(unittest.TestCase):
    def test_called_screen_captures_visible_jump_buttons_and_late_text_only(self):
        namespace, bridge_type = load_bridge_class()
        active = types.SimpleNamespace(current=None, shown=None)
        class Screen:
            pass

        class Jump:
            def __init__(self, target):
                self.target = target

        class Text:
            def __init__(self, displayed, parameter, line):
                self.text = [displayed]
                self.text_parameter = [parameter]
                self._location = ("game/choice.rpy", line)
                self._uses_scope = True

            def set_text(self, value, scope=None, substitute=False, update=True):
                self.text = self.text_parameter = [value]
                self._uses_scope = False
                return True

        class Button:
            def __init__(self, text, action):
                self._main = text
                self.action = action

        screen = Screen()
        namespace["renpy"] = types.SimpleNamespace(
            store=types.SimpleNamespace(Jump=Jump),
            display=types.SimpleNamespace(screen=types.SimpleNamespace(
                current_screen=lambda: active.current,
                get_screen=lambda name, layer: active.shown if name == "numbered" else None)),
            predicting=lambda: False, redraw=lambda widget, delay: None)
        with mock.patch.dict(os.environ, {"EN_CN_LT_DISCOVERY_MODE": "directory"}, clear=True):
            bridge = bridge_type()
        bridge.enabled = True
        bridge.ui_text_original_set_text = Text.set_text
        buttons = [Button(Text("1) Stay.", "1) Stay.", 15), Jump("stay")),
                   Button(Text("2) Ask Anna.", "2) Ask [person].", 16), Jump("ask")),
                   Button(Text("3) Leave.", "3) Leave.", 17), Jump("leave"))]
        actions = [button.action for button in buttons]
        render = bridge._make_choice_button_render_wrapper(lambda button: button._main.text[0])

        def show(name):
            active.current = Screen()
            active.shown = screen
            render(buttons[0])
            self.assertEqual({}, bridge.ui_bindings)
            active.current = screen
            for button in buttons:
                render(button)
                bridge._observe_ui_widget(button._main)
            messages = []
            while not bridge.outbound.empty():
                messages.append(bridge.outbound.get_nowait())
            captures = [(row["kind"], row["text"]) for row in messages if row["type"] == "capture"]
            self.assertEqual([("menu", "1) Stay."), ("menu", "2) Ask Anna."), ("menu", "3) Leave.")], captures)
            binding = bridge.ui_bindings[id(buttons[1]._main)]
            bridge.cache[bridge._cache_key("menu", binding["source"], binding["context"])] = "2) 问问安娜。"
            bridge._apply_ui_cache_reload()
            self.assertEqual(["2) 问问安娜。"], buttons[1]._main.text)
            self.assertEqual(["2) Ask [person]."], buttons[1]._main.text_parameter)
            self.assertTrue(buttons[1]._main._uses_scope)
            self.assertEqual(actions, [button.action for button in buttons])
            active.shown = Screen()
            self.assertFalse(bridge._apply_ui_binding(binding, "2) 迟到的译文"))
            return binding

        binding = bridge._make_call_screen_wrapper(show)("numbered")
        self.assertFalse(bridge._apply_ui_binding(binding, "2) 迟到的译文"))
        self.assertEqual({}, bridge.ui_bindings)

    def test_socket_poll_does_not_shorten_write_timeout(self):
        namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.port = 38123
        bridge.local_translation = True
        bridge.outbound.put({"type": "capture", "text": "A line of narration."})
        connection = mock.Mock()

        def receive(size):
            bridge.enabled = False
            return b'{"type":"bridge_reset"}\n'

        connection.recv.side_effect = receive
        with mock.patch.object(namespace["socket"], "create_connection", return_value=connection), \
                mock.patch.object(namespace["select"], "select", return_value=([connection], [], [])) as poll:
            bridge._network_loop()

        connection.settimeout.assert_called_once_with(2.0)
        poll.assert_called_once_with([connection], [], [], 0.01)
        self.assertEqual(2, connection.sendall.call_count)
        self.assertEqual({"type": "bridge_reset"}, bridge.inbound.get_nowait())

    def test_extend_uses_complete_visible_narration_instead_of_the_fragment(self):
        namespace, bridge_type = load_bridge_class()
        namespace["renpy"] = None
        bridge = bridge_type()
        node = type("Say", (), {
            "who": "extend", "what": " The light went out.",
            "filename": "game/story.rpy", "linenumber": 12, "name": None,
        })()
        displayed = "It was getting late.{fast} The light went out."
        entry = bridge._visible_dialogue_entry(node, displayed, None, {})
        self.assertEqual(displayed, entry["text"])
        self.assertIn("story.rpy:12", entry["node_id"])
        node.who = None
        self.assertEqual(node.what, bridge._visible_dialogue_entry(node, displayed, None, {})["text"])

    def test_stripped_python_library_uses_thread_safe_fifo_without_queue_module(self):
        import builtins
        import threading
        original_import = builtins.__import__

        def stripped_import(name, *args, **kwargs):
            if name in ("queue", "Queue"):
                raise ImportError(name)
            return original_import(name, *args, **kwargs)

        with mock.patch("builtins.__import__", side_effect=stripped_import):
            namespace, _ = load_bridge_class()
        queue = namespace["queue"]
        fifo = queue.Queue()
        with self.assertRaises(queue.Empty):
            fifo.get_nowait()
        producers = [threading.Thread(target=lambda key=key: [fifo.put((key, n)) for n in range(300)])
                     for key in range(4)]
        for thread in producers:
            thread.start()
        for thread in producers:
            thread.join()
        values = [fifo.get_nowait() for _ in range(1200)]
        self.assertEqual(1200, len(set(values)))
        for key in range(4):
            self.assertEqual(list(range(300)), [n for k, n in values if k == key])
        with self.assertRaises(queue.Empty):
            fifo.get_nowait()

    def test_embedded_python_compiles(self):
        lines = BRIDGE.read_text(encoding="utf-8").splitlines()
        self.assertEqual("init 999 python hide:", lines[0])
        compile(embedded_python(), str(BRIDGE), "exec")

    def test_embedded_python_compiles_from_relative_crlf_copy(self):
        with tempfile.TemporaryDirectory(prefix="renpy-bridge-crlf-") as temporary:
            copy = pathlib.Path(temporary) / "bridge.rpy"
            source = BRIDGE.read_text(encoding="utf-8").replace("\n", "\r\n")
            copy.write_bytes(source.encode("utf-8"))
            unused_namespace, bridge_type = load_bridge_class(copy)
            self.assertEqual("_EnCnLiveTranslatorBridge", bridge_type.__name__)

    def test_directory_cache_poll_is_quiet_for_legacy_and_late_revision(self):
        for name, revision, padding in (("legacy", None, 0), ("late", 7, 300)):
            with self.subTest(name=name), tempfile.TemporaryDirectory() as temporary:
                path = pathlib.Path(temporary) / "translations.json"
                write_cache(path, {cache_key("dialogue", "A"): "甲"}, revision, padding)
                unused_namespace, bridge = directory_bridge(path)
                with mock.patch.object(
                    bridge, "_read_cache_snapshot", wraps=bridge._read_cache_snapshot
                ) as snapshot_reader:
                    self.assertFalse(force_cache_poll(bridge))
                    self.assertFalse(force_cache_poll(bridge))
                    self.assertEqual(0, snapshot_reader.call_count)

    def test_directory_cache_reload_swaps_fresh_map_and_preserves_last_good(self):
        fixed_time = 1_700_000_000_000_000_000
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            key_a = cache_key("dialogue", "A")
            key_b = cache_key("dialogue", "B")
            write_cache(path, {key_a: "甲一", key_b: "乙一"}, 1, timestamp_ns=fixed_time)
            unused_namespace, bridge = directory_bridge(path)

            mismatch = (
                '{"version":2,"revision":2,"entries":'
                + json.dumps({key_a: "错误快照"}, ensure_ascii=False, separators=(",", ":"))
                + ',"revision":99}'
            )
            temporary_path = path.with_name(path.name + ".tmp")
            temporary_path.write_text(mismatch, encoding="utf-8")
            os.replace(str(temporary_path), str(path))
            os.utime(str(path), ns=(fixed_time, fixed_time))
            self.assertFalse(force_cache_poll(bridge))
            self.assertEqual("甲一", bridge._cached("dialogue", "A"))
            self.assertEqual("乙一", bridge._cached("dialogue", "B"))

            write_cache(path, {key_a: "甲二"}, 2, timestamp_ns=fixed_time)
            self.assertTrue(force_cache_poll(bridge))
            self.assertEqual("甲二", bridge._cached("dialogue", "A"))
            self.assertIsNone(bridge._cached("dialogue", "B"))

            write_cache(path, {key_a: "甲坏"}, 3, malformed=True, timestamp_ns=fixed_time)
            self.assertFalse(force_cache_poll(bridge))
            self.assertEqual("甲二", bridge._cached("dialogue", "A"))
            self.assertIsNone(bridge._cached("dialogue", "B"))

            write_cache(path, {key_a: "甲三"}, 3, timestamp_ns=fixed_time)
            self.assertTrue(force_cache_poll(bridge))
            self.assertEqual("甲三", bridge._cached("dialogue", "A"))

    def test_compiled_literal_cache_alias_matches_visible_ui_without_quotes(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(
                path,
                {
                    cache_key("script", '"Messages"'): '"消息"',
                    cache_key("script", '"Camera"'): "“相机”",
                    cache_key("ui", "Send"): "Send",
                    cache_key("script", '"Send"'): "发送",
                    cache_key("dialogue", '"Call"'): '"打电话"',
                    cache_key("script", '"Unchanged"'): '"Unchanged"',
                },
                revision=1,
            )
            unused_namespace, bridge = directory_bridge(path)

            self.assertEqual("消息", bridge._cached_ui("Messages"))
            self.assertEqual("相机", bridge._cached_ui("Camera"))
            self.assertEqual("发送", bridge._cached_ui("Send"))
            self.assertIsNone(bridge._cached_ui("Call"))
            self.assertIsNone(bridge._cached_ui("Unchanged"))
            self.assertIsNone(bridge._cached_ui('"Messages"'))

    def test_visible_screen_text_uses_cache_and_preserves_dynamic_parameter_state(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(path, {cache_key("ui", "Messages"): "消息"}, revision=1)
            namespace, bridge = directory_bridge(path)

            class Config:
                allow_sysfonts = False

            class Behavior:
                class Input:
                    pass

            class Display:
                behavior = Behavior()

            class FakeRenPy:
                config = Config()
                display = Display()
                redraws = []

                @staticmethod
                def predicting():
                    return False

                @classmethod
                def redraw(cls, widget, delay):
                    cls.redraws.append((widget, delay))

            class Widget:
                tokenized = False
                mask = None

                def __init__(self):
                    self.text = None
                    self.text_parameter = None
                    self.substitute = True
                    self._uses_scope = True

                def set_text(self, text, scope=None, substitute=False, update=True):
                    values = text if isinstance(text, list) else [text]
                    if update and self.text == values:
                        return False
                    self.text_parameter = values
                    self._uses_scope = bool(substitute)
                    if update:
                        self.text = values
                    return True

                def render(self, *unused_args, **unused_kwargs):
                    return "rendered"

            namespace["renpy"] = FakeRenPy()
            Widget.set_text = bridge._make_text_set_text_wrapper(Widget.set_text)
            Widget.render = bridge._make_text_render_wrapper(Widget.render)
            widget = Widget()
            widget.set_text("Messages", {"unused": True}, True, True)
            original_parameter = widget.text_parameter

            self.assertEqual("rendered", widget.render(100, 100, 0, 0))
            self.assertEqual(["消息"], widget.text)
            self.assertIs(original_parameter, widget.text_parameter)
            self.assertTrue(widget.substitute)
            self.assertTrue(widget._uses_scope)
            self.assertEqual(1, len(FakeRenPy.redraws))

            clone = Widget()
            clone.__dict__.update(widget.__dict__)
            clone.render(100, 100, 0, 0)
            self.assertEqual(["消息"], clone.text)
            self.assertIn(id(clone), bridge.ui_bindings)

    def test_visible_ui_miss_is_deduplicated_and_hot_reload_is_generation_safe(self):
        fixed_time = 1_700_000_000_000_000_000
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(path, {}, revision=1, timestamp_ns=fixed_time)
            namespace, bridge = directory_bridge(path)

            class Config:
                allow_sysfonts = False

            class Behavior:
                class Input:
                    pass

            class Display:
                behavior = Behavior()

            class FakeRenPy:
                config = Config()
                display = Display()

                @staticmethod
                def predicting():
                    return False

                @staticmethod
                def redraw(unused_widget, unused_delay):
                    pass

            class Widget:
                tokenized = False
                mask = None

                def __init__(self):
                    self.text = None
                    self.text_parameter = None
                    self.substitute = False
                    self._uses_scope = False
                    self._location = ("game/phone_sms.rpy", 412)

                def set_text(self, text, scope=None, substitute=False, update=True):
                    values = text if isinstance(text, list) else [text]
                    if update and self.text == values:
                        return False
                    self.text_parameter = values
                    self._uses_scope = bool(substitute)
                    if update:
                        self.text = values
                    return True

                def render(self, *unused_args, **unused_kwargs):
                    return None

            namespace["renpy"] = FakeRenPy()
            Widget.set_text = bridge._make_text_set_text_wrapper(Widget.set_text)
            Widget.render = bridge._make_text_render_wrapper(Widget.render)
            bridge._install_hooks = lambda: None
            bridge._queue_next_background_batch = lambda: None
            widget = Widget()
            widget.set_text("First message")
            for unused in range(100):
                widget.render(100, 100, 0, 0)

            miss_path = pathlib.Path(temporary) / "runtime-misses.tsv"
            miss_lines = miss_path.read_text(encoding="utf-8").splitlines()
            self.assertEqual(1, len(miss_lines))
            miss_kind, encoded_text, source_hint = miss_lines[0].split("\t")
            self.assertEqual("ui", miss_kind)
            self.assertEqual("First message", base64.b64decode(encoded_text).decode("utf-8"))
            self.assertEqual("game/phone_sms.rpy:412", source_hint)
            source_path = pathlib.Path(temporary) / "runtime-sources.tsv"
            source_lines = source_path.read_text(encoding="ascii").splitlines()
            self.assertEqual(1, len(source_lines))
            self.assertEqual(
                "game/phone_sms.rpy:412",
                base64.b64decode(source_lines[0]).decode("utf-8"),
            )
            progress_path = pathlib.Path(temporary) / "runtime-progress.tsv"
            progress_lines = progress_path.read_text(encoding="utf-8").splitlines()
            self.assertEqual(1, len(progress_lines))
            version, progress_kind, progress_text, progress_context, progress_location = (
                progress_lines[0].split("\t")
            )
            self.assertEqual("v1", version)
            self.assertEqual("ui", progress_kind)
            self.assertEqual(
                "First message", base64.b64decode(progress_text).decode("utf-8")
            )
            self.assertEqual("", base64.b64decode(progress_context).decode("utf-8"))
            self.assertEqual(
                "game/phone_sms.rpy:412",
                base64.b64decode(progress_location).decode("utf-8"),
            )

            write_cache(
                path, {cache_key("ui", "First message"): "第一条消息"},
                revision=2, timestamp_ns=fixed_time,
            )
            bridge.next_cache_poll = 0.0
            bridge.pump()
            self.assertEqual(["第一条消息"], widget.text)

            write_cache(
                path, {cache_key("ui", "First message"): "第一条成品消息"},
                revision=3, timestamp_ns=fixed_time,
            )
            bridge.next_cache_poll = 0.0
            bridge.pump()
            self.assertEqual(["第一条成品消息"], widget.text)

            widget.set_text("Second message")
            widget.render(100, 100, 0, 0)
            write_cache(
                path, {cache_key("ui", "First message"): "迟到的旧译文"},
                revision=4, timestamp_ns=fixed_time,
            )
            bridge.next_cache_poll = 0.0
            bridge.pump()
            self.assertEqual(["Second message"], widget.text)
            progress_lines = progress_path.read_text(encoding="utf-8").splitlines()
            self.assertEqual(2, len(progress_lines))
            self.assertEqual(
                "Second message",
                base64.b64decode(progress_lines[1].split("\t")[2]).decode("utf-8"),
            )

    def test_runtime_progress_sanitizes_control_locations_and_rotates_before_four_mib(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(path, {}, revision=1)
            unused_namespace, bridge = directory_bridge(path)
            progress_path = pathlib.Path(temporary) / "runtime-progress.tsv"
            progress_path.write_bytes(b"x" * (4 * 1024 * 1024))

            self.assertTrue(
                bridge._record_runtime_progress(
                    "ui", "Rejected", "", "game/bad.rpy:1\nforged"
                )
            )
            self.assertLess(progress_path.stat().st_size, 4 * 1024 * 1024)

            self.assertTrue(
                bridge._record_runtime_progress(
                    "ui", "Current screen", "", "game/safe.rpy:7"
                )
            )
            payload = progress_path.read_text(encoding="ascii").splitlines()
            self.assertEqual(2, len(payload))
            sanitized_fields = payload[0].split("\t")
            self.assertEqual(
                "game/bad.rpy:1 forged",
                base64.b64decode(sanitized_fields[4]).decode("utf-8"),
            )
            fields = payload[1].split("\t")
            self.assertEqual(["v1", "ui"], fields[:2])
            self.assertEqual(
                "Current screen", base64.b64decode(fields[2]).decode("utf-8")
            )
            self.assertEqual(
                "game/safe.rpy:7", base64.b64decode(fields[4]).decode("utf-8")
            )
            self.assertLess(progress_path.stat().st_size, 4 * 1024 * 1024)

    def test_visible_ui_source_is_reported_before_cache_hit_and_deduplicated_by_file(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(path, {cache_key("ui", "Messages"): "消息"}, revision=1)
            namespace, bridge = directory_bridge(path)

            class Behavior:
                class Input:
                    pass

            class Display:
                behavior = Behavior()

            class FakeRenPy:
                display = Display()

                @staticmethod
                def predicting():
                    return False

            class Widget:
                tokenized = False
                mask = None
                text_parameter = None
                substitute = False
                _uses_scope = False

                def __init__(self, text, line):
                    self.text = [text]
                    self._location = ("game/phone_sms.rpy", line)

            namespace["renpy"] = FakeRenPy()
            bridge._observe_ui_widget(Widget("Messages", 100))
            bridge._observe_ui_widget(Widget("消息", 200))

            source_path = pathlib.Path(temporary) / "runtime-sources.tsv"
            source_lines = source_path.read_text(encoding="ascii").splitlines()
            self.assertEqual(1, len(source_lines))
            self.assertEqual(
                "game/phone_sms.rpy:100",
                base64.b64decode(source_lines[0]).decode("utf-8"),
            )
            progress_lines = (
                pathlib.Path(temporary) / "runtime-progress.tsv"
            ).read_text(encoding="utf-8").splitlines()
            self.assertEqual(1, len(progress_lines))
            fields = progress_lines[0].split("\t")
            self.assertEqual(["v1", "ui"], fields[:2])
            self.assertEqual("Messages", base64.b64decode(fields[2]).decode("utf-8"))
            self.assertEqual(
                "game/phone_sms.rpy:100",
                base64.b64decode(fields[4]).decode("utf-8"),
            )

            # A bridge restart reloads the persistent file-level dedup set.
            namespace, restarted = directory_bridge(path)
            namespace["renpy"] = FakeRenPy()
            restarted._observe_ui_widget(Widget("More messages", 300))
            self.assertEqual(
                1,
                len(source_path.read_text(encoding="ascii").splitlines()),
            )

    def test_visible_ui_uses_socket_capture_when_progress_file_write_fails(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(path, {cache_key("ui", "Messages"): "消息"}, revision=1)
            unused_namespace, bridge = directory_bridge(path)

            class Widget:
                pass

            widget = Widget()
            bridge.ui_generations[id(widget)] = {"ref": lambda: widget}
            with mock.patch.object(
                bridge, "_record_runtime_progress", return_value=False
            ), mock.patch.object(bridge, "_report_capture") as capture:
                self.assertTrue(bridge._record_ui_progress_once(
                    widget, 1, "Messages", None, "game/phone.rpy:7"
                ))
                self.assertFalse(bridge._record_ui_progress_once(
                    widget, 1, "Messages", None, "game/phone.rpy:7"
                ))

            capture.assert_called_once_with(
                "ui", "Messages", None, None, None,
                "game/phone.rpy:7", "current-screen"
            )

    def test_directory_mode_heartbeats_visible_misses_each_second_until_cached_or_hidden(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(path, {}, revision=1)
            unused_namespace, bridge = directory_bridge(path)
            now = [100.0]
            bridge._clock = lambda: now[0]

            class Widget:
                def __init__(self):
                    self.text = ["Messages"]

            widget = Widget()
            bridge.current_dialogue = {
                "source": "Still waiting",
                "context": "renpy:label/start/1",
                "speaker_key": "narrator",
                "speaker_display": None,
                "node_id": "renpy:label/start/1",
                "branch_path": "current",
                "next_capture_at": 100.0,
            }
            bridge.ui_bindings[id(widget)] = {
                "ref": lambda: widget,
                "source": "Messages",
                "expected": "Messages",
                "last_seen_at": 100.0,
                "next_capture_at": 100.0,
            }

            with mock.patch.object(bridge, "_report_capture") as capture:
                bridge._heartbeat_visible_untranslated()
                self.assertEqual(2, capture.call_count)
                capture.assert_has_calls([
                    mock.call(
                        "dialogue", "Still waiting", "renpy:label/start/1",
                        "narrator", None, "renpy:label/start/1", "current"
                    ),
                    mock.call(
                        "ui", "Messages", None, None, None,
                        "renpy-visible-ui-heartbeat", "current-screen"
                    ),
                ])

                now[0] = 100.999
                bridge._heartbeat_visible_untranslated()
                self.assertEqual(2, capture.call_count)

                now[0] = 101.0
                bridge._heartbeat_visible_untranslated()
                self.assertEqual(4, capture.call_count)

                bridge.cache = {
                    cache_key(
                        "dialogue", "Still waiting", "renpy:label/start/1"
                    ): "仍在等待",
                    cache_key("ui", "Messages"): "消息",
                }
                bridge.cache_by_text = bridge._build_cache_by_text(bridge.cache)
                now[0] = 102.0
                bridge._heartbeat_visible_untranslated()
                self.assertEqual(4, capture.call_count)

                bridge.cache = {}
                bridge.cache_by_text = {}
                bridge.current_dialogue = None
                bridge.ui_bindings[id(widget)]["last_seen_at"] = 100.0
                now[0] = 103.0
                bridge._heartbeat_visible_untranslated()
                self.assertEqual(4, capture.call_count)

    def test_visible_ui_applies_numeric_templates_with_literal_tags_safely(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(
                path,
                {
                    cache_key("ui", "yesterday at {0}:{1} am"):
                        "昨天 {0}:{1} 上午",
                    cache_key("ui", "Code {0}/{0}"): "代码 {0}/{0}",
                    cache_key("ui", "State: {0}"): "状态：{0}",
                    cache_key(
                        "ui", "{{i}}{0}:{1} PM: End of shift{{/i}}"
                    ): "{{i}}下午 {0}:{1}：下班时间{{/i}}",
                    cache_key("ui", "Broken {0}/{1}"): "损坏 {0}",
                },
                revision=1,
            )
            unused_namespace, bridge = directory_bridge(path)

            self.assertEqual(
                "昨天 8:02 上午",
                bridge._cached_ui("yesterday at 8:02 am"),
            )
            self.assertEqual("代码 42/42", bridge._cached_ui("Code 42/42"))
            self.assertIsNone(bridge._cached_ui("Code 42/43"))
            self.assertIsNone(bridge._cached_ui("State: Ready"))
            self.assertEqual(
                "{i}下午 8:02：下班时间{/i}",
                bridge._cached_ui("{i}8:02 PM: End of shift{/i}"),
            )
            self.assertIsNone(bridge._cached_ui("Broken 1/2"))

    def test_ui_observer_skips_input_prediction_and_reassembles_alpha_typewriter(self):
        namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        self.assertEqual(
            "Complete sentence",
            bridge._ui_logical_source("Complete{alpha=0} sentence{/alpha}"),
        )
        self.assertIsNone(
            bridge._ui_logical_source("{alpha=0}Complete sentence{/alpha}")
        )
        self.assertFalse(bridge._eligible_ui_text("https://example.com/file.png"))
        self.assertFalse(bridge._eligible_ui_text("0123456789abcdef0123456789abcdef"))
        self.assertFalse(bridge._eligible_ui_text("@bedroombattle"))
        self.assertFalse(bridge._eligible_ui_text("118.7K"))
        self.assertTrue(bridge._eligible_ui_text("Settings"))

        bridge._store_cached("ui", "Finally. My paycheck.", "终于。我的工资。")
        self.assertEqual(
            "{i}终于。我的工资。{/i}",
            bridge._cached_ui("{i}Finally. My paycheck.{/i}"),
        )
        bridge._store_cached(
            "ui", "Pay {b}now{/b}.", "现在{b}付款{/b}。")
        self.assertEqual(
            "{i}现在{b}付款{/b}。{/i}",
            bridge._cached_ui("{i}Pay {b}now{/b}.{/i}"),
        )
        bridge._store_cached("ui", "Keep {b}this{/b}.", "不要丢标签。")
        self.assertIsNone(bridge._cached_ui("{i}Keep {b}this{/b}.{/i}"))

        self.assertIsNone(bridge._ui_display("{i}Hello{/i}", "你好"))
        self.assertEqual("{i}你好{/i}", bridge._ui_display("{i}Hello{/i}", "{i}你好{/i}"))
        self.assertIsNone(bridge._ui_display("Hello", "你好 {b"))
        self.assertIsNone(bridge._ui_display("Hello", "你好 }"))
        self.assertIsNone(
            bridge._ui_display(
                "Complete sentence", "完整句子",
                "Complete{alpha=0} sentence{/alpha}",
            )
        )

        class Behavior:
            class Input:
                pass

        class Display:
            behavior = Behavior()

        class FakeRenPy:
            display = Display()

            @staticmethod
            def predicting():
                return False

        class Widget:
            text = ["Dialogue line"]
            tokenized = False
            mask = None

        namespace["renpy"] = FakeRenPy()
        bridge.directory_mode = True
        widget = Widget()
        bridge.current_dialogue = {"widget": widget}
        bridge._observe_ui_widget(widget)
        self.assertEqual({}, bridge.ui_bindings)

        class Predict:
            predicting = True

        class PredictDisplay:
            behavior = Behavior()
            predict = Predict()

        class FakeRenPyWithoutPredictingExport:
            display = PredictDisplay()

        namespace["renpy"] = FakeRenPyWithoutPredictingExport()
        self.assertTrue(bridge._ui_predicting())

        class LocatedWidget:
            _location = (r"E:\Games\Phone\game\phone_email.rpy", 77)

        self.assertEqual(
            "game/phone_email.rpy:77",
            bridge._ui_source_hint(LocatedWidget()),
        )
        LocatedWidget._location = ("game/phone_email.rpyc", 0)
        self.assertEqual("game/phone_email.rpyc", bridge._ui_source_hint(LocatedWidget()))
        LocatedWidget._location = ("game/phone_email.txt", 4)
        self.assertIsNone(bridge._ui_source_hint(LocatedWidget()))

    def test_directory_cache_pump_updates_only_current_dialogue_widget(self):
        fixed_time = 1_700_000_000_000_000_000
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(path, {}, 1, timestamp_ns=fixed_time)
            namespace, bridge = directory_bridge(path)

            class Widget:
                def __init__(self):
                    self.values = []
                    self.text = ["Current"]

                def set_text(self, value, substitute=False, update=False):
                    self.values.append(value)
                    self.text = [value]
                    return True

            class FakeRenPy:
                @staticmethod
                def redraw(unused_widget, unused_delay):
                    pass

            namespace["renpy"] = FakeRenPy()
            bridge._install_hooks = lambda: None
            bridge._queue_next_background_batch = lambda: None
            bridge._clock = lambda: 1.0
            old_widget = Widget()
            current_widget = Widget()
            dialogue_context = "renpy:label/start/1"
            bridge.current_dialogue = {
                "source": "Current", "context": dialogue_context, "widget": current_widget,
                "stable_since": 0.0, "requested": False,
                "retry_not_before": 0.0, "translation_applied": False,
                "expected_display": "Current", "translation": None,
            }

            write_cache(
                path, {cache_key("dialogue", "Old"): "旧译"}, 2,
                timestamp_ns=fixed_time,
            )
            bridge.next_cache_poll = 0.0
            bridge.pump()
            self.assertEqual([], old_widget.values)
            self.assertEqual([], current_widget.values)
            self.assertEqual("旧译", bridge._cached("dialogue", "Old"))

            write_cache(
                path, {cache_key("dialogue", "Current", dialogue_context): "微软草稿"}, 3,
                timestamp_ns=fixed_time,
            )
            bridge.next_cache_poll = 0.0
            bridge.pump()
            self.assertEqual([], old_widget.values)
            self.assertEqual(["微软草稿"], current_widget.values)

            write_cache(
                path, {cache_key("dialogue", "Current", dialogue_context): "Codex 成品"}, 4,
                timestamp_ns=fixed_time,
            )
            bridge.next_cache_poll = 0.0
            bridge.pump()
            self.assertEqual(["微软草稿", "Codex 成品"], current_widget.values)

            current_widget.text = ["Next line"]
            write_cache(
                path, {cache_key("dialogue", "Current", dialogue_context): "迟到成品"}, 5,
                timestamp_ns=fixed_time,
            )
            bridge.next_cache_poll = 0.0
            bridge.pump()
            self.assertEqual(["微软草稿", "Codex 成品"], current_widget.values)
            self.assertTrue(bridge.current_dialogue["binding_stale"])

    def test_directory_cache_same_menu_object_caption_change_is_stale_safe(self):
        fixed_time = 1_700_000_000_000_000_000
        with tempfile.TemporaryDirectory() as temporary:
            path = pathlib.Path(temporary) / "translations.json"
            write_cache(path, {}, 1, timestamp_ns=fixed_time)
            namespace, bridge = directory_bridge(path)

            class FakeRenPy:
                restarted = 0

                @classmethod
                def restart_interaction(cls):
                    cls.restarted += 1

            class Entry:
                def __init__(self):
                    self.caption = "Old caption"
                    self.action = object()

            namespace["renpy"] = FakeRenPy()
            bridge._install_hooks = lambda: None
            bridge._queue_next_background_batch = lambda: None
            bridge._clock = lambda: 0.0
            entry = Entry()
            items = [entry]
            bridge._prepare_menu(items)
            entry.caption = "New caption"
            bridge._prepare_menu(items)

            write_cache(
                path, {cache_key("menu", "Old caption"): "旧标题译文"}, 2,
                timestamp_ns=fixed_time,
            )
            bridge.next_cache_poll = 0.0
            bridge.pump()
            self.assertEqual("New caption", entry.caption)
            self.assertEqual(0, FakeRenPy.restarted)

            write_cache(
                path, {cache_key("menu", "New caption"): "新标题译文"}, 3,
                timestamp_ns=fixed_time,
            )
            bridge.next_cache_poll = 0.0
            bridge.pump()
            self.assertEqual("新标题译文", entry.caption)
            self.assertEqual(1, FakeRenPy.restarted)

    def test_directory_mode_only_uses_exact_cache_and_records_deduplicated_misses(self):
        unused_namespace, bridge_type = load_bridge_class()
        with tempfile.TemporaryDirectory(prefix="renpy-directory-cache-") as temporary:
            cache_path = pathlib.Path(temporary) / "translations.json"
            cache_path.write_text(
                json.dumps(
                    {
                        "version": 2,
                        "entries": {
                            "\x1e".join(
                                ["en", "zh-CN", "dialogue", "Known line"]
                            ): "已知对白"
                        },
                    }
                ),
                encoding="utf-8",
            )
            miss_path = pathlib.Path(temporary) / "runtime-misses.tsv"
            miss_path.write_text(
                "dialogue\t"
                + base64.b64encode(b"Missing line").decode("ascii")
                + "\tprior-run\n",
                encoding="utf-8",
            )
            with mock.patch.dict(
                "os.environ",
                {
                    "EN_CN_LT_PORT": "38123",
                    "EN_CN_LT_CACHE_PATH": str(cache_path),
                    "EN_CN_LT_DISCOVERY_MODE": "directory",
                },
                clear=True,
            ):
                bridge = bridge_type()
                bridge.enabled = True

            self.assertEqual(
                "已知对白",
                bridge._cached("dialogue", "Known line", "any/runtime/context"),
            )
            self.assertIsNone(
                bridge._request(
                    "dialogue",
                    "Missing line",
                    "runtime-context",
                    node_id="game/script.rpy:42",
                )
            )
            self.assertIsNone(
                bridge._request(
                    "dialogue",
                    "Missing line",
                    "another-context",
                    node_id="game/script.rpy:99",
                )
            )
            self.assertTrue(bridge.outbound.empty())
            bridge._start_static_script_scan()
            self.assertTrue(bridge.background_started)
            self.assertTrue(bridge.outbound.empty())

            lines = miss_path.read_text(encoding="utf-8").splitlines()
            self.assertEqual(1, len(lines))
            kind, encoded, source = lines[0].split("\t")
            self.assertEqual("dialogue", kind)
            self.assertEqual("Missing line", base64.b64decode(encoded).decode("utf-8"))
            self.assertEqual("prior-run", source)

    def test_bridge_stays_bounded_and_contains_the_three_queue_controls(self):
        source = BRIDGE.read_text(encoding="utf-8")
        self.assertIn('"dialogue"', source)
        self.assertIn('"menu"', source)
        self.assertIn("display_say", source)
        self.assertIn("display_menu", source)
        self.assertIn("self.stable_delay = 0.02 if self.local_translation else 0.1", source)
        self.assertIn("self.background_batch_limit = 600", source)
        self.assertIn("self.background_refill_low_watermark = 450", source)
        self.assertIn("_queue_next_background_batch", source)
        retired_provider_name = "gemi" + "ni"
        self.assertNotIn(retired_provider_name, source.lower())
        self.assertNotIn("_" + retired_provider_name, source.lower())
        self.assertNotIn("_read_is_skipping", source)
        self.assertIn('"pid": os.getpid()', source)
        self.assertIn('"priority": priority', source)
        self.assertIn('"type": "translation_applied"', source)

    def test_controller_rejects_long_context_but_truncates_advisory_metadata(self):
        source = BRIDGE_SERVER.read_text(encoding="utf-8")
        for declaration in (
            "MaximumContextLength = 2_048",
            "MaximumSpeakerKeyLength = 128",
            "MaximumSpeakerDisplayLength = 256",
            "MaximumNodeIdLength = 256",
            "MaximumBranchPathLength = 256",
        ):
            self.assertIn(declaration, source)
        self.assertIn("ExceedsLength(lookup.Context, MaximumContextLength)", source)
        for field in ("SpeakerKey", "SpeakerDisplay", "NodeId", "BranchPath"):
            self.assertNotIn("ExceedsLength(lookup.{}, Maximum".format(field), source)
            self.assertIn("lookup.{} = TruncateMetadata(".format(field), source)
        self.assertIn("preserveTail: false", source)
        self.assertIn("preserveTail: true", source)
        self.assertIn('const string truncationMarker = ".../";', source)

    def test_derived_metadata_paths_are_bounded_and_keep_a_readable_tail(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        exact = "x" * 256
        self.assertEqual(exact, bridge._bounded_path(exact))
        shared_tail = "/scene/choice:999"
        first = bridge._bounded_path(("first/" * 100) + shared_tail)
        second = bridge._bounded_path(("second/" * 100) + shared_tail)
        self.assertNotEqual(first, second)
        self.assertTrue(first.endswith(shared_tail))
        self.assertTrue(second.endswith(shared_tail))

        path = "current"
        for index in range(500):
            path = bridge._derive_path(path, "/if:" + str(index))
            self.assertLessEqual(len(path), 256)
        self.assertTrue(path.startswith("...["))
        self.assertTrue(path.endswith("/if:499"))

        node = type("Say", (object,), {})()
        node.filename = "game/" + ("very-long-directory/" * 30) + "scene.rpy"
        node.linenumber = 42
        node.name = "long-scene"
        node_id = bridge._node_id(node, suffix="#say")
        self.assertEqual(256, len(node_id))
        self.assertTrue(node_id.startswith("...["))
        self.assertTrue(node_id.endswith("scene.rpy:42:long-scene#say"))
        self.assertNotIn("branch_path +", BRIDGE.read_text(encoding="utf-8"))

    def test_renpy7_builtin_callback_list_is_registered_from_revertable_context(self):
        namespace, bridge_type = load_bridge_class()

        class RevertableList(list):
            pass

        class Config:
            periodic_callbacks = []

        class FakeRenPy:
            config = Config()

        class FakeThread:
            def __init__(self, target, name):
                self.target = target
                self.name = name
                self.daemon = False

            def start(self):
                pass

        namespace["renpy"] = FakeRenPy()
        namespace["list"] = RevertableList
        bridge = bridge_type()
        bridge.enabled = True

        with mock.patch.object(namespace["threading"], "Thread", FakeThread):
            bridge.start()

        self.assertIn(bridge.pump, Config.periodic_callbacks)
        self.assertIsNotNone(bridge.thread)

    def test_renpy7_accepts_builtin_json_dict_and_loads_builtin_cache(self):
        class RevertableDict(dict):
            pass

        class RevertableList(list):
            pass

        namespace = {
            "dict": RevertableDict,
            "list": RevertableList,
        }
        with mock.patch.dict("os.environ", {}, clear=True):
            exec(compile(embedded_python(), str(BRIDGE), "exec"), namespace)
        bridge_type = namespace["_EnCnLiveTranslatorBridge"]

        decoded = bridge_type._decode_message(
            b'{"type":"translation","id":"1","kind":"dialogue",'
            b'"text":"Hello","translation":"\\u4f60\\u597d"}'
        )
        self.assertIs(type(decoded), dict)
        self.assertFalse(isinstance(decoded, RevertableDict))
        self.assertEqual("你好", decoded["translation"])

        with tempfile.TemporaryDirectory() as temporary:
            cache_path = pathlib.Path(temporary) / "translations.json"
            cache_path.write_text(
                json.dumps({"entries": {"cached-key": "缓存译文"}}, ensure_ascii=False),
                encoding="utf-8",
            )
            with mock.patch.dict(
                "os.environ",
                {"EN_CN_LT_CACHE_PATH": str(cache_path)},
                clear=True,
            ):
                bridge = bridge_type()
                bridge.enabled = True

        self.assertEqual({"cached-key": "缓存译文"}, bridge.cache)

    def test_cached_dialogue_is_replaced_before_first_display(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.cache[bridge._cache_key("dialogue", "Hello")] = "你好"
        shown = []

        def show(who, what):
            shown.append((who, what))
            return object()

        bridge._make_show_wrapper(show)("Anna", "Hello")

        self.assertEqual([("Anna", "你好")], shown)
        self.assertTrue(bridge.current_dialogue["requested"])
        self.assertTrue(bridge.current_dialogue["translation_applied"])

    def test_hotfix_reset_requeues_unfinished_work_without_losing_the_game_state(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.inflight["old-key"] = "old-request"
        bridge.request_keys["old-request"] = "old-key"
        bridge.background_pending_ids.add("old-request")
        bridge.current_dialogue = {"requested": True, "id": "dialogue-request"}
        bridge.menu_waiting["menu-key"] = {"requested": True, "id": "menu-request"}
        bridge.background_started = True
        bridge.background_cursor = 123
        requeued = []
        bridge._queue_next_background_batch = lambda: requeued.append(True)

        bridge._apply_message({"type": "bridge_reset"})

        self.assertEqual({}, bridge.inflight)
        self.assertEqual({}, bridge.request_keys)
        self.assertEqual(set(), bridge.background_pending_ids)
        self.assertEqual(
            {"requested": False, "id": None, "retry_not_before": 0.0},
            bridge.current_dialogue,
        )
        self.assertEqual(False, bridge.menu_waiting["menu-key"]["requested"])
        self.assertIsNone(bridge.menu_waiting["menu-key"]["id"])
        self.assertEqual(0, bridge.background_cursor)
        self.assertEqual([True], requeued)

    def test_visible_dialogue_reuses_the_catalog_request_until_a_real_result_arrives(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        now = [0.0]
        bridge._clock = lambda: now[0]

        catalog_request = bridge._request("dialogue", "Same line")
        now[0] = 3600.0
        visible_request = bridge._request("dialogue", "Same line")

        self.assertEqual(catalog_request, visible_request)
        self.assertEqual(1, bridge.sequence)
        self.assertEqual(1, bridge.outbound.qsize())

    def test_live_request_promotes_matching_background_inflight_without_duplicate_lookup(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True

        background_id = bridge._request(
            "dialogue", "Same line", "renpy:line", priority="background")
        lookup = bridge.outbound.get_nowait()
        live_id = bridge._request(
            "dialogue", "Same line", "renpy:line", priority="live")
        promotion = bridge.outbound.get_nowait()

        self.assertEqual(background_id, live_id)
        self.assertEqual("lookup", lookup["type"])
        self.assertEqual("background", lookup["priority"])
        self.assertEqual("lookup_priority", promotion["type"])
        self.assertEqual(background_id, promotion["id"])
        self.assertEqual("live", promotion["priority"])
        self.assertEqual("live", bridge.request_entries[background_id]["priority"])
        self.assertTrue(bridge.outbound.empty())

    def test_renpy_802_tuple_current_resolves_to_static_node_and_hits_background_cache(self):
        namespace, bridge_type = load_bridge_class()

        class Node:
            pass

        class Say(Node):
            pass

        node = Say()
        node.what = "Dreams are weird."
        node.who = None
        node.filename = "game/script.rpy"
        node.linenumber = 42
        node.name = ("game/script.rpy", 42)
        current_name = ("game/script.rpy", 42)

        class Context:
            current = current_name

        class Script:
            all_stmts = [node]
            lookups = []

            @classmethod
            def lookup(cls, name):
                cls.lookups.append(name)
                return node if name == current_name else None

        class Game:
            script = Script()

            @staticmethod
            def context():
                return Context()

        class Ast:
            pass

        Ast.Node = Node

        class FakeRenPy:
            ast = Ast()
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_batch_limit = 0
        background = bridge._build_background_catalog(
            node, node.what, include_fallback=False)[0]
        request_id = bridge._request(
            background["kind"], background["text"], background["context"],
            background.get("speaker_key"), background.get("speaker_display"),
            background.get("node_id"), background.get("branch_path"),
            "background")
        bridge.outbound.get_nowait()
        bridge._apply_message({
            "type": "translation", "id": request_id,
            "kind": "dialogue", "text": node.what,
            "context": background["context"], "translation": "梦境真奇怪。",
        })
        cached_ack = bridge.outbound.get_nowait()
        shown = []
        bridge._start_background_prefetch = lambda *unused: None
        bridge._make_show_wrapper(
            lambda who, what: shown.append((who, what)))(None, node.what)
        capture = bridge.outbound.get_nowait()
        applied_ack = bridge.outbound.get_nowait()

        self.assertIs(node, bridge._current_ast_node())
        self.assertEqual([current_name, current_name], Script.lookups[-2:])
        self.assertEqual(background["node_id"], bridge.current_dialogue["node_id"])
        self.assertEqual(background["context"], bridge.current_dialogue["context"])
        self.assertEqual([(None, "梦境真奇怪。")], shown)
        self.assertEqual("translation_applied", cached_ack["type"])
        self.assertEqual("unbound", cached_ack["status"])
        self.assertEqual("cache", cached_ack["reason"])
        self.assertEqual("capture", capture["type"])
        self.assertEqual(("applied", "cache"), (
            applied_ack["status"], applied_ack["reason"]))

    def test_successful_live_response_applies_once_and_acknowledges_real_update(self):
        namespace, bridge_type = load_bridge_class()

        class Widget:
            calls = 0

            def set_text(self, value, substitute=False, update=False):
                self.calls += 1
                self.value = value
                return True

        class FakeRenPy:
            @staticmethod
            def redraw(widget, delay):
                pass

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_batch_limit = 0
        widget = Widget()
        request_id = bridge._request("dialogue", "Hello", "renpy:line")
        bridge.outbound.get_nowait()
        bridge.current_dialogue = {
            "source": "Hello", "context": "renpy:line", "widget": widget,
            "stable_since": 0.0, "requested": True,
            "translation_applied": False,
        }
        bridge._apply_message({
            "type": "translation", "id": request_id, "kind": "dialogue",
            "text": "Hello", "context": "renpy:line", "translation": "你好",
        })
        ack = bridge.outbound.get_nowait()
        bridge._submit_stable_text()

        self.assertEqual(1, widget.calls)
        self.assertTrue(bridge.current_dialogue["translation_applied"])
        self.assertEqual("translation_applied", ack["type"])
        self.assertEqual("applied", ack["status"])
        self.assertEqual("applied", ack["reason"])
        self.assertEqual((1, 1, 0), (ack["applied"], ack["total"], ack["failed"]))

    def test_late_live_dialogue_response_cannot_overwrite_advanced_widget(self):
        namespace, bridge_type = load_bridge_class()

        class Widget:
            def __init__(self):
                self.text = ["Next line"]
                self.calls = 0

            def set_text(self, value, substitute=False, update=False):
                self.calls += 1
                self.text = [value]
                return True

        namespace["renpy"] = type(
            "FakeRenPy",
            (),
            {"redraw": staticmethod(lambda unused_widget, unused_delay: None)},
        )()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_batch_limit = 0
        request_id = bridge._request("dialogue", "Hello", "renpy:line")
        bridge.outbound.get_nowait()
        widget = Widget()
        bridge.current_dialogue = {
            "source": "Hello", "context": "renpy:line", "widget": widget,
            "stable_since": 0.0, "requested": True,
            "translation_applied": False, "translation": None,
            "expected_display": "Hello",
        }

        bridge._apply_message({
            "type": "translation", "id": request_id, "kind": "dialogue",
            "text": "Hello", "context": "renpy:line", "translation": "你好",
        })
        ack = bridge.outbound.get_nowait()

        self.assertEqual(["Next line"], widget.text)
        self.assertEqual(0, widget.calls)
        self.assertEqual(("unbound", "stale"), (ack["status"], ack["reason"]))
        self.assertFalse(ack["retryable"])
        self.assertTrue(bridge.current_dialogue["binding_stale"])
        self.assertEqual("你好", bridge._cached("dialogue", "Hello", "renpy:line"))

    def test_failed_live_apply_reports_reason_and_retries_cached_translation(self):
        namespace, bridge_type = load_bridge_class()

        class WorkingWidget:
            def __init__(self):
                self.calls = 0

            def set_text(self, value, substitute=False, update=False):
                self.calls += 1
                return True

        class FakeRenPy:
            @staticmethod
            def redraw(widget, delay):
                pass

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_batch_limit = 0
        request_id = bridge._request("dialogue", "Hello", "renpy:line")
        bridge.outbound.get_nowait()
        bridge.current_dialogue = {
            "source": "Hello", "context": "renpy:line", "widget": None,
            "stable_since": 0.0, "requested": True,
            "translation_applied": False,
        }
        bridge._apply_message({
            "type": "translation", "id": request_id, "kind": "dialogue",
            "text": "Hello", "context": "renpy:line", "translation": "你好",
        })
        failed_ack = bridge.outbound.get_nowait()
        self.assertEqual("failed", failed_ack["status"])
        self.assertEqual("widget_missing", failed_ack["reason"])
        self.assertTrue(failed_ack["retryable"])
        self.assertFalse(bridge.current_dialogue["translation_applied"])

        widget = WorkingWidget()
        bridge.current_dialogue["widget"] = widget
        bridge._submit_stable_text()
        recovered_ack = bridge.outbound.get_nowait()
        self.assertEqual(1, widget.calls)
        self.assertTrue(bridge.current_dialogue["translation_applied"])
        self.assertEqual("applied", recovered_ack["status"])
        self.assertEqual("applied", recovered_ack["reason"])

    def test_apply_ack_distinguishes_response_mismatch_and_set_text_failure(self):
        namespace, bridge_type = load_bridge_class()

        class DecliningWidget:
            @staticmethod
            def set_text(value, substitute=False, update=False):
                return False

        class FakeRenPy:
            @staticmethod
            def redraw(widget, delay):
                pass

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_batch_limit = 0
        mismatch_id = bridge._request("dialogue", "Hello", "renpy:right")
        bridge.outbound.get_nowait()
        bridge._apply_message({
            "type": "translation", "id": mismatch_id, "kind": "dialogue",
            "text": "Hello", "context": "renpy:wrong", "translation": "错误",
        })
        mismatch_ack = bridge.outbound.get_nowait()
        self.assertEqual(("failed", "mismatch"), (
            mismatch_ack["status"], mismatch_ack["reason"]))
        self.assertFalse(mismatch_ack["retryable"])
        self.assertIn(mismatch_id, bridge.request_keys)

        failing_id = bridge._request("dialogue", "Another", "renpy:another")
        bridge.outbound.get_nowait()
        bridge.current_dialogue = {
            "source": "Another", "context": "renpy:another",
            "widget": DecliningWidget(), "translation_applied": False,
        }
        bridge._apply_message({
            "type": "translation", "id": failing_id, "kind": "dialogue",
            "text": "Another", "context": "renpy:another", "translation": "另一句",
        })
        failed_ack = bridge.outbound.get_nowait()
        self.assertEqual(("failed", "set_text_failed"), (
            failed_ack["status"], failed_ack["reason"]))
        self.assertTrue(failed_ack["retryable"])
        self.assertFalse(bridge.current_dialogue["translation_applied"])

    def test_failed_visible_dialogue_waits_then_submits_again(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        now = [10.0]
        bridge._clock = lambda: now[0]
        request_id = bridge._request("dialogue", "Try again", "renpy:line")
        bridge.outbound.get_nowait()
        bridge.current_dialogue = {
            "source": "Try again", "context": "renpy:line",
            "stable_since": 0.0, "requested": True, "id": request_id,
            "translation_applied": False,
        }

        bridge._apply_message({
            "type": "translation_failed", "id": request_id,
            "kind": "dialogue", "text": "Try again", "context": "renpy:line",
        })
        self.assertFalse(bridge.current_dialogue["requested"])
        self.assertEqual(15.0, bridge.current_dialogue["retry_not_before"])

        now[0] = 14.9
        bridge._submit_stable_text()
        self.assertTrue(bridge.outbound.empty())
        now[0] = 15.0
        bridge._submit_stable_text()
        self.assertEqual(1, bridge.outbound.qsize())
        self.assertTrue(bridge.current_dialogue["requested"])
        self.assertNotEqual(request_id, bridge.current_dialogue["id"])

    def test_failed_visible_menu_keeps_entries_and_retries_after_delay(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        now = [20.0]
        bridge._clock = lambda: now[0]
        context = "renpy:menu"
        request_id = bridge._request("menu", "Choose", context)
        bridge.outbound.get_nowait()
        key = bridge._cache_key("menu", "Choose", context)
        action = object()
        bridge.menu_waiting[key] = {
            "source": "Choose", "context": context, "stable_since": 0.0,
            "requested": True, "id": request_id,
            "entries": {1: (object(), action)},
        }

        bridge._apply_message({
            "type": "translation_failed", "id": request_id,
            "kind": "menu", "text": "Choose", "context": context,
        })
        self.assertIn(key, bridge.menu_waiting)
        self.assertEqual(action, bridge.menu_waiting[key]["entries"][1][1])
        now[0] += bridge.failed_retry_delay
        bridge._submit_stable_text()
        self.assertTrue(bridge.menu_waiting[key]["requested"])
        self.assertNotEqual(request_id, bridge.menu_waiting[key]["id"])
        self.assertEqual(1, bridge.outbound.qsize())

    def test_visible_dialogue_can_still_bootstrap_at_most_600_catalog_entries(self):
        namespace, bridge_type = load_bridge_class()

        Say = type("Say", (object,), {})
        Current = type("Python", (object,), {})
        current_node = Current()
        nodes = [current_node]
        for index in range(605):
            node = Say()
            node.name = "say-{}".format(index)
            node.what = "Future {}".format(index)
            nodes.append(node)

        class Context:
            current = "current"

        class Script:
            all_stmts = nodes

            @staticmethod
            def lookup(unused_name):
                return current_node

        class Game:
            script = Script()

            @staticmethod
            def context():
                return Context()

        class FakeRenPy:
            game = Game()

            @staticmethod
            def is_skipping():
                return False

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        requested = []
        bridge._request = lambda kind, text, *metadata: requested.append((kind, text)) or str(len(requested))

        bridge._make_show_wrapper(lambda who, what: object())("Anna", "Current")

        self.assertEqual(("dialogue", "Current"), requested[0])
        self.assertEqual(600, len(requested))
        self.assertEqual(("dialogue", "Future 598"), requested[-1])

    def test_bridge_reset_starts_static_scan_without_waiting_for_dialogue(self):
        namespace, bridge_type = load_bridge_class()

        Say = type("Say", (object,), {})
        nodes = []
        for index in range(605):
            node = Say()
            node.name = "say-{}".format(index)
            node.what = "Static {}".format(index)
            node.who = None
            node.next = None
            nodes.append(node)

        class Script:
            all_stmts = nodes

        class Game:
            script = Script()

            @staticmethod
            def context():
                raise RuntimeError("No dialogue context exists yet")

        class FakeRenPy:
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        requested = []
        bridge._request = lambda kind, text, *metadata: requested.append((kind, text)) or str(len(requested))

        bridge._apply_message({"type": "bridge_reset"})

        self.assertIsNone(bridge.current_dialogue)
        self.assertTrue(bridge.background_started)
        self.assertEqual(605, len(bridge.background_entries))
        self.assertEqual(600, len(requested))
        self.assertEqual(("dialogue", "Static 0"), requested[0])
        self.assertEqual(("dialogue", "Static 599"), requested[-1])
        statuses = [bridge.outbound.get_nowait(), bridge.outbound.get_nowait()]
        self.assertTrue(all(status["type"] == "bridge_status" for status in statuses))
        self.assertIn("无需等待对白", statuses[0]["text"])
        self.assertIn("已扫描 605 条", statuses[1]["text"])

    def test_background_window_refills_at_low_watermark_without_exceeding_six_hundred(self):
        namespace, bridge_type = load_bridge_class()
        Say = type("Say", (object,), {})
        nodes = []
        for index in range(1205):
            node = Say()
            node.what = "Line {}".format(index)
            nodes.append(node)

        class Script:
            all_stmts = nodes

        class Game:
            script = Script()

        class FakeRenPy:
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        now = [100.0]
        bridge._clock = lambda: now[0]
        bridge._start_background_prefetch(nodes[0], "Line 0")

        self.assertEqual(600, bridge.background_cursor)
        self.assertEqual(600, len(bridge.background_pending_ids))

        initial_pending = list(bridge.background_pending_ids)
        for request_id in initial_pending[:149]:
            key = bridge.request_keys[request_id]
            parts = key.split("\x1e")
            bridge._apply_message({
                "type": "translation",
                "id": request_id,
                "kind": parts[2],
                "text": parts[-1],
                "context": parts[3] if len(parts) == 5 else None,
                "translation": "译 " + parts[-1],
            })
        self.assertEqual(600, bridge.background_cursor)
        self.assertEqual(451, len(bridge.background_pending_ids))

        request_id = initial_pending[149]
        key = bridge.request_keys[request_id]
        parts = key.split("\x1e")
        bridge._apply_message({
            "type": "translation",
            "id": request_id,
            "kind": parts[2],
            "text": parts[-1],
            "context": parts[3] if len(parts) == 5 else None,
            "translation": "译 " + parts[-1],
        })
        self.assertEqual(750, bridge.background_cursor)
        self.assertEqual(600, len(bridge.background_pending_ids))

        def finish_current_batch():
            pending = list(bridge.background_pending_ids)
            for request_id in pending:
                key = bridge.request_keys[request_id]
                parts = key.split("\x1e")
                kind, text = parts[2], parts[-1]
                context = parts[3] if len(parts) == 5 else None
                bridge._apply_message({
                    "type": "translation",
                    "id": request_id,
                    "kind": kind,
                    "text": text,
                    "context": context,
                    "translation": "译 " + text,
                })

        finish_current_batch()
        self.assertEqual(1205, bridge.background_cursor)

        for request_id in list(bridge.background_pending_ids):
            entry = bridge.request_entries[request_id]
            if entry["text"] in {"Line 1200", "Line 1201", "Line 1202", "Line 1203", "Line 1204"}:
                continue
            bridge._apply_message({
                "type": "translation",
                "id": request_id,
                "kind": entry["kind"],
                "text": entry["text"],
                "context": entry.get("context"),
                "translation": "译 " + entry["text"],
            })
            self.assertLessEqual(len(bridge.background_pending_ids), 600)
        self.assertEqual(5, len(bridge.background_pending_ids))

        for request_id in list(bridge.background_pending_ids):
            key = bridge.request_keys[request_id]
            parts = key.split("\x1e")
            kind, text = parts[2], parts[-1]
            context = parts[3] if len(parts) == 5 else None
            bridge._apply_message({
                "type": "translation_failed",
                "id": request_id,
                "kind": kind,
                "text": text,
                "context": context,
            })
        self.assertEqual(1205, bridge.background_cursor)
        self.assertEqual(0, len(bridge.background_pending_ids))
        now[0] += bridge.failed_retry_delay
        bridge._submit_stable_text()
        self.assertEqual(1210, bridge.background_cursor)
        self.assertEqual(5, len(bridge.background_pending_ids))

    def test_failed_background_entry_continues_later_work_then_retries_until_success(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_started = True
        bridge.background_batch_limit = 1
        now = [100.0]
        bridge._clock = lambda: now[0]
        bridge.background_entries = [
            {"kind": "dialogue", "text": "A", "context": "line-a"},
            {"kind": "dialogue", "text": "B", "context": "line-b"},
        ]

        def pending_message(message_type, translation=None):
            request_id = next(iter(bridge.background_pending_ids))
            entry = bridge.request_entries[request_id]
            message = {
                "type": message_type, "id": request_id,
                "kind": entry["kind"], "text": entry["text"],
                "context": entry["context"],
            }
            if translation is not None:
                message["translation"] = translation
            bridge._apply_message(message)
            return request_id

        bridge._queue_next_background_batch()
        first_a = pending_message("translation_failed")
        self.assertEqual("B", next(iter(bridge.request_entries.values()))["text"])
        pending_message("translation", "译B")
        self.assertEqual(2, bridge.background_cursor)
        self.assertFalse(bridge.background_pending_ids)

        now[0] = 105.0
        bridge._submit_stable_text()
        second_a = next(iter(bridge.background_pending_ids))
        self.assertNotEqual(first_a, second_a)
        pending_message("translation_failed")
        self.assertFalse(bridge.background_pending_ids)

        now[0] = 110.0
        bridge._submit_stable_text()
        third_a = next(iter(bridge.background_pending_ids))
        self.assertNotEqual(second_a, third_a)
        pending_message("translation", "译A")
        self.assertEqual("译A", bridge._cached("dialogue", "A", "line-a"))
        self.assertFalse(bridge.background_pending_ids)
        self.assertFalse(bridge.background_retry_keys)
        bridge._submit_stable_text()
        self.assertFalse(bridge.background_pending_ids)

    def test_hidden_prefetched_menu_releases_batch_and_starts_the_next_batch(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_started = True
        bridge.background_batch_limit = 1
        bridge.background_entries = [
            {"kind": "menu", "text": "Hidden choice", "context": "menu-context"},
            {"kind": "dialogue", "text": "Following line", "context": "dialogue-context"},
        ]

        bridge._queue_next_background_batch()
        self.assertEqual(1, bridge.background_cursor)
        self.assertEqual(1, len(bridge.background_pending_ids))
        request_id = next(iter(bridge.background_pending_ids))

        bridge._apply_message({
            "type": "translation",
            "id": request_id,
            "kind": "menu",
            "text": "Hidden choice",
            "context": "menu-context",
            "translation": "隐藏选项",
        })

        self.assertEqual("隐藏选项", bridge._cached("menu", "Hidden choice", "menu-context"))
        self.assertEqual(2, bridge.background_cursor)
        self.assertEqual(1, len(bridge.background_pending_ids))
        following_id = next(iter(bridge.background_pending_ids))
        following_key = bridge.request_keys[following_id]
        self.assertTrue(following_key.endswith("\x1edialogue-context\x1eFollowing line"))

    def test_skip_state_does_not_block_point_one_second_submission(self):
        namespace, bridge_type = load_bridge_class()

        class FakeRenPy:
            @staticmethod
            def is_skipping():
                return True

        fake_renpy = FakeRenPy()
        namespace["renpy"] = fake_renpy
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_started = True
        now = [0.0]
        requested = []
        bridge._clock = lambda: now[0]
        bridge._request = lambda kind, text, *metadata: requested.append((kind, text)) or "request"
        bridge._start_background_prefetch = lambda node, text, speaker=None: None
        bridge._make_show_wrapper(lambda who, what: object())("Anna", "Wait")

        now[0] = 0.099
        bridge.pump()
        self.assertEqual([], requested)
        now[0] = 0.1
        bridge.pump()
        self.assertEqual([("dialogue", "Wait")], requested)

    def test_background_catalog_crosses_control_flow_and_includes_menu_choices(self):
        namespace, bridge_type = load_bridge_class()
        Say = type("Say", (object,), {})
        Menu = type("Menu", (object,), {})
        If = type("If", (object,), {})
        Current = type("Python", (object,), {})
        current = Current()
        dialogue = Say()
        dialogue.what = "Before menu"
        branch = If()
        menu = Menu()
        menu.items = [("Open it", "True", [object()]), ("Leave", "True", [object()])]
        after = Say()
        after.what = "After the branch"

        class Script:
            all_stmts = [current, dialogue, branch, menu, after]

        class Game:
            script = Script()

        class FakeRenPy:
            game = Game()

        namespace["renpy"] = FakeRenPy()

        bridge = bridge_type()

        bridge.enabled = True
        self.assertEqual([
            ("dialogue", "Current"),
            ("dialogue", "Before menu"),
            ("menu", "Open it"),
            ("menu", "Leave"),
            ("dialogue", "After the branch"),
        ], catalog_pairs(bridge._build_background_catalog(current, "Current")))

    def test_background_catalog_classifies_narrated_menu_caption_as_dialogue(self):
        namespace, bridge_type = load_bridge_class()
        Menu = type("Menu", (object,), {})
        Current = type("Python", (object,), {})
        current = Current()
        menu = Menu()
        menu.items = [
            ("This feels so unreal...", "True", None),
            ("Have you heard anything about the crisis?", "True", [object()]),
        ]

        class Config:
            narrator_menu = True

        class Script:
            all_stmts = [current, menu]

        class Game:
            script = Script()

        class FakeRenPy:
            config = Config()
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True

        self.assertEqual([
            ("dialogue", "Current"),
            ("dialogue", "This feels so unreal..."),
            ("menu", "Have you heard anything about the crisis?"),
        ], catalog_pairs(bridge._build_background_catalog(current, "Current")))

    def test_menu_caption_without_action_is_translated_and_replaced(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True

        class Entry:
            caption = "This feels so unreal..."
            action = None

        entry = Entry()
        key = bridge._cache_key("menu", entry.caption)
        bridge.cache[key] = "这感觉太不真实了……"

        bridge._prepare_menu([entry])

        self.assertEqual("这感觉太不真实了……", entry.caption)

    def test_cached_real_menu_entry_replaces_tuple_slot_and_preserves_attributes(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True

        class MenuEntry(tuple):
            pass

        action = object()
        entry = MenuEntry(("Keep going.", action, False))
        entry.caption = "Keep going."
        entry.action = action
        entry.chosen = False
        entry.args = ("route",)
        entry.kwargs = {"flag": True}
        items = [entry]
        bridge.cache[bridge._cache_key("menu", "Keep going.")] = "继续。"

        bridge._prepare_menu(items)

        replacement = items[0]
        self.assertIsInstance(replacement, MenuEntry)
        self.assertIsNot(replacement, entry)
        self.assertEqual("继续。", replacement[0])
        self.assertEqual("继续。", replacement.caption)
        self.assertIs(action, replacement[1])
        self.assertIs(action, replacement.action)
        self.assertFalse(replacement.chosen)
        self.assertEqual(("route",), replacement.args)
        self.assertEqual({"flag": True}, replacement.kwargs)

    def test_async_real_menu_entry_replaces_container_slot_and_restarts(self):
        namespace, bridge_type = load_bridge_class()

        class FakeRenPy:
            restarted = 0

            @classmethod
            def restart_interaction(cls):
                cls.restarted += 1

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True

        class MenuEntry(tuple):
            pass

        action = object()
        entry = MenuEntry(("Keep going.", action, True))
        entry.caption = "Keep going."
        entry.action = action
        entry.chosen = True
        entry.args = (1, 2)
        entry.kwargs = {"route": "kira"}
        items = [entry]
        bridge._prepare_menu(items)
        waiting = next(iter(bridge.menu_waiting.values()))
        waiting["id"] = bridge._request("menu", waiting["source"], waiting.get("context"))
        waiting["requested"] = True

        bridge._apply_message({
            "type": "translation", "id": waiting["id"], "kind": "menu",
            "text": "Keep going.", "context": waiting.get("context"),
            "translation": "继续。",
        })

        replacement = items[0]
        self.assertIsNot(replacement, entry)
        self.assertEqual(("继续。", action, True), tuple(replacement))
        self.assertEqual("继续。", replacement.caption)
        self.assertEqual((1, 2), replacement.args)
        self.assertEqual({"route": "kira"}, replacement.kwargs)
        self.assertEqual(1, FakeRenPy.restarted)
        messages = []
        while not bridge.outbound.empty():
            messages.append(bridge.outbound.get_nowait())
        acknowledgements = [
            value for value in messages
            if value.get("type") == "translation_applied"]
        self.assertEqual(1, len(acknowledgements))
        self.assertEqual(("applied", 1, 0), (
            acknowledgements[0]["status"], acknowledgements[0]["applied"],
            acknowledgements[0]["failed"]))

    def test_late_menu_result_does_not_overwrite_a_replaced_slot(self):
        namespace, bridge_type = load_bridge_class()

        class FakeRenPy:
            restarted = 0

            @classmethod
            def restart_interaction(cls):
                cls.restarted += 1

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True

        class MenuEntry(tuple):
            pass

        action = object()
        entry = MenuEntry(("Old choice", action, False))
        entry.caption = "Old choice"
        entry.action = action
        items = [entry]
        bridge._prepare_menu(items)
        waiting = next(iter(bridge.menu_waiting.values()))
        waiting["id"] = bridge._request("menu", waiting["source"], waiting.get("context"))
        waiting["requested"] = True
        replacement = MenuEntry(("New choice", object(), False))
        replacement.caption = "New choice"
        replacement.action = replacement[1]
        items[0] = replacement

        bridge._apply_message({
            "type": "translation", "id": waiting["id"], "kind": "menu",
            "text": "Old choice", "context": waiting.get("context"),
            "translation": "旧选项",
        })

        self.assertIs(replacement, items[0])
        self.assertEqual("New choice", items[0][0])
        self.assertEqual(0, FakeRenPy.restarted)
        messages = []
        while not bridge.outbound.empty():
            messages.append(bridge.outbound.get_nowait())
        acknowledgement = [
            value for value in messages
            if value.get("type") == "translation_applied"][0]
        self.assertEqual(("unbound", 0), (
            acknowledgement["status"], acknowledgement["applied"]))

    def test_menu_cache_normalizes_fullwidth_route_marker(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True

        class MenuEntry(tuple):
            pass

        action = object()
        source = "Enough time. [dlcmenu1] (R)"
        entry = MenuEntry((source, action, False))
        entry.caption = source
        entry.action = action
        items = [entry]
        bridge.cache[bridge._cache_key("menu", source)] = "来得及。 [dlcmenu1]（R）"

        bridge._prepare_menu(items)

        self.assertEqual("来得及。 [dlcmenu1] (R)", items[0][0])
        self.assertNotIn("（R）", items[0][0])

    def test_runtime_disabled_control_marker_survives_raw_cache_writeback(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True

        class MenuEntry(tuple):
            pass

        action = object()
        raw_source = "Flirty (F)"
        visible_source = "Flirty (F) (disabled)"
        entry = MenuEntry((visible_source, action, False))
        entry.caption = visible_source
        entry.action = action
        entry.chosen = False
        items = [entry]
        bridge.cache[bridge._cache_key("menu", raw_source)] = "调情 (F)"
        bridge._source_caption = lambda *args: {
            "source": raw_source, "context": None, "node_id": None,
            "branch_path": "current/menu",
        }

        bridge._prepare_menu(items)

        self.assertEqual("调情 (F) (disabled)", items[0][0])
        self.assertEqual("调情 (F) (disabled)", items[0].caption)
        self.assertIs(action, items[0][1])
        self.assertIs(action, items[0].action)
        self.assertFalse(items[0].chosen)

    def test_model_cannot_invent_a_disabled_control_marker(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True

        class MenuEntry(tuple):
            pass

        action = object()
        entry = MenuEntry(("Open door", action, False))
        entry.caption = "Open door"
        entry.action = action
        items = [entry]
        bridge.cache[bridge._cache_key("menu", "Open door")] = "开门 (disabled)"

        bridge._prepare_menu(items)

        self.assertEqual("开门", items[0][0])
        self.assertIs(action, items[0][1])

    def test_show_screen_accepts_positional_tuple_items(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.menu_depth = 1

        class MenuEntry(tuple):
            pass

        action = object()
        entry = MenuEntry(("Choose", action, False))
        entry.caption = "Choose"
        entry.action = action
        bridge.cache[bridge._cache_key("menu", "Choose")] = "选择"
        received = []
        wrapped = bridge._make_show_screen_wrapper(
            lambda name, items: received.append((name, items)))

        wrapped("choice", (entry,))

        self.assertEqual("choice", received[0][0])
        self.assertIsInstance(received[0][1], list)
        self.assertIs(entry, received[0][1][0])
        self.assertEqual("Choose", received[0][1][0][0])

    def test_display_menu_without_a_screen_translates_raw_tuple_items(self):
        namespace, bridge_type = load_bridge_class()

        class NativeChoiceReturn:
            def __init__(self, label, value, location):
                self.label, self.value, self.location = label, value, location

        class FakeRenPy:
            ui = type("UI", (), {"ChoiceReturn": NativeChoiceReturn})()
            game = type("Game", (), {"context": staticmethod(
                lambda: type("Context", (), {"current": "menu-node"})())})()

            @staticmethod
            def has_screen(name):
                return False

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        action = object()
        items = [("Raw choice", action)]
        bridge.cache[bridge._cache_key("menu", "Raw choice")] = "原始选项"
        received = []
        wrapped = bridge._make_display_menu_wrapper(
            lambda current_items, **kwargs: received.append(current_items))

        wrapped(items, screen="missing")

        self.assertEqual("原始选项", received[0][0][0])
        self.assertIs(action, received[0][0][1].value)
        self.assertEqual("Raw choice", received[0][0][1].label)
        self.assertEqual("Raw choice", items[0][0])

    def test_nested_nvl_interact_false_keeps_binding_until_outer_interaction(self):
        namespace, bridge_type = load_bridge_class()

        class NativeChoiceReturn:
            def __init__(self, label, value, location):
                self.label, self.value, self.location = label, value, location

        class FakeRenPy:
            restarted = 0
            ui = type("UI", (), {"ChoiceReturn": NativeChoiceReturn})()
            game = type("Game", (), {"context": staticmethod(
                lambda: type("Context", (), {"current": "menu-node"})())})()

            @classmethod
            def restart_interaction(cls):
                cls.restarted += 1

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True

        class MenuEntry(tuple):
            pass

        action = object()
        entry = MenuEntry(("NVL choice", action))
        entry.caption = "NVL choice"
        entry.action = action
        items = [entry]
        displayed = []
        inner = bridge._make_display_menu_wrapper(
            lambda current_items, *args, **kwargs: displayed.append(current_items))

        def nvl_menu(current_items):
            inner(current_items, None, False)
            self.assertTrue(bridge.menu_waiting)
            waiting = next(iter(bridge.menu_waiting.values()))
            waiting["id"] = bridge._request(
                "menu", waiting["source"], waiting.get("context"))
            waiting["requested"] = True
            bridge._apply_message({
                "type": "translation", "id": waiting["id"], "kind": "menu",
                "text": "NVL choice", "context": waiting.get("context"),
                "translation": "NVL 选项",
            })

        bridge._make_menu_wrapper(nvl_menu)(items)

        self.assertEqual("NVL choice", items[0][0])
        self.assertEqual("NVL 选项", displayed[0][0][0])
        self.assertEqual(1, FakeRenPy.restarted)
        self.assertEqual({}, bridge.menu_waiting)

    def test_uncached_menu_caption_without_action_is_replaced_after_return(self):
        namespace, bridge_type = load_bridge_class()

        class FakeRenPy:
            restarted = 0

            @classmethod
            def restart_interaction(cls):
                cls.restarted += 1

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        now = [0.0]
        bridge._clock = lambda: now[0]
        class Entry:
            caption = "This feels so unreal..."
            action = None

        entry = Entry()
        bridge._prepare_menu([entry])
        now[0] = 0.1
        bridge.pump()
        waiting = next(iter(bridge.menu_waiting.values()))
        bridge._apply_message({
            "type": "translation",
            "id": waiting["id"],
            "kind": "menu",
            "text": "This feels so unreal...",
            "context": waiting.get("context"),
            "translation": "这感觉太不真实了……",
        })

        self.assertEqual("这感觉太不真实了……", entry.caption)
        self.assertEqual(1, FakeRenPy.restarted)

    def test_narrated_menu_caption_stays_live_until_the_menu_closes(self):
        namespace, bridge_type = load_bridge_class()
        Menu = type("Menu", (object,), {})
        menu_node = Menu()

        class Config:
            narrator_menu = True

        class Context:
            current = "menu-node"

        class Script:
            @staticmethod
            def lookup(name):
                return menu_node if name == "menu-node" else None

        class Game:
            script = Script()

            @staticmethod
            def context():
                return Context()

        class FakeRenPy:
            config = Config()
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        bridge._start_background_prefetch = lambda node, text, speaker=None: None
        now = [0.0]
        requested = []
        bridge._clock = lambda: now[0]
        bridge._request = lambda kind, text, *metadata: requested.append((kind, text)) or "caption-request"

        class Widget:
            def set_text(self, value, substitute=False, update=False):
                return True

        def original_say(who, what, show_function, interact):
            return show_function(who, what)

        wrapped_say = bridge._make_say_wrapper(original_say)
        wrapped_say(None, "This feels so unreal...", lambda who, what: Widget(), False)
        self.assertIsNotNone(bridge.current_dialogue)

        now[0] = 0.1
        bridge.pump()
        self.assertEqual([("dialogue", "This feels so unreal...")], requested)

        wrapped_menu = bridge._make_menu_wrapper(lambda *args, **kwargs: None)
        wrapped_menu([], interact=True)
        self.assertIsNone(bridge.current_dialogue)

    def test_standard_adv_cached_dialogue_rebuilds_dtt_before_exact_what_validation(self):
        namespace, bridge_type = load_bridge_class()

        class DialogueTextTags:
            def __init__(self, text):
                self.text = text

        shown = []

        class ADVCharacter:
            def do_show(self, who, what):
                shown.append((who, what))
                return Widget(what)

        class Character:
            pass

        Character.ADVCharacter = ADVCharacter
        Character.DialogueTextTags = DialogueTextTags

        class FakeRenPy:
            character = Character()

        class Widget:
            def __init__(self, text):
                self.text = [text]

            def set_text(self, value, substitute=False, update=False):
                self.text = [value]
                return True

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        bridge._start_background_prefetch = lambda *unused: None
        bridge.cache[bridge._cache_key("dialogue", "Hello")] = "你好"
        character = ADVCharacter()

        def original_say(who, what, show_function, interact, dtt=None):
            if dtt is None:
                dtt = DialogueTextTags(what)
            self.assertEqual(what, dtt.text)
            widget = show_function(who, dtt.text)
            if widget.text[0] != dtt.text:
                raise Exception("exact what/Text invariant violated")
            return widget

        source_dtt = DialogueTextTags("Hello")
        result = bridge._make_say_wrapper(original_say)(
            "Anna", "Hello", character.do_show, True, dtt=source_dtt)

        self.assertEqual([("Anna", "你好")], shown)
        self.assertEqual(["你好"], result.text)
        self.assertEqual("Hello", source_dtt.text)
        capture = bridge.outbound.get_nowait()
        self.assertEqual("dialogue", capture["kind"])
        self.assertEqual("Hello", capture["text"])

    def test_custom_cached_dialogue_validates_source_then_uses_periodic_update(self):
        namespace, bridge_type = load_bridge_class()

        class Character:
            class ADVCharacter:
                def do_show(self, who, what):
                    return Widget(what)

        class FakeRenPy:
            character = Character()
            redrawn = []

            @classmethod
            def redraw(cls, widget, delay):
                cls.redrawn.append((widget, delay))

        class DialogueTextTags:
            def __init__(self, text):
                self.text = text

        class Widget:
            def __init__(self, text):
                self.text = [text]

            def set_text(self, value, substitute=False, update=False):
                self.text = [value]
                return True

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        # At this representable clock value, (now - (now - 0.1)) is
        # slightly less than 0.1. Cached readiness must not depend on it.
        bridge._clock = lambda: 3584.296
        bridge._start_background_prefetch = lambda *unused: None
        bridge.cache[bridge._cache_key("dialogue", "Hello")] = "你好"
        shown = []

        def custom_show(who, what):
            shown.append((who, what))
            return Widget(what)

        def original_say(who, what, show_function, interact, dtt=None):
            widget = show_function(who, dtt.text)
            if widget.text[0] != dtt.text:
                raise Exception("exact what/Text invariant violated")
            bridge._submit_stable_text()
            return widget

        result = bridge._make_say_wrapper(original_say)(
            "Anna", "Hello", custom_show, True,
            dtt=DialogueTextTags("Hello"))

        self.assertEqual([("Anna", "Hello")], shown)
        self.assertEqual(["你好"], result.text)
        self.assertEqual([(result, 0)], FakeRenPy.redrawn)

    def test_uncached_menu_choice_also_waits_point_one_second(self):
        namespace, bridge_type = load_bridge_class()

        class FakeRenPy:
            @staticmethod
            def is_skipping():
                return False

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        now = [0.0]
        requested = []
        bridge._clock = lambda: now[0]
        bridge._request = lambda kind, text, *metadata: requested.append((kind, text)) or "menu-request"

        class Entry:
            caption = "Pick up the phone"
            action = object()

        bridge._prepare_menu([Entry()])
        now[0] = 0.099
        bridge.pump()
        self.assertEqual([], requested)
        now[0] = 0.1
        bridge.pump()
        self.assertEqual([("menu", "Pick up the phone")], requested)

    def test_uncached_dialogue_and_menu_are_captured_then_replaced(self):
        namespace, bridge_type = load_bridge_class()

        class FakeStyle:
            prefix = None

            def copy(self):
                return self

        class FakeWidget:
            style = FakeStyle()

            def __init__(self):
                self.value = None

            def set_text(self, value, substitute=False, update=False):
                self.value = value
                return True

        class FakeRenPy:
            def __init__(self):
                self.redrawn = []
                self.restarted = 0

            def redraw(self, widget, delay):
                self.redrawn.append(widget)

            def restart_interaction(self):
                self.restarted += 1

        fake_renpy = FakeRenPy()
        namespace["renpy"] = fake_renpy
        bridge = bridge_type()
        bridge.enabled = True
        widget = FakeWidget()

        bridge._make_show_wrapper(lambda who, what: widget)("Anna", "Hello")
        dialogue_id = next(iter(bridge.request_keys))
        bridge._apply_message({
            "type": "translation",
            "id": dialogue_id,
            "kind": "dialogue",
            "text": "Hello",
            "context": bridge.current_dialogue.get("context"),
            "translation": "你好",
        })
        self.assertEqual("你好", widget.value)
        self.assertEqual([widget], fake_renpy.redrawn)

        class Entry:
            caption = "Pick up the phone"
            action = object()

        entry = Entry()
        bridge._prepare_menu([entry])
        waiting = next(iter(bridge.menu_waiting.values()))
        waiting["id"] = bridge._request(
            "menu", waiting["source"], waiting.get("context"))
        waiting["requested"] = True
        bridge._apply_message({
            "type": "translation",
            "id": waiting["id"],
            "kind": "menu",
            "text": "Pick up the phone",
            "context": waiting.get("context"),
            "translation": "拿起电话",
        })
        self.assertEqual("拿起电话", entry.caption)
        self.assertEqual(1, fake_renpy.restarted)

    def test_control_flow_catalog_prefers_current_graph_covers_if_menu_while_and_stops_cycles(self):
        namespace, bridge_type = load_bridge_class()

        class Link:
            next = None

            def get_reachable(self):
                return [self.next] if self.next is not None else []

        Say = type("Say", (Link,), {})
        If = type("If", (Link,), {})
        Menu = type("Menu", (Link,), {})
        While = type("While", (Link,), {})

        def say(text):
            node = Say()
            node.what = text
            node.who = None
            return node

        orphan = say("Disconnected fallback")
        current = say("Current route")
        decision = If()
        left = say("Left branch")
        right = say("Right branch")
        menu = Menu()
        choice_a = say("Choice A result")
        choice_b = say("Choice B result")
        loop = While()
        loop.condition = "keep_going"
        body = say("Loop body")
        after = say("After loop")

        current.next = decision
        decision.entries = [("flag", [left]), ("True", [right])]
        left.next = menu
        right.next = after
        menu.items = [("Choice A", "True", [choice_a]), ("Choice B", "True", [choice_b])]
        menu.next = loop
        choice_a.next = loop
        choice_b.next = loop
        loop.block = [body]
        loop.next = after
        body.next = loop

        class Script:
            all_stmts = [orphan, after, current, right, menu, choice_b, loop, body, left, choice_a, decision]

        class Game:
            script = Script()

        class Config:
            narrator_menu = False

        class FakeRenPy:
            game = Game()
            config = Config()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        pairs = catalog_pairs(bridge._build_background_catalog(current, "Current route"))

        self.assertEqual(("dialogue", "Current route"), pairs[0])
        self.assertLess(pairs.index(("dialogue", "Left branch")), pairs.index(("dialogue", "Right branch")))
        self.assertIn(("menu", "Choice A"), pairs)
        self.assertIn(("menu", "Choice B"), pairs)
        self.assertEqual(1, pairs.count(("dialogue", "Loop body")))
        self.assertEqual(("dialogue", "Disconnected fallback"), pairs[-1])

    def test_static_call_and_jump_targets_run_before_call_return_site(self):
        namespace, bridge_type = load_bridge_class()

        class Link:
            next = None

            def get_reachable(self):
                return [self.next] if self.next is not None else []

        Say = type("Say", (Link,), {})
        Call = type("Call", (Link,), {})
        Jump = type("Jump", (Link,), {})

        def say(text):
            node = Say()
            node.what = text
            node.who = None
            return node

        current = say("Current")
        call = Call()
        call.label = "subroutine"
        call.expression = False
        in_sub = say("Inside call")
        jump = Jump()
        jump.target = "destination"
        jump.expression = False
        destination = say("Jump destination")
        after_call = say("After call")
        current.next = call
        call.next = after_call
        in_sub.next = jump

        class Script:
            all_stmts = [after_call, destination, current, call, in_sub, jump]

            @staticmethod
            def lookup_or_none(name):
                return {"subroutine": in_sub, "destination": destination}.get(name)

        class Game:
            script = Script()

        class FakeRenPy:
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        pairs = catalog_pairs(bridge._build_background_catalog(current, "Current"))

        self.assertLess(pairs.index(("dialogue", "Inside call")), pairs.index(("dialogue", "After call")))
        self.assertLess(pairs.index(("dialogue", "Jump destination")), pairs.index(("dialogue", "After call")))

    def test_static_speaker_names_are_resolved_without_growing_sequential_branch_paths(self):
        namespace, bridge_type = load_bridge_class()

        class Say:
            next = None

            def get_reachable(self):
                return [self.next] if self.next is not None else []

        first = Say()
        first.what = "First"
        first.who = "anna"
        second = Say()
        second.what = "Second"
        second.who = "anna"
        third = Say()
        third.what = "Third"
        third.who = None
        first.next = second
        second.next = third

        class Anna:
            name = "[player_name]"

        class Store:
            anna = Anna()

        class Script:
            all_stmts = [first, second, third]

        class Game:
            script = Script()

        class FakeRenPy:
            game = Game()
            store = Store()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        entries = bridge._build_background_catalog(
            first, "First", include_fallback=False)

        self.assertEqual(["current", "current", "current"], [
            entry["branch_path"] for entry in entries
        ])
        self.assertEqual("anna", entries[0]["speaker_key"])
        self.assertEqual("[player_name]", entries[0]["speaker_display"])
        self.assertEqual("narrator", entries[2]["speaker_key"])
        self.assertEqual("Narrator", entries[2]["speaker_display"])

    def test_catalog_skips_translate_say_nodes_for_inactive_renpy_languages(self):
        namespace, bridge_type = load_bridge_class()
        Say = type("Say", (object,), {})
        TranslateSay = type("TranslateSay", (object,), {})
        source = Say()
        source.what = "Source"
        source.who = None
        russian = TranslateSay()
        russian.what = "Источник"
        russian.who = None
        russian.language = "russian"
        active = TranslateSay()
        active.what = "Default source"
        active.who = None
        active.language = None

        class Preferences:
            language = None

        class Script:
            all_stmts = [source, russian, active]

        class Game:
            script = Script()
            preferences = Preferences()

        class FakeRenPy:
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        pairs = catalog_pairs(bridge._build_background_catalog(source, "Source"))

        self.assertIn(("dialogue", "Source"), pairs)
        self.assertIn(("dialogue", "Default source"), pairs)
        self.assertNotIn(("dialogue", "Источник"), pairs)

    def test_catalog_skips_plain_say_nested_under_an_inactive_translate_block(self):
        namespace, bridge_type = load_bridge_class()
        Say = type("Say", (object,), {})
        Translate = type("Translate", (object,), {})
        If = type("If", (object,), {})
        Menu = type("Menu", (object,), {})
        source = Say()
        source.what = "Source"
        source.who = None
        nested = Say()
        nested.what = "Inactive nested line"
        nested.who = None
        menu = Menu()
        menu.items = [("Inactive choice", "True", [nested])]
        conditional = If()
        conditional.entries = [("True", [menu])]
        russian = Translate()
        russian.language = "russian"
        russian.block = [conditional]

        class Preferences:
            language = None

        class Script:
            all_stmts = [source, russian, conditional, menu, nested]

        class Game:
            script = Script()
            preferences = Preferences()

        class FakeRenPy:
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        pairs = catalog_pairs(bridge._build_background_catalog(source, "Source"))

        self.assertIn(("dialogue", "Source"), pairs)
        self.assertNotIn(("menu", "Inactive choice"), pairs)
        self.assertNotIn(("dialogue", "Inactive nested line"), pairs)
        self.assertTrue(all(
            id(node) in bridge.inactive_translation_nodes
            for node in (russian, conditional, menu, nested)
        ))

    def test_script_index_is_built_once_and_reused(self):
        namespace, bridge_type = load_bridge_class()

        class CountingStatements(list):
            iterations = 0

            def __iter__(self):
                self.iterations += 1
                return super().__iter__()

        Say = type("Say", (object,), {})
        first = Say()
        first.what = "First"
        first.who = None
        first.next = None
        second = Say()
        second.what = "Second"
        second.who = None
        second.next = None
        statements = CountingStatements([first, second])

        class Script:
            all_stmts = statements

        class Game:
            script = Script()

        class FakeRenPy:
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_batch_limit = 0
        bridge._start_background_prefetch(first, "First")
        bridge._start_background_prefetch(second, "Second")
        first_nodes, first_index = bridge._script_index()
        second_nodes, second_index = bridge._script_index()

        self.assertIs(first_nodes, second_nodes)
        self.assertIs(first_index, second_index)
        self.assertEqual(1, statements.iterations)

    def test_runtime_uses_raw_say_template_speaker_metadata_and_expands_cached_translation_once(self):
        namespace, bridge_type = load_bridge_class()
        Say = type("Say", (object,), {})
        node = Say()
        node.filename = "game/chapter.rpy"
        node.linenumber = 42
        node.name = ("game/chapter.rpy", 1, 7)
        node.what = "Hello, [player_name]."
        node.who = "anna"

        class Context:
            current = "line"

        class Script:
            all_stmts = [node]

            @staticmethod
            def lookup(name):
                return node

        class Game:
            script = Script()

            @staticmethod
            def context():
                return Context()

        class Substitutions:
            @staticmethod
            def substitute(text, scope=None, force=False, translate=False):
                return text.replace("[player_name]", "Alex"), True

        class FakeRenPy:
            game = Game()
            substitutions = Substitutions()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        node_id = bridge._node_id(node, {id(node): 0}, "#say")
        context = bridge._entry_context(node_id)
        bridge.cache[bridge._cache_key("dialogue", node.what, context)] = "你好，[player_name]。"
        shown = []
        bridge._start_background_prefetch = lambda *unused: None

        bridge._make_show_wrapper(lambda who, what: shown.append((who, what)))("Anna", "Hello, Alex.")

        self.assertEqual([("Anna", "你好，Alex。")], shown)
        self.assertEqual(node.what, bridge.current_dialogue["source"])
        self.assertEqual("anna", bridge.current_dialogue["speaker_key"])
        self.assertEqual("Anna", bridge.current_dialogue["speaker_display"])
        capture = bridge.outbound.get_nowait()
        self.assertEqual(context, capture["context"])
        self.assertEqual("game/chapter.rpy:42:game/chapter.rpy:1:7#say", capture["node_id"])

    def test_context_cache_keeps_legacy_fallback_but_rejects_wrong_context_response(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        self.assertEqual(
            bridge._cache_key("dialogue", "Same\nline", "node-one"),
            bridge._cache_key("dialogue", "  Same\r\nline  ", " node-one "),
        )
        legacy = bridge._cache_key("dialogue", "Same")
        bridge.cache[legacy] = "旧缓存"
        self.assertEqual("旧缓存", bridge._cached("dialogue", "Same", "node-two"))

        bridge.cache.clear()
        request_id = bridge._request("dialogue", "Same", "node-one")
        bridge._apply_message({
            "type": "translation", "id": request_id, "kind": "dialogue",
            "text": "Same", "context": "node-two", "translation": "错误",
        })
        self.assertIn(request_id, bridge.request_keys)
        self.assertIsNone(bridge._cached("dialogue", "Same", "node-one"))
        bridge._apply_message({
            "type": "translation", "id": request_id, "kind": "dialogue",
            "text": "Same", "context": "node-one", "translation": "正确",
        })
        self.assertEqual("正确", bridge._cached("dialogue", "Same", "node-one"))
        self.assertEqual(5, len(bridge._cache_key("dialogue", "Same", "node-one").split("\x1e")))
        self.assertEqual(4, len(legacy.split("\x1e")))

        no_context_id = bridge._request("dialogue", "Legacy response")
        bridge._apply_message({
            "type": "translation", "id": no_context_id, "kind": "dialogue",
            "text": "Legacy response", "context": "", "translation": "兼容",
        })
        self.assertEqual("兼容", bridge._cached("dialogue", "Legacy response"))

    def test_name_cache_identity_ignores_scene_context(self):
        unused_namespace, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True

        first = bridge._cache_key("name", "Anna", "game/chapter1.rpy:10")
        second = bridge._cache_key("name", "Anna", "game/chapter9.rpy:80")

        self.assertEqual(first, second)
        self.assertEqual(4, len(first.split("\x1e")))
        bridge.cache[first] = "安娜"
        self.assertEqual("安娜", bridge._cached("name", "Anna", "another/namebox"))

    def test_new_visible_dialogue_reanchors_remaining_queue_without_canceling_submitted_batch(self):
        namespace, bridge_type = load_bridge_class()

        class Say:
            next = None
            who = None

            def __init__(self, text, line):
                self.what = text
                self.filename = "game/script.rpy"
                self.linenumber = line

            def get_reachable(self):
                return [self.next] if self.next is not None else []

        first = Say("First", 1)
        old_future = Say("Old future", 2)
        second = Say("Second anchor", 10)
        new_future = Say("New future", 11)
        first.next = old_future
        second.next = new_future

        class Script:
            all_stmts = [first, old_future, second, new_future]

        class Game:
            script = Script()

        class FakeRenPy:
            game = Game()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True
        bridge.background_batch_limit = 1
        bridge._start_background_prefetch(first, "First")
        pending_id = next(iter(bridge.background_pending_ids))
        bridge._start_background_prefetch(second, "Second anchor")
        self.assertEqual({pending_id}, bridge.background_pending_ids)

        first_key = bridge.request_keys[pending_id]
        parts = first_key.split("\x1e")
        bridge._apply_message({
            "type": "translation", "id": pending_id, "kind": parts[2],
            "context": parts[3], "text": parts[4], "translation": "第一句",
        })
        next_id = next(iter(bridge.background_pending_ids))
        next_parts = bridge.request_keys[next_id].split("\x1e")
        self.assertEqual("Second anchor", next_parts[-1])

    def test_visible_menu_recovers_raw_placeholder_template_and_context(self):
        namespace, bridge_type = load_bridge_class()
        Menu = type("Menu", (object,), {})
        menu = Menu()
        menu.filename = "game/menu.rpy"
        menu.linenumber = 8
        menu.items = [("Talk to [name]", "True", [object()])]

        class Context:
            current = "menu"

        class Script:
            all_stmts = [menu]

            @staticmethod
            def lookup(name):
                return menu

        class Game:
            script = Script()

            @staticmethod
            def context():
                return Context()

        class Substitutions:
            @staticmethod
            def substitute(text, scope=None, force=False, translate=False):
                return text.replace("[name]", "Alex"), True

        class FakeRenPy:
            game = Game()
            substitutions = Substitutions()

        namespace["renpy"] = FakeRenPy()
        bridge = bridge_type()
        bridge.enabled = True

        class Entry:
            caption = "Talk to Alex"
            action = object()

        entry = Entry()
        metadata = bridge._source_caption(entry, 0)
        self.assertEqual("Talk to [name]", metadata["source"])
        bridge.cache[bridge._cache_key("menu", metadata["source"], metadata["context"])] = "和[name]交谈"
        bridge._prepare_menu([entry])
        self.assertEqual("和Alex交谈", entry.caption)


if __name__ == "__main__":
    unittest.main()
