"""Native language fallback must keep object creation and state at its original point."""
import types
import unittest
from test_native_language_controls import adapter_namespace


def node(kind, **fields):
    value = type(kind, (), {})()
    value.__dict__.update(fields)
    return value


class NativeInitializerTests(unittest.TestCase):
    def setUp(self):
        self.ns = adapter_namespace()
        self.ns['asset_languages'] = {'cn': 'english', 'live_translator_schinese': 'english'}

    def branch(self):
        entries = []
        for language, name in ((None, 'Палец мертвяка'), ('english', 'Finger of a dead man')):
            block = [node('Python', hide=False, store='store', next=object(),
                code=types.SimpleNamespace(source='tr_zom = inventory(name=%r, qty=0, desc=%r, cost=10)' %
                    (name, 'Трофей' if language is None else 'A battle trophy')))]
            entries.append(('preferences.language == %r' % language, block))
        return node('If', filename='game/vari.rpy', entries=entries)

    def selected(self, branch, language):
        scope = {'preferences': types.SimpleNamespace(language=language),
                 '_lt_native_languages': types.SimpleNamespace(**self.ns)}
        return next((block for condition, block in branch.entries if eval(condition, scope)), None)

    def test_missing_chinese_branch_borrows_original_constructor_without_running_it(self):
        branch = self.branch()
        blocks = [entry[1] for entry in branch.entries]
        links = [block[0].next for block in blocks]
        self.assertIsNone(self.selected(branch, 'cn'))
        self.assertEqual(1, self.ns['extend_localized_initializers']([branch, branch]))
        for language, index in ((None, 0), ('english', 1), ('cn', 1), ('live_translator_schinese', 1)):
            self.assertIs(blocks[index], self.selected(branch, language))
        self.assertIsNone(self.selected(branch, 'unmanaged'))
        self.assertEqual(links, [block[0].next for block in blocks])
        self.assertEqual(0, self.ns['extend_localized_initializers']([branch]))
        # This test constructor is the only code executed, by a simulated engine
        # step after adapter installation. It runs once, with original item data.
        calls = []
        def inventory(**kwargs):
            calls.append(kwargs)
            return kwargs
        scope = {'inventory': inventory}
        self.assertEqual([], calls)
        exec(self.selected(branch, 'cn')[0].code.source, scope)
        self.assertEqual([dict(name='Finger of a dead man', qty=0, desc='A battle trophy', cost=10)], calls)
        self.assertIs(scope['tr_zom'], calls[0])

    def test_native_chinese_branch_is_preserved(self):
        branch = self.branch()
        chinese = node('Python', code=types.SimpleNamespace(
            source="tr_zom = inventory(name='手指', qty=0, desc='战利品', cost=10)"))
        branch.entries.append(("preferences.language == 'cn'", [chinese]))
        self.assertEqual(1, self.ns['extend_localized_initializers']([branch]))
        self.assertIs(chinese, self.selected(branch, 'cn')[0])

    def test_state_changes_dynamic_code_control_flow_and_unsupported_branches_rejected(self):
        for case in ('qty', 'constructor', 'target', 'dynamic', 'extra', 'else', 'hidden', 'store', 'tl', 'action'):
            with self.subTest(case=case):
                branch = self.branch()
                statement = branch.entries[1][1][0]
                original = statement.code.source
                if case == 'qty': statement.code.source = original.replace('qty=0', 'qty=7')
                if case == 'constructor': statement.code.source = original.replace('inventory(', 'other(')
                if case == 'target': statement.code.source = original.replace('tr_zom =', 'other =')
                if case == 'dynamic': statement.code.source = original.replace('qty=0', 'qty=get_qty()')
                if case == 'extra': statement.code.source += '\nrenpy.jump("start")'
                if case == 'else': branch.entries[0] = ('True', branch.entries[0][1])
                if case == 'hidden': statement.hide = True
                if case == 'store': statement.store = 'store.other'
                if case == 'tl': branch.filename = 'game/tl/cn/vari.rpy'
                if case == 'action': branch.entries[1][1].append(node('Jump', target='start'))
                before = list(branch.entries)
                self.assertEqual(0, self.ns['extend_localized_initializers']([branch]))
                self.assertEqual(before, branch.entries)


if __name__ == '__main__': unittest.main()
