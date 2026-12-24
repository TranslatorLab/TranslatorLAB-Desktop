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
