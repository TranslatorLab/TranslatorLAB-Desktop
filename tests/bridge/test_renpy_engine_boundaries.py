import unittest
from types import SimpleNamespace as NS

from test_bridge_static import load_bridge_class
from fixtures.renpy85_dialogue_contract import DialogueTextTags


class NativeText:
    """Native set_text contract: provenance is updated even for equal pixels."""
    def __init__(self, source):
        self.text = [source]
        self.text_parameter = [source]
        self.substitute = False
        self._uses_scope = False
        self.locked = False
        self.start = None
        self.end = None
        self.slow = True
        self.afm_start = 0

    def set_text(self, text, scope=None, substitute=False, update=True):
        if self.locked:
            return False
        parameter = text if isinstance(text, list) else [text]
        self.text_parameter = parameter
        values = [value.replace('[label]', scope['label'])
                  if scope and substitute else value for value in parameter]
        self._uses_scope = bool(scope and substitute)
        if values == self.text:
            return False
        if update:
            self.text = values
        return True


class ChoiceReturn:
    def __init__(self, label, value, location=None):
        self.label, self.value, self.location = label, value, location


def engine_bridge():
    namespace, bridge_type = load_bridge_class()
    engine = NS(
        ui=NS(ChoiceReturn=ChoiceReturn),
        character=NS(DialogueTextTags=DialogueTextTags),
        config=NS(narrator_menu=False),
        game=NS(context=lambda: NS(current='menu-node'), preferences=NS(language='zh')),
        has_screen=lambda name: False,
        redraw=lambda *args: None,
    )
    namespace['renpy'] = engine
    bridge = bridge_type()
    bridge.enabled = True
    bridge._record_runtime_progress = lambda *args, **kwargs: False
    bridge._record_runtime_source = lambda *args, **kwargs: False
    bridge._start_background_prefetch = lambda *args: None
    bridge._report_route_prediction = lambda *args, **kwargs: None
    return namespace, engine, bridge


