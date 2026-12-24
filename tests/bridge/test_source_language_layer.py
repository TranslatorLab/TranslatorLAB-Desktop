import types
import unittest

from test_bridge_static import load_bridge_class


class SourceLanguageTraversalTests(unittest.TestCase):
    def test_auto_plan_wins_at_start_until_the_player_changes_the_layer(self):
        bridge, prefs, _, _, _, env = self.bridge([], language="russian")
        bridge.source_language = "auto"
        bridge.auto_source = "en"
        bridge.source_renpy_language = "english"
        env["renpy"].translation = types.SimpleNamespace(translate_string=lambda text,language=None:
            {"english":"Go home", "japanese":"家に帰る", "russian":"Домой"}.get(language,text))
        self.assertEqual("Go home", bridge._source_layer_menu_text("Домой"))
        bridge._native_language_active()
        prefs.language = "japanese"
        bridge._native_language_active()
        self.assertEqual("家に帰る",bridge._source_layer_menu_text("Домой"))

    def test_auto_base_language_is_selected_at_most_once(self):
        bridge, prefs, _, _, _, env = self.bridge([], language="russian")
        bridge.auto_source = "en"
        bridge.native_language = bridge.source_renpy_language = ""
        calls = []
        engine = env["renpy"]
        engine.config.start_callbacks = []
        engine.change_language = calls.append
        bridge._select_auto_base()
        for callback in list(engine.config.start_callbacks):
            callback()
        self.assertEqual([None],calls)
        self.assertEqual([],engine.config.start_callbacks)

    def test_auto_menu_resolves_the_actual_selected_layer_after_every_switch(self):
        menu = self.node("Menu", items=[("Исходный выбор", "True", [])])
        bridge, preferences, _, _, _, namespace = self.bridge([menu], language=None)
        bridge.source_language = "auto"
        bridge.source_renpy_language = "english"
        calls = []
        tables = {"english": "English choice", "japanese": "日本語の選択", "russian": "Русский выбор"}

        def translate(text, language=None):
            calls.append(language)
            return tables.get(language, text)

        namespace["renpy"].translation = types.SimpleNamespace(translate_string=translate)
        for language in ("russian", "english", "japanese", None):
            preferences.language = language
            bridge._native_language_active()
            value = bridge._node_entries(menu, "current", {})[0]["text"]
            self.assertEqual(tables.get(language, "Исходный выбор"), value)
        self.assertEqual(["russian", "english", "japanese"], calls)
        self.assertEqual("english", bridge.source_renpy_language)

    def test_live_default_translate_say_uses_the_current_engine_layer_not_base_template(self):
        base = self.node("TranslateSay", "Исходная фраза [hero]", identifier="start_a", language=None)
        bridge, preferences, defaults, translated, _, _ = self.bridge([base], language="english")
        defaults["start_a"] = base
        for language, text in (("english", "English [hero]"), ("japanese", "日本語 [hero]")):
            translated[("start_a", language)] = self.node("TranslateSay", text, line=10,
                                                          identifier="start_a", language=language)
        bridge.source_language = "auto"
        bridge._current_ast_node = lambda: base
        for language, text in (("english", "English [hero]"), ("japanese", "日本語 [hero]"),
                               (None, "Исходная фраза [hero]")):
            preferences.language = language
            bridge._native_language_active()
            _, metadata, _ = bridge._dialogue_plan(None, text.replace("[hero]", "Alice"))
            self.assertEqual(text, metadata["text"])

    def test_language_lookup_failure_uses_visible_dialogue_without_wrong_source_anchor(self):
        base = self.node("TranslateSay", "Old Russian base.", identifier="start_a", language=None)
        bridge, _, _, _, _, namespace = self.bridge([base], language="english")
        namespace["renpy"].game.script.translator.lookup_translate = lambda *args: None
        bridge._current_ast_node = lambda: base
        node, metadata, _ = bridge._dialogue_plan(None, "Visible actual English.")
        self.assertIsNone(node)
        self.assertEqual("Visible actual English.", metadata["text"])
        self.assertIsNone(metadata["node_id"])

    def test_old_source_route_cursor_cannot_continue_after_native_language_switch(self):
        current = self.node("Say", "Current source.")
        tail = current
        for index in range(125):
            tail.next = self.node("Say", "Following " + str(index), line=index + 2)
            tail = tail.next
        bridge, preferences, _, _, _, _ = self.bridge([current], language="russian")
        bridge.local_translation = True
        bridge._report_native_language_state()
        bridge._report_route_prediction(current, "old-capture", "dialogue", current.what)
        message = bridge._route_continuation["message"]
        preferences.language = "english"
        request = dict(type="prediction_continue", version=1, anchorId="old-capture",
                       cursor=message["cursor"], id="request")
        self.assertFalse(bridge._continue_route_prediction(request))
        self.assertIsNone(bridge._route_continuation)

    def node(self, kind, text=None, line=1, **attributes):
        def cannot_execute(unused):
            self.fail("Source-layer prediction must not execute/predict game statements")
        node = type(kind, (object,), {"execute": cannot_execute, "predict": cannot_execute})()
        node.next = None
        node.filename = "game/story.rpy"
        node.linenumber = line
        node.name = ("story", line)
        if text is not None:
            node.what = text
            node.who = None
        for key, value in attributes.items():
            setattr(node, key, value)
        return node

    def bridge(self, nodes, language="live_translator_schinese"):
        namespace, bridge_type = load_bridge_class()
        preferences = types.SimpleNamespace(language=language)
        defaults, translated = {}, {}
        calls = []

        def lookup(identifier, alternate=None):
            calls.append((identifier, alternate))
            # Same data-only resolution and return type as Ren'Py 8.3.
            block = translated.get((identifier, preferences.language))
            if block is None:
                block = defaults[identifier]
            return block if block.__class__.__name__ == "TranslateSay" else block.block[0]

        script = types.SimpleNamespace(all_stmts=nodes,
            translator=types.SimpleNamespace(lookup_translate=lookup))
        namespace["renpy"] = types.SimpleNamespace(game=types.SimpleNamespace(script=script, preferences=preferences),
            config=types.SimpleNamespace(narrator_menu=False))
        bridge = bridge_type()
        bridge.enabled = True
        bridge.directory_mode = True
        return bridge, preferences, defaults, translated, calls, namespace

    def test_default_translate_dispatches_to_active_english_clone_and_continues_after_multi_say(self):
        current = self.node("Say", "Current English.")
        original = self.node("Say", "원래 한국어", 3)
        source = self.node("Translate", language=None, identifier="start_a", block=[original])
        first = self.node("Say", "First English.", 10)
        second = self.node("Say", "Second English [name].", 11)
        after = self.node("Say", "After the block.", 12)
        first.next = second
        second.next = after
        clone = self.node("Translate", language="live_translator_schinese", block=[first, second])
        clone.identifier = "start_a"
        current.next = source
        source.next = original
        original.next = after
        bridge, _, defaults, translated, _, _ = self.bridge([source, original, clone, first, second, after])
        defaults["start_a"] = source
        translated[("start_a", "live_translator_schinese")] = clone
        bridge._script_index = lambda: self.fail("Bounded route may not scan all_stmts")
        rows, truncated, reason = bridge._collect_route_prediction(current)
        self.assertEqual(["First English.", "Second English [name].", "After the block."], [r["text"] for r in rows])
        self.assertFalse(truncated)
        self.assertEqual("complete", reason)

    def test_default_translate_say_optimization_resolves_before_collecting_text(self):
        current = self.node("TranslateSay", "현재 한국어", identifier="start_a", language=None)
        following = self.node("TranslateSay", "다음 한국어", 2, identifier="start_b", language=None)
        first_clone = self.node("TranslateSay", "Current English.", 20, identifier="start_a", language="live_translator_schinese")
        next_clone = self.node("TranslateSay", "Next English.", 21, identifier="start_b", language="live_translator_schinese")
        current.next = following
        first_clone.next = following
        bridge, _, defaults, translated, _, _ = self.bridge([current, following, first_clone, next_clone])
        defaults.update(start_a=current, start_b=following)
        translated[("start_a", "live_translator_schinese")] = first_clone
        translated[("start_b", "live_translator_schinese")] = next_clone
        rows, _, _ = bridge._collect_route_prediction(current)
        self.assertEqual(["Next English."], [r["text"] for r in rows])

    def test_background_index_excludes_original_and_other_language_children(self):
        original = self.node("Say", "원래 한국어")
        source = self.node("Translate", language=None, identifier="start_a", block=[original])
        english = self.node("Say", "Visible English.", 10)
        target = self.node("Translate", language="live_translator_schinese", identifier="start_a", block=[english])
        russian = self.node("Say", "Русский", 30)
        other = self.node("Translate", language="russian", identifier="start_a", block=[russian])
        bridge, _, defaults, translated, _, _ = self.bridge([source, original, target, english, other, russian])
        defaults["start_a"] = source
        translated[("start_a", "live_translator_schinese")] = target
        rows = bridge._build_background_catalog(source, None)
        self.assertEqual(["Visible English."], [r["text"] for r in rows])
        self.assertIn(id(original), bridge.inactive_translation_nodes)
        self.assertIn(id(russian), bridge.inactive_translation_nodes)

    def test_switching_language_rebuilds_inactive_index(self):
        original = self.node("Say", "Original source.")
        source = self.node("Translate", language=None, identifier="start_a", block=[original])
        english = self.node("Say", "Visible English.", 10)
        target = self.node("Translate", language="live_translator_schinese", identifier="start_a", block=[english])
        bridge, preferences, defaults, translated, _, _ = self.bridge([source, original, target, english])
        defaults["start_a"] = source
        translated[("start_a", "live_translator_schinese")] = target
        self.assertEqual(["Visible English."], [r["text"] for r in bridge._build_background_catalog(source, None)])
        preferences.language = None
        self.assertEqual(["Original source."], [r["text"] for r in bridge._build_background_catalog(source, None)])
        preferences.language = "live_translator_schinese"
        self.assertEqual(["Visible English."], [r["text"] for r in bridge._build_background_catalog(source, None)])

    def test_lookup_failure_stops_bounded_prediction_instead_of_using_unrelated_body(self):
        current = self.node("Say", "Current.")
        original = self.node("Say", "한국어 must not be guessed")
        source = self.node("Translate", language=None, identifier="unknown", block=[original])
        current.next = source
        bridge, _, _, _, _, _ = self.bridge([source, original])
        rows, truncated, reason = bridge._collect_route_prediction(current)
        self.assertEqual([], rows)
        self.assertTrue(truncated)
        self.assertEqual("translation_lookup_failed", reason)

    def test_missing_translation_api_is_explicit_for_active_target(self):
        original = self.node("TranslateSay", "한국어", identifier="start_a", language=None)
        bridge, _, _, _, _, namespace = self.bridge([original])
        namespace["renpy"].game.script.translator = None
        node, reason = bridge._effective_translation_node(original)
        self.assertIsNone(node)
        self.assertEqual("translation_unavailable", reason)

    def test_engine_verified_original_fallback_still_handles_base_english_game(self):
        current = self.node("Say", "Current.")
        source = self.node("TranslateSay", "Original English fallback.", 2, identifier="start_a", language=None)
        current.next = source
        bridge, _, defaults, _, _, _ = self.bridge([source])
        defaults["start_a"] = source
        rows, truncated, _ = bridge._collect_route_prediction(current)
        self.assertEqual(["Original English fallback."], [r["text"] for r in rows])
        self.assertFalse(truncated)

    def test_alternate_identifier_is_forwarded_without_evaluating_it(self):
        source = self.node("TranslateSay", "Original.", identifier="start_a", alternate="start_alt", language=None)
        bridge, _, defaults, _, calls, _ = self.bridge([source])
        defaults["start_a"] = source
        self.assertIs(source, bridge._effective_translation_node(source)[0])
        self.assertEqual([("start_a", "start_alt")], calls)

    def test_menu_prefetch_uses_explicit_source_layer_and_never_current_chinese(self):
        current = self.node("Say", "Current.")
        menu = self.node("Menu", items=[("원래 선택", "unknown_condition()", []), ("미번역", "True", [])])
        current.next = menu
        bridge, _, _, _, _, namespace = self.bridge([menu])
        calls = []

        def translate(text, language=None):
            calls.append((text, language))
            if language == "English":
                return {"원래 선택": "English choice"}.get(text, text)
            return "中文界面不会成为英文来源"

        namespace["renpy"].translation = types.SimpleNamespace(translate_string=translate)
        bridge.source_renpy_language = "English"
        rows, _, _ = bridge._collect_route_prediction(current)
        self.assertEqual(["English choice", "미번역"], [r["text"] for r in rows])
        self.assertEqual([("원래 선택", "English"), ("미번역", "English")], calls)
        self.assertEqual(["English choice", "미번역"], [r["text"] for r in bridge._node_entries(menu, "current", {})])

    def test_menu_without_verified_source_layer_does_not_guess_english(self):
        menu = self.node("Menu", items=[("원래 선택", "True", [])])
        bridge, _, _, _, _, namespace = self.bridge([menu])
        namespace["renpy"].translation = types.SimpleNamespace(translate_string=lambda *a, **kw: self.fail("No layer name means no lookup"))
        self.assertEqual("원래 선택", bridge._node_entries(menu, "current", {})[0]["text"])

    def test_live_menu_captures_english_layer_and_cannot_apply_old_russian_identity_cache(self):
        raw = ["Спросить телефон.", "Не стоит форсировать события."]
        english = ["Ask the telephone number", "Don’t risk it"]
        menu = self.node("Menu", line=566, items=[(text, "True", []) for text in raw])
        bridge, _, _, _, _, namespace = self.bridge([menu], language="english")
        bridge.source_renpy_language = "english"
        bridge.native_language = "english"
        bridge._current_ast_node = lambda: menu
        namespace["renpy"].translation = types.SimpleNamespace(
            translate_string=lambda text, language=None: dict(zip(raw, english)).get(text, text)
            if language == "english" else text)
        # A filtered menu cannot rely on position. Match the displayed source
        # layer to the correct original AST item before assigning its identity.
        filtered = (english[1], object())
        metadata = bridge._source_caption(filtered, 0, 1)
        self.assertEqual(english[1], metadata["source"])
        self.assertTrue(metadata["node_id"].endswith("#menu:1"))
        bridge.menu_sources.clear()
        bridge._report_route_prediction = lambda *a, **kw: False
        bridge._request_translation = lambda *a, **kw: None
        action = object()
        entries = [(english[0], action)]
        bridge.cache[bridge._cache_key("menu", raw[0])] = raw[0]
        bridge._prepare_menu(entries)
        self.assertEqual(english[0], entries[0][0])
        self.assertIs(action, entries[0][1])
        context = bridge._source_caption(entries[0], 0, 1)["context"]
        bridge.cache[bridge._cache_key("menu", english[0], context)] = "问她要电话号码。"
        bridge._prepare_menu(entries)
        self.assertEqual("问她要电话号码。", entries[0][0])
        self.assertIs(action, entries[0][1])


if __name__ == "__main__":
    unittest.main()
