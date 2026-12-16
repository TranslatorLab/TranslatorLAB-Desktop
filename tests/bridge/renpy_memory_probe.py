"""Execute the production bridge lookup and guarded Text.set_text in memory.

JSON stdin: entries/sharedUi, sample or samples containing kind/text/context,
sourceLanguage/targetLanguage. No game, network, filesystem state or model starts.
"""
import json
import os
import sys
import types
from unittest import mock
from test_bridge_static import load_bridge_class


def run_probe(request):
    namespace, bridge_type = load_bridge_class()
    engine = types.SimpleNamespace(config=types.SimpleNamespace(allow_sysfonts=False),
                                   predicting=lambda: False, redraw=lambda *args: None,
                                   display=types.SimpleNamespace(behavior=types.SimpleNamespace(Input=type('Input', (), {}))))
    namespace['renpy'] = engine
    bridges = {}
    samples = request.get('samples', [request['sample']] if 'sample' in request else [])
    trace = []
    for index, sample in enumerate(samples[:4096]):
        source = sample.get('sourceLanguage', request.get('sourceLanguage', 'en'))
        target = sample.get('targetLanguage', request.get('targetLanguage', 'zh-CN'))
        pair = (source, target)
        if pair not in bridges:
            with mock.patch.dict(os.environ, {'EN_CN_LT_SOURCE_LANGUAGE': source, 'EN_CN_LT_TARGET_LANGUAGE': target,
                                             'EN_CN_LT_DISCOVERY_MODE': 'directory', 'EN_CN_LT_PORT': '38123'}, clear=True):
                bridge = bridge_type()
            bridge.cache = dict(request.get('entries', {}))
            bridge.shared_ui_cache = dict(request.get('sharedUi', {}))
            bridge.cache_by_text = bridge._build_cache_by_text(bridge.cache)
            bridges[pair] = bridge
        bridge = bridges[pair]
        kind, text, context = sample.get('kind', 'ui'), sample['text'], sample.get('context')
        key = bridge._cache_key(kind, text, context)
        legacy_key = bridge._cache_key(kind, text)
        translation = bridge._cached(kind, text, context)
        candidates = [value for candidate, value in bridge.cache.items()
                      if len(candidate.split('\x1e')) in (4, 5)
                      and candidate.split('\x1e')[:3] == [source, target, kind]
                      and candidate.split('\x1e')[-1] == bridge._canonical_key_text(text)]
        disposition = ('exact_hit' if key in bridge.cache else 'legacy_hit' if legacy_key in bridge.cache
                       else 'unanimous_fallback' if translation is not None
                       else 'ambiguous_miss' if len(set(candidates)) > 1 else 'miss')

        class Widget:
            def __init__(self):
                self.text = [text]
                self.text_parameter = [text]
                self._location = ('game/memory_probe.rpy', index + 1)
                self.tokenized = False
                self.mask = None

            def set_text(self, value, scope=None, substitute=False, update=True):
                self.text = [value]
                self.text_parameter = [value]
                return True

            def render(self, *args):
                return self.text[0]

        original_set = Widget.set_text
        bridge.ui_text_original_set_text = original_set
        Widget.set_text = bridge._make_text_set_text_wrapper(original_set)
        widget = Widget()
        binding = bridge._register_ui_binding(widget, bridge._ui_generation(widget), text, text)
        # This invokes the actual source guard, formatting checks, setter,
        # text_parameter restoration and font boundary, rather than a mirror.
        applied = translation is not None and bridge._apply_ui_binding(binding, translation, acknowledge=False)
        displayed, parameter = widget.text[0], widget.text_parameter[0]
        rendered = Widget.render(widget)
        widget.set_text('__advanced_probe__')
        late_applied = bridge._apply_ui_binding(binding, translation or '__late_translation__', acknowledge=False)
        trace.append({'index': index, 'kind': kind, 'text': text, 'context': context,
                      'cacheKey': key, 'sourceLanguage': source, 'targetLanguage': target,
                      'disposition': disposition, 'translation': translation, 'applied': bool(applied),
                      'displayed': displayed, 'rendered': rendered, 'originalParameterPreserved': parameter == text,
                      'lateApplied': late_applied, 'lateBindingRejected': not late_applied and widget.text == ['__advanced_probe__'],
                      'boundary': 'production guarded Text.set_text'})
    return {'trace': trace, 'network': 'not started', 'filesystem': 'no state paths', 'modelInvoked': False,
            'engine': 'isolated in-memory Text API; no renderer or game process'}


if __name__ == '__main__':
    try:
        if hasattr(sys.stdin, 'reconfigure'):
            sys.stdin.reconfigure(encoding='utf-8')
            sys.stdout.reconfigure(encoding='utf-8')
        json.dump(run_probe(json.load(sys.stdin)), sys.stdout, ensure_ascii=False)
    except Exception as error:
        print(type(error).__name__ + ': ' + str(error), file=sys.stderr)
        sys.exit(1)
