"""Screen captions are game data; translation belongs to rendered text only."""
import types
import unittest
from test_bridge_static import load_bridge_class


class ScreenMenuIdentityTests(unittest.TestCase):
    def test_corrupted_cached_color_tag_keeps_native_caption_and_action(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        source='{color=#04d936}Yes'
        item=self.entry(source)
        bridge._store_cached('menu',source,'{颜色=#04d936}是')
        self.show(bridge,[item])
        widget=Widget(source)
        self.assertEqual(source,widget.render())
        self.assertEqual(source,item.caption)
        bridge._store_cached('menu',source,'{color=#04d936}是')
        self.assertEqual('{color=#04d936}是',widget.render())

    def setup_bridge(self, directory=False):
        namespace, bridge_type = load_bridge_class()
        renpy = types.SimpleNamespace(
            config=types.SimpleNamespace(allow_sysfonts=False),
            display=types.SimpleNamespace(behavior=types.SimpleNamespace(Input=type("Input", (), {}))),
            game=types.SimpleNamespace(preferences=types.SimpleNamespace(language="schinese")),
            predicting=lambda: False, redraw=lambda *args: None)
        namespace["renpy"] = renpy
        bridge = bridge_type()
        bridge.enabled = True
        bridge.directory_mode = directory
        bridge.native_language = "schinese"
        bridge._report_native_language_state()
        while not bridge.outbound.empty():
            bridge.outbound.get_nowait()
        now = [0.0]
        bridge._clock = lambda: now[0]
        bridge._queue_next_background_batch = lambda: None

        class Widget:
            tokenized = False
            mask = None
            def __init__(self, source, native_translation=None):
                self.text = [source if native_translation is None else native_translation]
                self.text_parameter = [source]
                self.substitute = True
                self._uses_scope = True
            def set_text(self, text, scope=None, substitute=False, update=True):
                values = text if isinstance(text, list) else [text]
                if update and self.text == values:
                    return False
                self.text_parameter = values
                if update:
                    self.text = values
                return True
            def render(self, *args):
                return self.text[0]
        Widget.set_text = bridge._make_text_set_text_wrapper(Widget.set_text)
        Widget.render = bridge._make_text_render_wrapper(Widget.render)
        return bridge, renpy, Widget, now

    @staticmethod
    def entry(caption, action=None):
        class Entry(tuple):
            pass
        action = object() if action is None else action
        entry = Entry((caption, action, False))
        entry.caption, entry.action, entry.chosen = caption, action, False
        entry.args, entry.kwargs = ("route",), {"flag": True}
        return entry

    def show(self, bridge, items):
        received = []
        bridge._make_show_screen_wrapper(lambda name, **kw: received.append(kw["items"]))("choice", items=items)
        return received[0]

    def test_choice_keeps_rebuilt_status_controls_in_the_ui_layer(self):
        for numeric in (False, True):
            with self.subTest(numeric=numeric):
                bridge, renpy, Widget, _ = self.setup_bridge(True)
                renpy.context = lambda: types.SimpleNamespace(_menu=False)
                sources = []
                for amount, color in ((42,"09c600"),(79,"FFFFFF"),(131,"de0000")):
                    original = ("{b}{size=-13}{alpha=1}{color=7ff3ff}Reputation{/color}: "
                                "{color=" + color + "}" + str(amount) + "{/color}{/alpha}{/size}{/b}")
                    translated = original.replace("Reputation", "声望")
                    sources.append((original,translated))
                    def key(text):
                        return (text.replace("{","{{").replace("}","}}").replace("}"+str(amount)+"{", "}{0}{")
                                if numeric else text)
                    bridge.cache[bridge._cache_key("ui",key(original))] = key(translated)
                bridge.cache_by_text = bridge._build_cache_by_text(bridge.cache)
                bridge._store_cached("menu","Travel","出发")
                bridge._store_cached("ui","Travel","旅行界面")
                choice = self.entry("Travel")
                action = choice.action
                def choose():
                    self.show(bridge,[choice])
                    self.assertEqual("出发",Widget("Travel").render())
                    status = Widget(sources[0][0])
                    for source,expected in sources:
                        status.set_text(source)
                        self.assertEqual(expected,status.render())
                        self.assertEqual("ui",bridge.ui_bindings[id(status)]["kind"])
                        self.assertEqual([source],status.text_parameter)
                        self.assertEqual(expected,Widget(source).render())
                    self.assertEqual("Travel",choice.caption)
                    self.assertIs(action,choice.action)
                    return status
                self.assertEqual(sources[0][1],Widget(sources[0][0]).render())
                retained = bridge._make_menu_wrapper(choose)()
                self.assertEqual(sources[-1][1],retained.render())
                self.assertEqual(sources[-1][1],Widget(sources[-1][0]).render())

    def test_choice_ui_cache_miss_can_be_filled_before_answering(self):
        bridge, renpy, Widget, _ = self.setup_bridge(True)
        renpy.context = lambda: types.SimpleNamespace(_menu=False)
        def choose():
            self.show(bridge,[self.entry("Continue")])
            stat = Widget("Stamina: 25")
            self.assertEqual("Stamina: 25",stat.render())
            self.assertEqual("ui",bridge.ui_bindings[id(stat)]["kind"])
            bridge._store_cached("ui","Stamina: 25","精力：25")
            bridge._apply_ui_cache_reload()
            self.assertEqual("精力：25",stat.render())
        bridge._make_menu_wrapper(choose)()

    def test_raw_choice_caption_does_not_borrow_status_translation(self):
        bridge, renpy, Widget, _ = self.setup_bridge(True)
        renpy.context = lambda: types.SimpleNamespace(_menu=False)
        bridge._store_cached("ui","Wait","等待时间")
        bridge._store_cached("ui","Energy: 10","精力：10")
        def choose():
            entry = self.entry("Wait")
            bridge._prepare_menu([entry])
            self.assertEqual("Wait",Widget("Wait").render())
            self.assertEqual("精力：10",Widget("Energy: 10").render())
        bridge._make_menu_wrapper(choose)()

    def test_image_controls_preserve_exact_identity_without_visible_text_requests(self):
        for directory in (False, True):
            with self.subTest(directory=directory):
                bridge, _, _, now = self.setup_bridge(directory)
                items = [self.entry(text) for text in ("SLOW", "FAST", "END", "CUM")]
                for entry in items:
                    bridge._store_cached("menu", entry.caption, "中文按钮")
                original = list(items)
                received = self.show(bridge, items)
                images = {"SLOW": "slow.png", "FAST": "fast.png", "END": "end.png", "CUM": "cum.png"}
                self.assertEqual(list(images.values()), [images[i.caption] for i in received])
                for old, current in zip(original, received):
                    self.assertIs(old, current)
                    self.assertIs(old.action, current.action)
                    self.assertEqual(old[0], current.caption)
                    self.assertEqual(("route",), current.args)
                    self.assertEqual({"flag": True}, current.kwargs)
                now[0] = 2
                bridge._submit_stable_text()
                self.assertEqual({}, bridge.menu_waiting)
                self.assertEqual({}, bridge.ui_bindings)
                self.assertTrue(bridge.outbound.empty())

    def test_regular_text_cached_and_quality_upgrade_leave_caption_and_action_unchanged(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        entry = self.entry("Continue (F)")
        items = self.show(bridge, [entry])
        bridge._store_cached("menu", "Continue (F)", "继续（F）")
        widget = Widget(entry.caption)
        parameter = widget.text_parameter
        self.assertEqual("继续 (F)", widget.render())
        self.assertIs(parameter, widget.text_parameter)
        self.assertTrue(widget._uses_scope)
        bridge._store_cached("menu", "Continue (F)", "接着走 (F)")
        bridge._apply_ui_cache_reload()
        self.assertEqual("接着走 (F)", widget.text[0])
        self.assertIs(entry, items[0])
        self.assertEqual("Continue (F)", entry.caption)
        self.assertIs(entry[1], entry.action)

    def test_native_string_already_translated_is_bound_by_original_parameter(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        items = self.show(bridge, [self.entry("END")])
        bridge._store_cached("menu", "END", "结束")
        widget = Widget("END", "结束")
        self.assertEqual("结束", widget.render())
        self.assertEqual("结束", bridge.ui_bindings[id(widget)]["translation"])
        bridge._store_cached("menu", "END", "结束动画")
        bridge._apply_ui_cache_reload()
        self.assertEqual("结束动画", widget.text[0])
        self.assertEqual("END", items[0].caption)

    def test_uncached_visible_caption_waits_then_async_translation_updates_only_widget(self):
        bridge, _, Widget, now = self.setup_bridge()
        items = self.show(bridge, [self.entry("Continue")])
        widget = Widget("Continue")
        self.assertEqual("Continue", widget.render())
        bridge._submit_stable_text()
        self.assertFalse(bridge.request_entries)
        now[0] = 0.1
        bridge._submit_stable_text()
        request_id = next(iter(bridge.request_entries))
        bridge._apply_message({"type": "translation", "id": request_id, "kind": "menu",
                               "text": "Continue", "translation": "继续"})
        self.assertEqual("继续", widget.text[0])
        self.assertEqual("Continue", items[0].caption)

    def test_failed_visible_caption_obeys_retry_delay(self):
        bridge, _, Widget, now = self.setup_bridge()
        self.show(bridge, [self.entry("Continue")])
        widget = Widget("Continue")
        widget.render()
        now[0] = .1
        bridge._submit_stable_text()
        request_id = next(iter(bridge.request_entries))
        bridge._apply_message({"type": "translation_failed", "id": request_id,
                               "kind": "menu", "text": "Continue"})
        now[0] = 1
        widget.render()
        bridge._submit_stable_text()
        self.assertFalse(bridge.request_entries)
        now[0] = 5.2
        widget.render()
        bridge._submit_stable_text()
        self.assertEqual(1, len(bridge.request_entries))

    def test_closed_replaced_and_reused_menu_bindings_reject_late_results(self):
        for change in ("closed", "slot", "caption", "action", "widget"):
            with self.subTest(change=change):
                bridge, _, Widget, now = self.setup_bridge()
                items = self.show(bridge, [self.entry("Continue")])
                widget = Widget("Continue")
                widget.render()
                now[0] = .1
                bridge._submit_stable_text()
                request_id = next(iter(bridge.request_entries))
                if change == "closed":
                    bridge.menu_sources.clear()
                elif change == "slot":
                    items[0] = self.entry("New choice")
                elif change == "caption":
                    items[0].caption = "New choice"
                elif change == "action":
                    items[0].action = object()
                else:
                    widget.set_text("New visible text")
                bridge._apply_message({"type": "translation", "id": request_id, "kind": "menu",
                                       "text": "Continue", "translation": "继续"})
                self.assertNotEqual("继续", widget.text[0])

    def test_switched_native_language_keeps_translation_but_prediction_is_untouched(self):
        for mode in ("inactive", "prediction"):
            with self.subTest(mode=mode):
                bridge, renpy, Widget, _ = self.setup_bridge(True)
                bridge._store_cached("menu", "END", "结束")
                if mode == "inactive":
                    renpy.game.preferences.language = None
                    bridge._native_language_active()
                    bridge._store_cached("menu", "END", "结束")
                else:
                    renpy.predicting = lambda: True
                items = self.show(bridge, [self.entry("END")])
                widget = Widget("END")
                self.assertEqual("结束" if mode == "inactive" else "END", widget.render())
                self.assertEqual("END", items[0].caption)

    def test_contextual_duplicate_captions_are_not_guessed(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        items = self.show(bridge, [self.entry("Continue"), self.entry("Continue")])
        for index, entry in enumerate(items):
            bridge.menu_sources[id(entry)]["context"] = "route:" + str(index)
            bridge._store_cached("menu", "Continue", "不同译文" + str(index), "route:" + str(index))
        widget = Widget("Continue")
        self.assertEqual("Continue", widget.render())
        self.assertNotIn(id(widget), bridge.ui_bindings)

    @staticmethod
    def script_menu(bridge, *labels):
        node = type("Menu", (), {})()
        node.filename, node.linenumber, node.name = "game/test.rpy", 10, "station"
        node.items = [(label, True, []) for label in labels]
        bridge._current_ast_node = lambda: node
        bridge._report_route_prediction = lambda *args: False
        return [bridge._entry_context(bridge._node_id(node, {}, "#menu:" + str(index)))
                for index in range(len(labels))]

    def test_reordered_and_filtered_choices_keep_action_style_shortcuts_and_context(self):
        for screen in (False, True):
            for filtered in (False, True):
                with self.subTest(screen=screen, filtered=filtered):
                    bridge, _, Widget, _ = self.setup_bridge(True)
                    east, west = self.script_menu(bridge, "Choose east", "Choose west (R)")
                    bridge._store_cached("menu", "Choose east", "向东（F）", east)
                    bridge._store_cached("menu", "Choose west (R)", "向西 (R)", west)
                    labels = ["{color=#04d936}{i}Choose west (R){/i}{/color} (disabled)",
                              "{b}Choose east (F){/b}"]
                    expected = ["{color=#04d936}{i}向西 (R){/i}{/color} (disabled)", "{b}向东 (F){/b}"]
                    if filtered:
                        labels, expected = labels[:1], expected[:1]
                    entries = [self.entry(label) for label in labels]
                    actions = [e.action for e in entries]
                    if screen:
                        self.show(bridge, entries)
                        self.assertEqual(expected, [Widget(e.caption).render() for e in entries])
                        self.assertEqual(labels, [e.caption for e in entries])
                    else:
                        bridge._prepare_menu(entries)
                        self.assertEqual(expected, [e.caption for e in entries])
                    self.assertEqual([west, east][:len(labels)],
                                     [bridge.menu_sources[id(e)]["context"] for e in entries])
                    for entry, action in zip(entries, actions):
                        self.assertIs(action, entry.action)
                        self.assertIs(action, entry[1])

    def test_same_count_does_not_prove_position_and_exact_shortcut_entry_wins(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        self.script_menu(bridge, "Open", "Open (F)")
        bridge._store_cached("menu", "Open", "打开")
        bridge._store_cached("menu", "Open (F)", "开门")
        entries = self.show(bridge, [self.entry("Open (F)"), self.entry("Close")])
        self.assertEqual("开门 (F)", Widget("Open (F)").render())
        self.assertEqual("Close", Widget("Close").render())
        self.assertIsNone(bridge.menu_sources[id(entries[1])]["node_id"])

    def test_option_cannot_borrow_ui_dialogue_or_a_single_other_branch(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        contexts = self.script_menu(bridge, "Save", "Leave", "Wait")
        bridge._store_cached("ui", "Save", "保存界面")
        bridge._store_cached("menu", "Leave", "退出队伍", "party")
        bridge._store_cached("dialogue", "Wait", "等一下")
        labels = ["Save", "Leave", "Wait"]
        self.show(bridge, [self.entry(label) for label in labels])
        widgets = [Widget(label) for label in labels]
        self.assertEqual(labels, [w.render() for w in widgets])
        bridge._store_cached("menu", "Leave", "离开", contexts[1])
        bridge._store_cached("menu", "Wait", "等待")
        self.assertEqual(["Save", "离开", "等待"], [w.render() for w in widgets])

    def test_conflicting_duplicate_script_labels_do_not_use_generic_choice(self):
        for screen in (False, True):
            bridge, _, Widget, _ = self.setup_bridge(True)
            contexts = self.script_menu(bridge, "Take it", "Take it")
            for context, translated in zip(contexts, ["拿走", "接受"]):
                bridge._store_cached("menu", "Take it", translated, context)
            bridge._store_cached("menu", "Take it", "共用")
            entries = [self.entry("Take it"), self.entry("Take it")]
            if screen:
                self.show(bridge, entries)
                self.assertEqual("Take it", Widget("Take it").render())
            else:
                bridge._prepare_menu(entries)
            self.assertEqual(["Take it", "Take it"], [e.caption for e in entries])
            self.assertFalse(bridge.menu_waiting)

    def test_real_button_action_disambiguates_and_late_action_change_is_rejected(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        entries = self.show(bridge, [self.entry("Take it"), self.entry("Take it")])
        bridge._store_cached("ui", "Take it", "界面")
        for entry, context, translated in zip(entries, ("pick", "accept"), ("拿走", "接受")):
            bridge.menu_sources[id(entry)]["context"] = context
            bridge._store_cached("menu", "Take it", translated, context)
        render = bridge._make_choice_button_render_wrapper(lambda button: button._main.render())
        buttons = []
        for action in (object(), entries[1].action, entries[0].action):
            button = type("Button", (), {})()
            button._main, button.action = Widget("Take it"), action
            buttons.append(button)
        self.assertEqual(["界面", "接受", "拿走"], [render(button) for button in buttons])
        self.assertIsNone(bridge._rendering_choice_button)
        buttons[1].action = object()
        bridge._store_cached("menu", "Take it", "新译文", "accept")
        bridge._apply_ui_cache_reload()
        self.assertEqual(["接受"], buttons[1]._main.text)

    def test_same_caption_hud_uses_its_own_cached_ui_during_a_choice(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        bridge._store_cached("ui", "Wait", "等待时间")
        bridge._store_cached("menu", "Wait", "等候")
        retained = Widget("Wait")
        self.assertEqual("等待时间", retained.render())
        def choose():
            self.show(bridge, [self.entry("Wait")])
            choice, hud = Widget("Wait"), Widget("Wait")
            self.assertEqual("等候", choice.render())
            self.assertEqual("等待时间", hud.render())
            self.assertEqual("等待时间", retained.render())
            self.assertEqual("ui", bridge.ui_bindings[id(hud)]["kind"])
            self.assertEqual("menu", bridge.ui_bindings[id(choice)]["kind"])
        bridge._make_menu_wrapper(choose)()

    def test_identified_hud_rendered_before_the_choice_is_still_ui(self):
        bridge, renpy, Widget, _ = self.setup_bridge(True)
        choice_screen, hud_screen = object(), object()
        current = [hud_screen]
        renpy.display.screen = types.SimpleNamespace(
            current_screen=lambda: current[0],
            get_screen=lambda name, layer: choice_screen if name == "choice" else None)
        bridge._store_cached("ui", "Wait", "等待时间")
        bridge._store_cached("menu", "Wait", "等候")
        self.show(bridge, [self.entry("Wait")])
        hud = Widget("Wait")
        self.assertEqual("等待时间", hud.render())
        current[0] = choice_screen
        self.assertEqual("等候", Widget("Wait").render())
        self.assertEqual("ui", bridge.ui_bindings[id(hud)]["kind"])

    def test_button_added_style_reapplied_exactly_once_after_cache_refresh(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        self.script_menu(bridge, "Choose west")
        bridge._store_cached("menu", "Choose west", "向西 (R)")
        entry = self.entry("Choose west (R)")
        self.show(bridge, [entry])
        button = type("Button", (), {})()
        button.action = [object(), entry.action]
        button._main = Widget("{i}Choose west (R){/i} (disabled)")
        render = bridge._make_choice_button_render_wrapper(lambda b: b._main.render())
        self.assertEqual("{i}向西 (R){/i} (disabled)", render(button))
        bridge._store_cached("menu", "Choose west", "往西走")
        bridge._apply_ui_cache_reload()
        self.assertEqual("{i}往西走 (R){/i} (disabled)", render(button))
        self.assertEqual("Choose west (R)", entry.caption)

    def test_reversed_live_replies_keep_style_and_entry_identity(self):
        bridge, _, Widget, now = self.setup_bridge()
        self.script_menu(bridge, "Choose east", "Choose west")
        entries = self.show(bridge, [self.entry("{i}Choose west{/i}"), self.entry("Choose east (F)")])
        widgets = [Widget(e.caption) for e in entries]
        self.assertEqual([e.caption for e in entries], [w.render() for w in widgets])
        now[0] = .2
        bridge._submit_stable_text()
        replies = list(bridge.request_entries.items())
        self.assertEqual(2, len(replies))
        values = {"Choose east": "向东", "Choose west": "向西"}
        for request_id, data in reversed(replies):
            bridge._apply_message(dict(type="translation", id=request_id, kind="menu",
                                       context=data["context"], text=data["text"],
                                       translation=values[data["text"]]))
        self.assertEqual(["{i}向西{/i}", "向东 (F)"], [w.text[0] for w in widgets])

    def test_visible_menu_prediction_keeps_verified_capture_anchor(self):
        bridge, _, Widget, _ = self.setup_bridge(True)
        node = object()
        bridge._current_ast_node = lambda: node
        predictions = []
        bridge._report_route_prediction = lambda *args: predictions.append(args)
        self.show(bridge, [self.entry("Continue")])
        widget = Widget("Continue")
        widget.render()
        capture = bridge.outbound.get_nowait()
        self.assertEqual("capture", capture["type"])
        self.assertTrue(capture["route_anchor"])
        self.assertIs(node, predictions[0][0])
        self.assertEqual(capture["id"], predictions[0][1])

    def test_menu_lifecycle_releases_cached_text_bindings_and_preserves_unrelated_ui(self):
        for ending in ("return", "new-menu", "language"):
            with self.subTest(ending=ending):
                bridge, renpy, Widget, _ = self.setup_bridge(True)
                retained_widgets = []
                ordinary = {"kind": "ui"}
                bridge.ui_bindings[-1] = ordinary
                def display_menu():
                    self.show(bridge, [self.entry("Continue")])
                    retained_widgets.append(Widget("Continue"))
                    retained_widgets[0].render()
                    self.assertEqual("menu", bridge.ui_bindings[id(retained_widgets[0])]["kind"])
                if ending == "return":
                    bridge._make_menu_wrapper(display_menu)()
                else:
                    display_menu()
                    if ending == "new-menu":
                        bridge._make_menu_wrapper(lambda **kwargs: None)(interact=False)
                    else:
                        renpy.game.preferences.language = None
                        bridge.enabled = True
                        bridge._install_hooks = lambda: None
                        bridge.pump()
                self.assertNotIn(id(retained_widgets[0]), bridge.ui_bindings)
                if ending == "language":
                    self.assertNotIn(-1, bridge.ui_bindings)
                else:
                    self.assertIs(ordinary, bridge.ui_bindings[-1])
                self.assertFalse(bridge.menu_sources)


if __name__ == "__main__":
    unittest.main()
