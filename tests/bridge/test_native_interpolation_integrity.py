import os
import types
import unittest
from unittest import mock

from test_bridge_static import load_bridge_class
from fixtures import renpy85_interpolation_contract


class NativeInterpolationIntegrityTests(unittest.TestCase):
    def fixture(self, native_parser=True):
        namespace, bridge_type = load_bridge_class()
        translator = types.SimpleNamespace(language_translates={}, default_translates={}, strings={})
        engine = types.SimpleNamespace(game=types.SimpleNamespace(
            script=types.SimpleNamespace(translator=translator),
            preferences=types.SimpleNamespace(language='chinese')),
            config=types.SimpleNamespace(narrator_menu=False), store=types.SimpleNamespace())
        if native_parser:
            engine.substitutions = types.SimpleNamespace(parse=renpy85_interpolation_contract.parse,
                substitute=lambda *a, **kw: self.fail('Audit and invalid cache must not substitute/evaluate'))
        namespace['renpy'] = engine
        bridge = bridge_type()
        bridge.enabled = True
        return bridge, translator, engine

    def test_owned_cache_checks_ordered_tags_with_and_without_engine_parser(self):
        for native in (True, False):
            bridge, _, _ = self.fixture(native)
            check = bridge._cache_interpolation_compatible
            for source, target in (("Next", "继续{nw}"), ("Wait{w=2}", "等{w=4}"),
                                   ("{b}Hi{/b}", "{/b}嗨{b}"), ("Hi", "你好{"),
                                   ("Name", "姓名{}"), ("{i}Hi{/i}", "你好"),
                                   ("{a=[url]}Read{/a}", "{a=other}读取{/a}[url]")):
                self.assertFalse(check(source, target))
            for source, target in (("Hi {{literal}", "嗨 {{文字}"),
                                   ("{a=[url]}Read{/a}", "{a=[url]}读取{/a}"),
                                   ("{i}[mc]{/i}", "{i}[mc]{/i}"),
                                   ("Hello [data['}']]", "你好 [data['}']]")):
                self.assertTrue(check(source, target))

    def node(self, kind, **fields):
        def forbidden(unused):
            raise AssertionError('Guard must not execute/predict game statements')
        node = type(kind, (object,), {'execute': forbidden, 'predict': forbidden})()
        node.filename = 'game/story.rpy'
        node.next = object()
        node.name = ('story', 42)
        node.linenumber = 42
        for name, value in fields.items():
            setattr(node, name, value)
        return node

    def add_pair(self, translator, source_text='Hello [mc].', target_text='你好，[主角]。',
                 identifier='example', source=None, optimized=False, who='hero'):
        kind = 'TranslateSay' if optimized else 'Translate'
        original = self.node('TranslateSay' if optimized else 'Say', what=source_text, who=who)
        translated = self.node('TranslateSay' if optimized else 'Say', what=target_text, who=who)
        if optimized:
            source_root, target_root = original, translated
        else:
            source_root = self.node(kind, block=[original])
            target_root = self.node(kind, block=[translated])
        source_root.identifier, source_root.language = identifier, source
        target_root.identifier, target_root.language = identifier, 'chinese'
        target_root.filename = 'game/tl/chinese/episodes.rpy'
        translator.language_translates[identifier, 'chinese'] = target_root
        if source is None:
            translator.default_translates[identifier] = source_root
        else:
            source_root.filename = 'game/tl/' + source + '/episodes.rpy'
            translator.language_translates[identifier, source] = source_root
        return original, translated, source_root, target_root

    def test_default_source_repairs_translated_variable_before_adoption_and_retains_links(self):
        bridge, translator, _ = self.fixture()
        original, target, _, root = self.add_pair(translator)
        state = dict(target.__dict__)
        with mock.patch.dict(os.environ, {}, clear=True):
            bridge._configure_native_chinese()
            self.assertEqual('chinese', os.environ['RENPY_LANGUAGE'])
        self.assertEqual(original.what, target.what)
        self.assertEqual(1, bridge.native_interpolation_audit['repaired'])
        self.assertEqual({key: value for key, value in state.items() if key != 'what'},
                         {key: value for key, value in target.__dict__.items() if key != 'what'})
        self.assertEqual('example', root.identifier)
        bridge.directory_mode = True
        bridge._current_ast_node = lambda: target
        _, metadata, cached = bridge._dialogue_plan(None, 'Hello Player.')
        self.assertEqual('Hello [mc].', metadata['text'])
        self.assertIsNone(cached)
        self.assertEqual('Hello [mc].', bridge._node_entries(target, 'current', {})[0]['text'])

    def test_translate_say_and_multi_say_same_shape_recover_only_bad_text(self):
        for optimized in (False, True):
            with self.subTest(optimized=optimized):
                bridge, translator, _ = self.fixture()
                original, target, _, target_root = self.add_pair(translator, optimized=optimized)
                if not optimized:
                    source_root = translator.default_translates['example']
                    source_root.block.append(self.node('Say', what='Good [name!q].', who=None))
                    target_root.block.append(self.node('Say', what='好的[name!q]。', who=None))
                audit = bridge._guard_native_interpolation(translator, 'chinese', '')
                self.assertEqual(1, audit['repaired'])
                self.assertEqual(original.what, target.what)
                if not optimized:
                    self.assertEqual('好的[name!q]。', target_root.block[1].what)

    def test_tuple_blocks_remain_auditable_when_game_store_shadows_tuple(self):
        bridge, translator, _ = self.fixture()
        original, target, source_root, target_root = self.add_pair(translator)
        source_root.block, target_root.block = tuple(source_root.block), tuple(target_root.block)
        bridge._native_say_block.__globals__['tuple'] = object()
        self.assertEqual(1, bridge._guard_native_interpolation(translator, 'chinese', '')['repaired'])
        self.assertEqual(original.what, target.what)

    def test_explicit_source_uses_that_layer_and_missing_layer_does_not_borrow_default(self):
        bridge, translator, _ = self.fixture()
        original, target, _, _ = self.add_pair(translator, source='english')
        self.add_pair(translator, source_text='Wrong fallback [wrong].', target_text='缺少[缺失]。', identifier='missing')
        audit = bridge._guard_native_interpolation(translator, 'chinese', 'english')
        self.assertEqual(original.what, target.what)
        self.assertEqual('缺少[缺失]。', translator.language_translates['missing', 'chinese'].block[0].what)
        self.assertEqual({'repaired': 1, 'unpaired': 1, 'malformed_unresolved': 0}, audit)

    def test_untrustworthy_shape_who_identifier_and_owned_files_are_not_guessed(self):
        cases = ('different_who', 'different_count', 'python_statement', 'different_identifier', 'managed_source')
        for case in cases:
            with self.subTest(case=case):
                bridge, translator, _ = self.fixture()
                _, target, source_root, target_root = self.add_pair(translator)
                if case == 'different_who':
                    source_root.block[0].who = 'someone_else'
                elif case == 'different_count':
                    source_root.block.append(self.node('Say', what='Other.', who='hero'))
                elif case == 'python_statement':
                    source_root.block.append(self.node('Python', code='must_not_run()'))
                    target_root.block.append(self.node('Python', code='must_not_run()'))
                elif case == 'different_identifier':
                    source_root.identifier = 'unrelated'
                else:
                    source_root.filename = 'game/tl/live_translator_schinese/story.rpy'
                audit = bridge._guard_native_interpolation(translator, 'chinese', '')
                self.assertEqual('你好，[主角]。', target.what)
                self.assertEqual(0, audit['repaired'])
                self.assertEqual(1, audit['unpaired'])

    def test_common_and_managed_target_translation_files_are_excluded(self):
        for filename in ('renpy/common/00gui.rpy', 'game/tl/chinese/live_translator/story.rpy',
                         'game/tl/zz_live_translator_schinese/story.rpy'):
            with self.subTest(filename=filename):
                bridge, translator, _ = self.fixture()
                _, target, _, target_root = self.add_pair(translator)
                target_root.filename = filename
                audit = bridge._guard_native_interpolation(translator, 'chinese', '')
                self.assertEqual('你好，[主角]。', target.what)
                self.assertEqual({'repaired': 0, 'unpaired': 0, 'malformed_unresolved': 0}, audit)

    def test_strings_exact_original_and_selected_source_pairs_recover_without_changing_keys(self):
        for source in ('', 'english'):
            with self.subTest(source=source):
                bridge, translator, _ = self.fixture()
                key = 'Hello [mc!q].'
                translator.strings['chinese'] = types.SimpleNamespace(
                    translations={key: '你好[主角!q]。', 'Name [who]': '姓名[姓名]'},
                    translation_loc={key: ('game/tl/chinese/screens.rpy', 3),
                                     'Name [who]': ('game/tl/chinese/screens.rpy', 8)})
                if source:
                    translator.strings[source] = types.SimpleNamespace(translations={key: 'Welcome [mc!q].'})
                before = set(translator.strings['chinese'].translations)
                audit = bridge._guard_native_interpolation(translator, 'chinese', source)
                self.assertEqual('Welcome [mc!q].' if source else key,
                                 translator.strings['chinese'].translations[key])
                self.assertEqual(before, set(translator.strings['chinese'].translations))
                self.assertEqual(1 if source else 2, audit['repaired'])
                self.assertEqual(1 if source else 0, audit['unpaired'])

    def test_intentional_single_blank_target_is_not_recovered_or_marked_bad(self):
        bridge, translator, _ = self.fixture()
        _, target, _, _ = self.add_pair(translator, target_text='')
        translator.strings['chinese'] = types.SimpleNamespace(translations={'Name [mc]': ''},
            translation_loc={'Name [mc]': ('game/tl/chinese/screens.rpy', 3)})
        audit = bridge._guard_native_interpolation(translator, 'chinese', '')
        self.assertEqual('', target.what)
        self.assertEqual('', translator.strings['chinese'].translations['Name [mc]'])
        self.assertEqual({'repaired': 0, 'unpaired': 0, 'malformed_unresolved': 0}, audit)

    def test_unmatched_malformed_target_blocks_auto_adoption_with_status(self):
        bridge, translator, _ = self.fixture()
        _, target, _, _ = self.add_pair(translator, target_text='错误[主角')
        translator.default_translates.clear()
        bridge.native_language = 'live_translator_schinese'
        with mock.patch.dict(os.environ, {}, clear=True):
            bridge._configure_native_chinese()
            self.assertNotIn('RENPY_LANGUAGE', os.environ)
        self.assertEqual('live_translator_schinese', bridge.native_language)
        self.assertEqual('错误[主角', target.what)
        self.assertEqual(1, bridge.native_interpolation_audit['malformed_unresolved'])
        messages = []
        while not bridge.outbound.empty():
            messages.append(bridge.outbound.get_nowait()['text'])
        self.assertTrue(any('跳过自动启用' in text for text in messages))

    def test_malformed_target_with_exact_safe_source_is_recovered(self):
        for target_text in ('坏[mc', '坏[mc!]', '坏[mc!y]', '坏[]'):
            with self.subTest(target_text=target_text):
                bridge, translator, _ = self.fixture()
                original, target, _, _ = self.add_pair(translator, target_text=target_text)
                audit = bridge._guard_native_interpolation(translator, 'chinese', '')
                self.assertEqual(original.what, target.what)
                self.assertEqual(1, audit['repaired'])
                self.assertEqual(0, audit['malformed_unresolved'])

    def test_actual_native_parser_and_legacy_fallback_match_valid_nested_quote_format_contract(self):
        cases = ('Literal [[mc], [mc!q] [wallet:.2f]',
                 '[friends[0]] [data["key]with:bracket!"]!r]',
                 "[get_name(']quoted[', (1, 2))!q]",
                 '[mc!tq:.2f] [mc:.2f!q]', '[x != y] [result=]',
                 '[mc] [mc] [other]', '[[[[escaped] plain ] text')
        bridge, _, _ = self.fixture()
        for text in cases:
            with self.subTest(text=text):
                self.assertEqual(bridge._native_interpolation_signature(text),
                                 bridge._fallback_interpolation_signature(text))
        self.assertEqual([], bridge._native_interpolation_signature('[[主角]'))

    def test_full_token_multiset_allows_reorder_and_rejects_loss_name_format_count_and_escape_changes(self):
        bridge, _, _ = self.fixture()
        self.assertTrue(bridge._cache_interpolation_compatible('[a] then [b!q]', '[b!q]然后[a]'))
        for source, target in (('[mc]', '[主角]'), ('Hello [mc]', '你好'), ('Hello', '你好[mc]'),
                               ('[mc!q]', '[mc]'), ('[amount:.2f]', '[amount:.3f]'),
                               ('[mc] [mc]', '[mc]'), ('[[mc]', '[mc]'),
                               ('[data["a"]]', '[data["b"]]')):
            with self.subTest(source=source, target=target):
                self.assertFalse(bridge._cache_interpolation_compatible(source, target))

    def test_legacy_direct_cache_and_incoming_translation_reject_unsafe_expressions_before_display(self):
        bridge, _, _ = self.fixture()
        source, bad = 'Hello [mc].', '你好[主角]。'
        for kind in ('dialogue', 'menu', 'ui'):
            with self.subTest(kind=kind):
                bridge.cache[bridge._cache_key(kind, source)] = bad
                self.assertIsNone(bridge._cached(kind, source))
        self.assertIsNone(bridge._cached_ui(source))
        bridge.shared_ui_cache[bridge._cache_key('shared_ui', source.lower())] = bad
        self.assertIsNone(bridge._cached_shared_ui(source))
        bridge._store_cached('dialogue', source, bad, 'new-context')
        self.assertNotIn(bridge._cache_key('dialogue', source, 'new-context'), bridge.cache)
        bridge._finish_request = lambda *args: True
        bridge._mark_request_failed = mock.Mock()
        bridge._report_translation_applied = mock.Mock()
        bridge._apply_dialogue = lambda *args: self.fail('Unsafe incoming translation reached display')
        bridge._apply_message({'type': 'translation', 'id': 'request', 'kind': 'dialogue',
                               'text': source, 'translation': bad})
        bridge._mark_request_failed.assert_called_once()
        self.assertEqual('invalid_translation', bridge._report_translation_applied.call_args.args[-1])

    def test_expressions_are_compared_without_running_game_code(self):
        bridge, translator, _ = self.fixture()
        source = '[must_not_run()["name"]]'
        _, target, _, _ = self.add_pair(translator, source_text=source, target_text='原文' + source)
        self.assertEqual(0, bridge._guard_native_interpolation(translator, 'chinese', '')['repaired'])
        self.assertEqual('原文' + source, target.what)


if __name__ == '__main__':
    unittest.main()
