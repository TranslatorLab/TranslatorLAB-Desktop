"""Bounded source-only continuation and prompt tests; no game or model is launched."""
import json
import threading
import unittest
import test_route_prediction as route_tests
from test_hy_game_prompt import worker, context


class ContinuationTests(unittest.TestCase):
    def make(self, count=305):
        fixture = route_tests.RoutePredictionTests()
        bridge, labels = fixture.make_bridge()
        bridge.local_translation = True
        bridge._native_language_active = lambda: True
        nodes = [fixture.node('Say', 'Source ' + str(i), line=i+1) for i in range(count)]
        for left, right in zip(nodes, nodes[1:]):
            left.next = right
        bridge._current_ast_node = lambda: nodes[0]
        return bridge, fixture, nodes

    def test_completed_pages_resume_beyond_120_without_player_advancing_and_have_no_gaps(self):
        bridge, _, nodes = self.make()
        bridge._report_route_prediction(nodes[0], 'capture', 'dialogue', nodes[0].what, '', 'node')
        message = bridge.outbound.get_nowait()
        sources = [entry['text'] for entry in message['entries']]
        self.assertEqual(120, len(sources))
        page = 0
        while message['cursor']:
            request = dict(type='prediction_continue', version=1, anchorId='capture', cursor=message['cursor'], id='page-' + str(page))
            self.assertTrue(bridge._continue_route_prediction(request))
            message = bridge.outbound.get_nowait()
            self.assertLessEqual(len(message['entries']), 30)
            sources.extend(entry['text'] for entry in message['entries'])
            page += 1
            self.assertEqual(page, message['page'])
        self.assertEqual([node.what for node in nodes[1:]], sources)
        self.assertEqual(len(sources), len(set(sources)))

    def test_retries_replay_exact_response_but_never_double_advance_and_reject_stale_anchor(self):
        bridge, _, nodes = self.make()
        bridge._report_route_prediction(nodes[0], 'a', 'dialogue', nodes[0].what, '', 'node')
        first = bridge.outbound.get_nowait()
        request = dict(version=1, anchorId='a', cursor=first['cursor'], id='request')
        self.assertTrue(bridge._continue_route_prediction(request))
        reply = bridge.outbound.get_nowait()
        self.assertTrue(bridge._continue_route_prediction(request))
        self.assertEqual(reply, bridge.outbound.get_nowait())
        bridge._last_route_prediction_capture = 'b'
        self.assertFalse(bridge._continue_route_prediction(request))

    def test_unknown_condition_and_skip_revoke_continuation_without_running_any_game_expression(self):
        bridge, fixture, nodes = self.make(135)
        nodes[124].next = fixture.node('If', entries=[('never_evaluate()', [nodes[125]]), ('True', [nodes[126]])])
        bridge._report_route_prediction(nodes[0], 'a', 'dialogue', nodes[0].what, '', 'node')
        message = bridge.outbound.get_nowait()
        request = dict(version=1, anchorId='a', cursor=message['cursor'], id='request')
        bridge._reported_skipping = True
        self.assertFalse(bridge._continue_route_prediction(request))
        bridge._reported_skipping = False
        self.assertTrue(bridge._continue_route_prediction(request))
        page = bridge.outbound.get_nowait()
        self.assertEqual('', page['cursor'])
        self.assertTrue(any(entry['confidence'] == 'candidate' for entry in page['entries']))
        self.assertLessEqual(sum(entry['confidence'] == 'candidate' for entry in page['entries']), 6)

    def test_long_nontext_span_yields_bounded_empty_page_then_reaches_following_text(self):
        bridge, fixture, nodes = self.make(123)
        tail = nodes[120]
        for i in range(600):
            tail.next = fixture.node('Pass', line=500+i)
            tail = tail.next
        tail.next = nodes[121]
        bridge._report_route_prediction(nodes[0], 'a', 'dialogue', nodes[0].what, '', 'node')
        message = bridge.outbound.get_nowait()
        empty_pages = 0
        while message['cursor']:
            request = dict(version=1, anchorId='a', cursor=message['cursor'], id='page' + str(message['page']))
            self.assertTrue(bridge._continue_route_prediction(request))
            message = bridge.outbound.get_nowait()
            if not message['entries']:
                empty_pages += 1
        self.assertEqual(2, empty_pages)
        self.assertEqual(['Source 121', 'Source 122'], [row['text'] for row in message['entries']])

    def test_mutually_exclusive_if_paths_are_candidates_and_cannot_supply_sequential_context(self):
        bridge, fixture, nodes = self.make(4)
        nodes[0].next = fixture.node('If', entries=[('condition()', [nodes[1]]), ('True', [nodes[2]])])
        entries, _, _ = bridge._collect_route_prediction(nodes[0])
        self.assertTrue(all(row['confidence'] == 'candidate' for row in entries))

    def test_ui_source_is_observed_each_widget_occurrence_even_when_progress_file_succeeds(self):
        bridge, _, _ = self.make()
        bridge._record_runtime_progress = lambda *args: True
        widgets = [object(), object()]
        for widget in widgets:
            bridge.ui_generations[id(widget)] = {'ref': lambda widget=widget: widget}
            self.assertTrue(bridge._record_ui_progress_once(widget, 1, 'Enter the courtyard', None, 'game/actions.rpy'))
            observed = bridge.outbound.get_nowait()
            self.assertEqual('capture', observed['type'])
            self.assertEqual('ui', observed['kind'])
            self.assertEqual('Enter the courtyard', observed['text'])
            self.assertFalse(bridge._record_ui_progress_once(widget, 1, 'Enter the courtyard', None, 'game/actions.rpy'))


