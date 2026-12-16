import json
import types
import unittest

from test_bridge_static import load_bridge_class


class RoutePredictionTests(unittest.TestCase):
    def test_local_route_extends_to_120_and_slides_without_a_directory_scan(self):
        bridge, _ = self.make_bridge()
        bridge.local_translation = True
        nodes = [self.node("Say", "Line " + str(i), line=i+1) for i in range(123)]
        for current, following in zip(nodes, nodes[1:]):
            current.next = following
        entries, truncated, reason = bridge._collect_route_prediction(nodes[0])
        self.assertEqual(["Line " + str(i) for i in range(1, 121)], self.texts(entries))
        self.assertTrue(truncated)
        self.assertEqual("text_limit", reason)
        following, _, _ = bridge._collect_route_prediction(nodes[1])
        self.assertEqual("Line 121", following[-1]["text"])
        bridge.local_translation = False
        self.assertEqual(33, len(bridge._collect_route_prediction(nodes[0])[0]))

    def test_local_route_keeps_dynamic_barriers_and_speculation_cap(self):
        bridge, _ = self.make_bridge()
        bridge.local_translation = True
        current = self.node("Say", "Current")
        current.next = self.node("Jump", target="must_not_evaluate()", expression=True)
        current.next.next = self.node("Say", "Wrong branch", line=5)
        self.assertEqual([], bridge._collect_route_prediction(current)[0])
        current.next = self.node("Python", code=types.SimpleNamespace(source="custom_helper()"))
        tail = current.next
        for index in range(40):
            tail.next = self.node("Say", "Candidate " + str(index), line=index+3)
            tail = tail.next
        entries, _, _ = bridge._collect_route_prediction(current)
        self.assertEqual(6, len(entries))
        self.assertTrue(all(entry["confidence"] == "candidate" for entry in entries))

    def make_bridge(self):
        namespace, bridge_type = load_bridge_class()
        labels = {}

        class Script:
            @property
            def all_stmts(self):
                raise AssertionError("Prediction must not scan all_stmts")

            def lookup_or_none(self, name):
                return labels.get(name)

        namespace["renpy"] = types.SimpleNamespace(
            game=types.SimpleNamespace(
                script=Script(), preferences=types.SimpleNamespace(language=None)),
            config=types.SimpleNamespace(narrator_menu=False),
        )
        bridge = bridge_type()
        bridge.enabled = True
        bridge.directory_mode = True
        bridge._report_native_language_state()
        while not bridge.outbound.empty():
            bridge.outbound.get_nowait()
        bridge._script_index = lambda: self.fail("Prediction must not build the full script index")
        return bridge, labels

    def node(self, kind, text=None, line=1, **attributes):
        def forbidden_reachable(unused):
            raise AssertionError("Prediction must not call get_reachable")
        value = type(kind, (object,), {"get_reachable": forbidden_reachable})()
        value.next = None
        value.filename = "game/story.rpy"
        value.linenumber = line
        value.name = ("story", line)
        if text is not None:
            value.what = text
            value.who = None
        for key, entry in attributes.items():
            setattr(value, key, entry)
        return value

    def texts(self, entries):
        return [entry["text"] for entry in entries]

    def test_static_jump_uses_label_body_and_never_physical_fallthrough(self):
        bridge, labels = self.make_bridge()
        current = self.node("Say", "Current")
        jump = self.node("Jump", target="destination", expression=False)
        actual = self.node("Say", "Actual target", line=30)
        stale = self.node("Say", "Physical next is unreachable", line=3)
        label = self.node("Label", block=[actual], line=29)
        label.next = stale
        jump.next = stale
        current.next = jump
        labels["destination"] = label
        entries, truncated, reason = bridge._collect_route_prediction(current)
        self.assertEqual(["Actual target"], self.texts(entries))
        self.assertFalse(truncated)
        self.assertEqual("complete", reason)
        self.assertIn("#say", entries[0]["node_id"])
        self.assertTrue(bridge._decode_native_context(entries[0]["context"])[1].startswith("renpy:"))

    def test_engine_pause_audio_window_and_init_do_not_break_the_route(self):
        bridge, _ = self.make_bridge()
        current = tail = self.node("Say", "Current")
        for index, name in enumerate((("pause",), ("play",), ("stop", "sound"), ("window", "hide"), ("nvl", "clear"))):
            tail.next = self.node("UserStatement", line=index + 2, parsed=(name, {"file": "must_not_execute()"}))
            tail = tail.next
        tail.next = self.node("Init", block=[self.node("Say", "Must not enter init", line=20)])
        tail.next.next = self.node("Say", "Following", line=21)
        entries, _, reason = bridge._collect_route_prediction(current)
        self.assertEqual(["Following"], self.texts(entries))
        self.assertEqual("complete", reason)

    def test_python_helpers_are_bounded_candidates_and_explicit_control_is_a_barrier(self):
        bridge, _ = self.make_bridge()
        current = self.node("Say", "Current")
        current.next = self.node("Python", code=types.SimpleNamespace(source="custom_helper()"))
        tail = current.next
        for index in range(12):
            tail.next = self.node("Say", "Future " + str(index), line=index + 3)
            tail = tail.next
        entries, truncated, reason = bridge._collect_route_prediction(current)
        self.assertEqual(6, len(entries))
        self.assertTrue(all(entry["confidence"] == "candidate" for entry in entries))
        self.assertEqual("speculative_python", reason)
        self.assertTrue(truncated)
        current.next.code.source = "custom_helper(); renpy.jump(target)"
        self.assertEqual([], bridge._collect_route_prediction(current)[0])
        current.next.code.source = "renpy.pause(1, hard=True)"
        self.assertEqual(12, len(bridge._collect_route_prediction(current)[0]))

    def test_screens_are_candidates_not_guaranteed_returns(self):
        bridge, _ = self.make_bridge()
        current = self.node("Say", "Current")
        current.next = self.node("UserStatement", parsed=(("call", "screen"), {"name": "custom"}))
        current.next.next = self.node("Say", "Possible return", line=3)
        entries, _, reason = bridge._collect_route_prediction(current)
        self.assertEqual("candidate", entries[0]["confidence"])
        self.assertEqual("speculative_statement", reason)

    def test_active_return_stack_is_read_without_popping_and_missing_frames_stop(self):
        bridge, labels = self.make_bridge()
        current = self.node("Say", "Inside")
        current.next = self.node("Return")
        labels["caller"] = self.node("Say", "Caller continuation", line=3)
        names = ["caller"]
        engine = bridge._route_prediction_edges.__globals__["renpy"]
        engine.game.context = lambda: types.SimpleNamespace(return_stack=names)
        bridge._current_ast_node = lambda: current
        self.assertEqual(["Caller continuation"], self.texts(bridge._collect_route_prediction(current)[0]))
        self.assertEqual(["caller"], names)
        names.append("missing")
        self.assertEqual([], bridge._collect_route_prediction(current)[0])
        self.assertEqual(["caller", "missing"], names)

    def test_new_engine_translation_tuple_resolves_the_actual_node(self):
        bridge, _ = self.make_bridge()
        translated = self.node("Say", "Native translation", line=20)
        dispatch = self.node("Translate", identifier="scene_a", language=None)
        engine = bridge._route_prediction_edges.__globals__["renpy"]
        engine.game.script.translator = types.SimpleNamespace(lookup_translate=lambda *args: (translated, True))
        engine.game.preferences.language = "schinese"
        current = self.node("Say", "Current"); current.next = dispatch
        self.assertEqual(["Native translation"], self.texts(bridge._collect_route_prediction(current)[0]))

    def test_custom_declared_dialogue_literal_is_a_candidate_without_running_parser(self):
        bridge, _ = self.make_bridge()
        current = self.node("Say", "Current")
        current.next = self.node("UserStatement", line=2, translation_relevant=True,
            parsed=(("custom",), ()))
        current.next.line = 'custom speaker "The next custom dialogue."'
        entries, _, _ = bridge._collect_route_prediction(current)
        self.assertEqual(["The next custom dialogue."], self.texts(entries))
        self.assertEqual("candidate", entries[0]["confidence"])

    def test_replay_end_is_a_boundary_only_inside_replay(self):
        bridge, _ = self.make_bridge()
        engine = bridge._route_python_flow.__globals__["renpy"]
        engine.store = types.SimpleNamespace(_in_replay=None)
        current = self.node("Say", "Current")
        current.next = self.node("Python", code=types.SimpleNamespace(source="renpy.end_replay()"))
        current.next.next = self.node("Say", "Normal continuation", line=3)
        self.assertEqual(["Normal continuation"], self.texts(bridge._collect_route_prediction(current)[0]))
        engine.store._in_replay = "replay_label"
        self.assertEqual("replay_boundary", bridge._collect_route_prediction(current)[2])

    def test_call_returns_only_after_known_callee_return(self):
        bridge, labels = self.make_bridge()
        current = self.node("Say", "Current")
        call = self.node("Call", label="sub", expression=False)
        inside = self.node("Say", "Inside", line=20)
        returned = self.node("Say", "After return", line=4)
        return_node = self.node("Return", line=21)
        current.next = call
        call.next = returned
        inside.next = return_node
        labels["sub"] = self.node("Label", block=[inside], line=19)
        entries, unused_truncated, unused_reason = bridge._collect_route_prediction(current)
        self.assertEqual(["Inside", "After return"], self.texts(entries))

        # Once the game is already inside the callee, this bounded traversal
        # has no verified active return address and must say so explicitly.
        entries, truncated, reason = bridge._collect_route_prediction(inside)
        self.assertEqual([], entries)
        self.assertTrue(truncated)
        self.assertEqual("unknown_return", reason)

        # A callee that dynamically transfers control cannot justify predicting
        # the caller's return site in parallel with that callee.
        inside.next = self.node("Jump", target="runtime_expression()", expression=True)
        entries, truncated, reason = bridge._collect_route_prediction(current)
        self.assertEqual(["Inside"], self.texts(entries))
        self.assertTrue(truncated)
        self.assertEqual("dynamic_target", reason)

    def test_if_branches_are_breadth_first_without_evaluating_conditions(self):
        bridge, unused_labels = self.make_bridge()
        current = self.node("Say", "Current")
        left = self.node("Say", "Left near", line=2)
        left.next = self.node("Say", "Left farther", line=3)
        right = self.node("Say", "Right near", line=4)
        right.next = self.node("Say", "Right farther", line=5)
        condition = self.node("If", entries=[("raise_if_evaluated()", [left]), ("True", [right])])
        current.next = condition
        entries, unused_truncated, unused_reason = bridge._collect_route_prediction(current)
        self.assertEqual(
            ["Left near", "Right near", "Left farther", "Right farther"], self.texts(entries))
        self.assertIn("/if:0", entries[0]["branch_path"])
        self.assertIn("/if:1", entries[1]["branch_path"])

    def test_current_menu_captions_are_excluded_but_each_near_branch_is_kept(self):
        bridge, unused_labels = self.make_bridge()
        left = self.node("Say", "Left result", line=2)
        right = self.node("Say", "Right result", line=3)
        current = self.node("Menu", items=[("Left", "flag()", [left]), ("Right", "True", [right])])
        current.next = self.node("Say", "Premature continuation", line=4)
        entries, unused_truncated, unused_reason = bridge._collect_route_prediction(current)
        self.assertEqual(["Left result", "Right result"], self.texts(entries))

    def test_unknown_dynamic_and_top_level_return_stop_without_fallback(self):
        for kind, attributes, expected_reason in (
                ("Jump", {"target": "missing", "expression": False}, "unknown_target"),
                ("Call", {"label": "missing", "expression": True}, "dynamic_target"),
                ("Python", {}, "opaque_statement"),
                ("UserStatement", {}, "opaque_statement"),
                ("Return", {}, "unknown_return")):
            with self.subTest(kind=kind):
                bridge, unused_labels = self.make_bridge()
                current = self.node("Say", "Current")
                barrier = self.node(kind, **attributes)
                barrier.next = self.node("Say", "Forbidden fallthrough", line=3)
                current.next = barrier
                entries, unused_truncated, reason = bridge._collect_route_prediction(current)
                self.assertEqual([], entries)
                self.assertEqual(expected_reason, reason)

    def test_directory_say_captures_before_prediction_without_building_global_index(self):
        bridge, unused_labels = self.make_bridge()
        current = self.node("Say", "Current sentence", line=10)
        current.next = self.node("Say", "Next sentence", line=11)
        bridge._current_ast_node = lambda: current
        index_calls = []

        def forbidden_index():
            index_calls.append("called")
            raise AssertionError("The display path must not build the global index")

        bridge._script_index = forbidden_index
        shown = []
        bridge._make_show_wrapper(lambda who, what: shown.append(what))(
            None, "Current sentence")
        self.assertEqual([], index_calls)
        self.assertEqual(["Current sentence"], shown)
        capture = bridge.outbound.get_nowait()
        prediction = bridge.outbound.get_nowait()
        self.assertEqual("capture", capture["type"])
        self.assertTrue(capture["route_anchor"])
        self.assertEqual("prediction", prediction["type"])
        self.assertEqual(capture["id"], prediction["anchorId"])
        self.assertEqual(capture["context"], prediction["anchorContext"])
        self.assertEqual(capture["node_id"], prediction["anchorLocation"])
        self.assertEqual(["Next sentence"], self.texts(prediction["entries"]))

    def test_directory_menu_captures_before_prediction_without_building_global_index(self):
        bridge, unused_labels = self.make_bridge()
        following = self.node("Say", "Selected branch", line=21)
        current = self.node("Menu", line=20, items=[("Choose this", "True", [following])])
        bridge._current_ast_node = lambda: current
        index_calls = []

        def forbidden_index():
            index_calls.append("called")
            raise AssertionError("The menu path must not build the global index")

        bridge._script_index = forbidden_index
        items = [("Choose this", 1)]
        self.assertIs(items, bridge._prepare_menu(items))
        self.assertEqual([], index_calls)
        capture = bridge.outbound.get_nowait()
        prediction = bridge.outbound.get_nowait()
        self.assertEqual("capture", capture["type"])
        self.assertEqual("menu", capture["kind"])
        self.assertTrue(capture["route_anchor"])
        self.assertEqual("prediction", prediction["type"])
        self.assertEqual(capture["id"], prediction["anchorId"])
        self.assertEqual(capture["context"], prediction["anchorContext"])
        self.assertEqual(capture["node_id"], prediction["anchorLocation"])
        self.assertEqual(["Selected branch"], self.texts(prediction["entries"]))

    def test_nondirectory_display_metadata_keeps_legacy_index_fallback(self):
        bridge, unused_labels = self.make_bridge()
        bridge.directory_mode = False
        current = self.node("Say", "Legacy sentence", filename=None, linenumber=None, name=None)
        bridge._current_ast_node = lambda: current
        index_calls = []

        def legacy_index():
            index_calls.append("called")
            return [current], {id(current): 7}

        bridge._script_index = legacy_index
        unused_node, metadata, unused_cache = bridge._dialogue_plan(None, "Legacy sentence")
        self.assertEqual("stmt:7#say", metadata["node_id"])
        current = self.node("Menu", filename=None, linenumber=None, name=None,
                            items=[("Legacy choice", "True", [])])
        metadata = bridge._source_caption(("Legacy choice", 1), 0, 1)
        self.assertEqual("stmt:7#menu:0", metadata["node_id"])
        self.assertEqual(["called", "called"], index_calls)

    def test_text_and_node_limits_bound_traversal_and_cycles(self):
        bridge, unused_labels = self.make_bridge()
        nodes = [self.node("Say", "Line " + str(i), line=i + 1) for i in range(100)]
        for previous, following in zip(nodes, nodes[1:]):
            previous.next = following
        entries, truncated, reason = bridge._collect_route_prediction(nodes[0])
        self.assertEqual(33, len(entries))
        self.assertEqual("Line 1", entries[0]["text"])
        self.assertTrue(truncated)
        self.assertEqual("text_limit", reason)

        nodes[1].next = nodes[0]
        entries, unused_truncated, unused_reason = bridge._collect_route_prediction(nodes[0])
        self.assertEqual(["Line 1"], self.texts(entries))

        current = self.node("Say", "Current")
        sequence = [self.node("Pass", line=i + 2) for i in range(600)]
        current.next = sequence[0]
        for previous, following in zip(sequence, sequence[1:]):
            previous.next = following
        sequence[-1].next = self.node("Say", "Too far", line=602)
        entries, truncated, reason = bridge._collect_route_prediction(current)
        self.assertEqual([], entries)
        self.assertTrue(truncated)
        self.assertEqual("node_limit", reason)

    def test_sender_bounds_serialized_unicode_and_deduplicates_only_same_capture(self):
        bridge, unused_labels = self.make_bridge()
        current = self.node("Say", "Current")
        nodes = [self.node("Say", "界" * 8000 + str(i), line=i + 2) for i in range(40)]
        current.next = nodes[0]
        for previous, following in zip(nodes, nodes[1:]):
            previous.next = following
        self.assertTrue(bridge._report_route_prediction(
            current, "capture-1", "dialogue", "Current", "context", "game/story.rpy:1#say"))
        first = bridge.outbound.get_nowait()
        self.assertEqual("prediction", first["type"])
        self.assertEqual("capture-1", first["anchorId"])
        self.assertLessEqual(len(first["entries"]), 33)
        self.assertLessEqual(len(json.dumps(first, ensure_ascii=False).encode("utf-8")), 48 * 1024)
        self.assertFalse(bridge._report_route_prediction(
            current, "capture-1", "dialogue", "Current", "context", "game/story.rpy:1#say"))
        # Returning/loading back to the same node creates a new capture identity.
        self.assertTrue(bridge._report_route_prediction(
            current, "capture-2", "dialogue", "Current", "context", "game/story.rpy:1#say"))
        second = bridge.outbound.get_nowait()
        self.assertEqual("capture-2", second["anchorId"])
        self.assertEqual(first["entries"], second["entries"])

    def test_dynamic_barrier_sends_a_valid_empty_prediction(self):
        bridge, unused_labels = self.make_bridge()
        current = self.node("Say", "Current")
        current.next = self.node("Jump", expression=True, target="runtime_target")
        self.assertTrue(bridge._report_route_prediction(
            current, "capture-3", "dialogue", "Current", "", "game/story.rpy:1#say"))
        message = bridge.outbound.get_nowait()
        self.assertEqual([], message["entries"])
        self.assertEqual("dynamic_target", message["reason"])
        self.assertTrue(message["truncated"])


if __name__ == "__main__":
    unittest.main()
