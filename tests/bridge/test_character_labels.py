import types
import unittest
from test_bridge_static import load_bridge_class


class SpeakerBindingTests(unittest.TestCase):
    def setUp(self):
        ns, cls = load_bridge_class()
        self.bridge = object.__new__(cls)
        self.who = object()
        ns['renpy'] = types.SimpleNamespace(get_widget=lambda screen, key: self.who,
                                             get_screen=lambda screen: None)
        self.bridge.menu_depth = 0
        self.bridge.current_dialogue = dict(speaker_display='Élise', source='I know.')
        self.bridge._system_menu_active = lambda: False

    def test_custom_speaker_and_normal_buttons(self):
        self.assertTrue(self.bridge._speaker_label(object(), 'ÉLISE'))
        self.assertTrue(self.bridge._speaker_label(self.who, 'さくら'))
        self.assertFalse(self.bridge._speaker_label(object(), 'OPTIONS'))
        self.assertFalse(self.bridge._speaker_label(self.who, '[player]'))
        self.bridge._system_menu_active = lambda: True
        self.assertFalse(self.bridge._speaker_label(self.who, 'ÉLISE'))

    def test_name_does_not_translate_same_spelled_dialogue_or_menu(self):
        index = {}
        self.bridge._refresh_text_fallbacks(index, 'Rose', {'name': {'key': (4, 'ロゼ')}})
        self.assertEqual({'name\x1fRose': 'ロゼ'}, index)
        self.bridge._refresh_text_fallbacks(index, 'Rose',
            {'name': {'key': (4, 'ロゼ')}, 'dialogue': {'line': (4, 'バラ')}})
        self.assertEqual('バラ', index['*\x1fRose'])