class ContextPromptV2Tests(unittest.TestCase):
    def test_v2_expanded_reference_is_validated_and_has_distinct_choice_and_action_rules(self):
        reference = dict(context('Before\nQuestion?', terms='Anna = 安娜', kind='menu'),
            following='Following source', related='Leave\nStay', utterance='Choose to stay.')
        request = dict(prompt_profile='game-context-v2', contexts=[reference])
        self.assertEqual([reference], worker.request_contexts(request, 'hy-mt2', 1))
        prompt = worker.game_prompt('Stay', reference)
        self.assertIn('选项都是备选', prompt)
        self.assertIn('不猜测关系', prompt)
        self.assertIn('不添加原文没有的性内容', prompt)
        self.assertIn('【待译片段开始】\nStay\n【待译片段结束】', prompt)
        self.assertIn('翻译为简体中文（zh-CN）', prompt.split('【待译片段结束】',1)[1])
        for key, limit in [('previous',2048), ('related',768), ('utterance',800), ('following',481), ('terms',384)]:
            with self.subTest(field=key), self.assertRaisesRegex(ValueError, 'INPUT_LIMIT'):
                worker.request_contexts(dict(request, contexts=[dict(reference, **{key:'x'*(limit+1)})]), 'hy-mt2', 1)

    def test_token_pressure_keeps_nearest_two_lines_until_optional_references_are_removed(self):
        backend = object.__new__(worker.HyMt)
        calls = []
        def http(path, payload):
            self.assertEqual('/tokenize', path)
            calls.append(payload['content'])
            reference = json.loads(payload['content'].split('：\n', 1)[1].split('\n当前待译文本',1)[0])
            return {'tokens': [1] * (1600 if reference['following'] else 900)}
        backend._http = http
        reference = dict(context('Oldest\nOlder\nRecent\nNearest'), following='Long following', related='Leave', utterance='')
        prompt = backend._game_prompt('Stay', reference, threading.Event())
        self.assertIn('Recent\\nNearest', prompt)
        self.assertNotIn('Oldest', prompt)
        self.assertIn('【待译片段开始】\nStay\n【待译片段结束】', prompt)
        self.assertEqual('Long following', reference['following'])


if __name__ == '__main__':
    unittest.main()