class RenPyEngineBoundaryTests(unittest.TestCase):
    def test_raw_menu_captions_do_not_become_persistent_choice_keys(self):
        namespace, engine, bridge = engine_bridge()
        bridge._store_cached('menu', 'Open door', '开门')
        original = [('Open door', 'open')]
        chosen = {}
        received = []

        def native_menu(items, **kwargs):
            for label, value in items:
                action = value if isinstance(value, ChoiceReturn) else ChoiceReturn(label, value, 'menu-node')
                received.append((label, action))
                chosen[(action.location, action.label)] = True
                return action.value

        result = bridge._make_display_menu_wrapper(native_menu)(original, screen='missing')
        self.assertEqual('open', result)
        self.assertEqual('开门', received[0][0])
        self.assertEqual({('menu-node', 'Open door'): True}, chosen)
        self.assertEqual([('Open door', 'open')], original)

    def test_raw_menu_keeps_existing_choice_action_and_caption_none(self):
        namespace, engine, bridge = engine_bridge()
        action = ChoiceReturn('Open door', 7, 'original-location')
        source = [('Prompt', None), ('Open door', action)]
        protected = bridge._protect_raw_menu_identity(source)
        self.assertIsNone(protected[0][1])
        self.assertIs(action, protected[1][1])
        self.assertEqual('original-location', protected[1][1].location)
        self.assertIsNot(source, protected)

    def test_raw_menu_missing_identity_api_keeps_native_caption(self):
        namespace, engine, bridge = engine_bridge()
        del engine.ui.ChoiceReturn
        bridge._store_cached('menu', 'Open door', '开门')
        received = []
        bridge._make_display_menu_wrapper(
            lambda items, **kwargs: received.append(items))([('Open door', 1)])
        self.assertEqual('Open door', received[0][0][0])

    def test_equal_native_pixels_retire_old_source_before_render_and_cache_refresh(self):
        namespace, engine, bridge = engine_bridge()
        bridge.directory_mode = True
        bridge.ui_text_original_set_text = NativeText.set_text
        widget = NativeText('Open')
        binding = bridge._register_ui_binding(widget, bridge._ui_generation(widget), 'Open', 'Open')
        self.assertTrue(bridge._apply_ui_binding(binding, '打开', False))
        result = bridge._make_text_set_text_wrapper(NativeText.set_text)(widget, '打开')
        self.assertIs(False, result)
        self.assertNotIn(id(widget), bridge.ui_bindings)
        bridge._make_text_render_wrapper(lambda *args: None)(widget)
        bridge._store_cached('ui', 'Open', '开放')
        bridge._apply_ui_cache_reload()
        self.assertEqual(['打开'], widget.text)
        self.assertEqual(['打开'], widget.text_parameter)

    def test_equal_scope_result_retire_old_binding_for_reused_screen_template(self):
        namespace, engine, bridge = engine_bridge()
        widget = NativeText('Open')
        widget.text_parameter = ['[label]']
        widget.substitute, widget._uses_scope = True, True
        binding = bridge._register_ui_binding(widget, bridge._ui_generation(widget), 'Open', 'Open')
        bridge.ui_text_original_set_text = NativeText.set_text
        self.assertTrue(bridge._apply_ui_binding(binding, '打开', False))
        result = bridge._make_text_set_text_wrapper(NativeText.set_text)(
            widget, widget.text_parameter, {'label': '打开'}, True, True)
        self.assertIs(False, result)
        self.assertEqual(['[label]'], widget.text_parameter)
        self.assertNotIn(id(widget), bridge.ui_bindings)

    def test_locked_and_update_false_do_not_retire_unapplied_bindings(self):
        for locked_return in (None, False):
            namespace, engine, bridge = engine_bridge()
            widget = NativeText('Open')
            binding = bridge._register_ui_binding(widget, bridge._ui_generation(widget), 'Open', 'Open')
            widget.locked = True
            wrapped = bridge._make_text_set_text_wrapper(lambda *args, **kwargs: locked_return)
            wrapped(widget, 'Close', update=True)
            self.assertIs(binding, bridge.ui_bindings[id(widget)])
            widget.locked = False
            wrapped = bridge._make_text_set_text_wrapper(NativeText.set_text)
            wrapped(widget, 'Close', update=False)
            self.assertIs(binding, bridge.ui_bindings[id(widget)])
            self.assertEqual(['Open'], widget.text)

    def test_late_translation_maps_each_native_pause_segment(self):
        for separator in ('{w}', '{w=0.7}', '{p}', '{p=0.3}', '{nw=0.6}'):
            namespace, engine, bridge = engine_bridge()
            source = 'First part.' + separator + 'Hidden until native advance.'
            target = '第一部分。' + separator + '遵守原生推进时机。'
            original_dtt, target_dtt = DialogueTextTags(source), DialogueTextTags(target)
            for index in range(len(original_dtt.pause_start)):
                widget = NativeText(original_dtt.text)
                widget.start, widget.end = original_dtt.pause_start[index], original_dtt.pause_end[index]
                widget.afm_start = original_dtt.afm_start[index]
                current = {'widget': widget, 'expected_display': original_dtt.text}
                self.assertEqual((True, 'applied'), bridge._apply_dialogue(current, target))
                self.assertEqual((target_dtt.pause_start[index], target_dtt.pause_end[index]), (widget.start, widget.end))
                self.assertEqual(target_dtt.afm_start[index], widget.afm_start)
                self.assertEqual(original_dtt.pause_delay, target_dtt.pause_delay)
                if index == 0:
                    self.assertLess(widget.end, len(widget.text[0]))
                    self.assertEqual('第一部分。', widget.text[0][widget.start:widget.end])

    def test_late_translation_keeps_all_at_once_policy(self):
        namespace, engine, bridge = engine_bridge()
        source, target = 'A{w}B{p}C', '甲甲{w}乙乙{p}丙丙'
        old, new = DialogueTextTags(source), DialogueTextTags(target)
        widget = NativeText(old.text)
        widget.start, widget.end = old.pause_start[0], old.pause_end[-1]
        self.assertEqual((True, 'applied'), bridge._apply_dialogue({'widget': widget, 'expected_display': old.text}, target))
        self.assertEqual((new.pause_start[0], new.pause_end[-1]), (widget.start, widget.end))

    def test_unmatched_pause_or_changed_delay_keeps_original_widget(self):
        for target in ('甲乙', '甲{w=0.5}乙', '甲{p}乙'):
            namespace, engine, bridge = engine_bridge()
            source = 'A{w}B'
            dtt = DialogueTextTags(source)
            widget = NativeText(dtt.text)
            widget.start, widget.end = dtt.pause_start[0], dtt.pause_end[0]
            self.assertEqual((False, 'dialogue_segment_unmatched'),
                             bridge._apply_dialogue({'widget': widget, 'expected_display': dtt.text}, target))
            self.assertEqual([dtt.text], widget.text)
            self.assertEqual((0, 1), (widget.start, widget.end))

    def test_missing_pause_parser_and_unknown_custom_slice_keep_original_text(self):
        for has_parser in (False, True):
            namespace, engine, bridge = engine_bridge()
            if not has_parser:
                del engine.character.DialogueTextTags
            widget = NativeText('A{w}B')
            widget.start, widget.end = 0, 2 if has_parser else 1
            self.assertEqual((False, 'dialogue_segment_unmatched'), bridge._apply_dialogue(
                {'widget': widget, 'expected_display': 'A{w}B'}, '甲甲{w}乙乙'))
            self.assertEqual(['A{w}B'], widget.text)

    def test_done_fast_and_polished_translation_keep_the_active_native_slice(self):
        for source, first, polished in (
                ('Before{fast}A{w}B', '之前{fast}甲{w}乙', '更长的之前{fast}甲甲{w}乙乙'),
                ('A{done}Unshown', '甲{done}不展示', '甲甲{done}仍不展示')):
            namespace, engine, bridge = engine_bridge()
            original = DialogueTextTags(source)
            widget = NativeText(original.text)
            widget.start, widget.end = original.pause_start[0], original.pause_end[0]
            current = {'widget': widget, 'expected_display': original.text}
            self.assertEqual((True, 'applied'), bridge._apply_dialogue(current, first))
            self.assertEqual((True, 'applied'), bridge._apply_dialogue(current, polished))
            expected = DialogueTextTags(polished)
            self.assertEqual((expected.pause_start[0], expected.pause_end[0]), (widget.start, widget.end))

    def test_legacy_parser_without_afm_start_keeps_pause_ranges(self):
        namespace, engine, bridge = engine_bridge()

        class LegacyDialogueTags(DialogueTextTags):
            def __init__(self, text):
                super().__init__(text)
                del self.afm_start

        engine.character.DialogueTextTags = LegacyDialogueTags
        widget = NativeText('A{w}B')
        widget.start, widget.end = 0, 1
        self.assertEqual((True, 'applied'), bridge._apply_dialogue({'widget': widget, 'expected_display': 'A{w}B'}, '甲甲{w}乙乙'))
        self.assertEqual((0, 2), (widget.start, widget.end))

    def test_custom_widget_id_preserves_dialogue_cache_instead_of_generic_ui(self):
        for legacy in (False, True):
            namespace, engine, bridge = engine_bridge()
            bridge.directory_mode = True
            bridge.ui_text_original_set_text = NativeText.set_text
            Say = type('Say', (), {})
            node = Say()
            node.what, node.who, node.name = 'Fine', 'e', ('scene', 10)
            node.filename, node.linenumber = 'game/script.rpy', 10
            bridge._current_ast_node = lambda: node
            context = bridge._dialogue_plan(None, 'Fine')[1]['context']
            bridge._store_cached('dialogue', 'Fine', '行吧', context)
            bridge._store_cached('ui', 'Fine', '精细')
            widget = NativeText('Fine')
            locator = ('custom_say', 'dialogue_body', 'screens')
            lookups = []

            def getter(screen, widget_id, layer):
                lookups.append((screen, widget_id, layer))
                return widget if (screen, widget_id, layer) == locator else None

            if legacy:
                engine.display = NS(screen=NS(get_widget=getter))
            else:
                engine.get_displayable = getter

            def show(who, what):
                widget.set_text(what)
                return locator

            def native_say(who, what, show_function, interact):
                result = show_function(who, what)
                self.assertEqual(locator, result)
                bridge._submit_stable_text()
                bridge._make_text_render_wrapper(lambda *args: None)(widget)
                return widget

            result = bridge._make_say_wrapper(native_say)(None, 'Fine', show, True)
            self.assertEqual(['行吧'], result.text)
            self.assertTrue(lookups)
            self.assertTrue(all(item[1] == 'dialogue_body' for item in lookups))


if __name__ == '__main__':
    unittest.main()
