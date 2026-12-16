import pathlib
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[2]
HOOKS = (
    ROOT
    / "src"
    / "EnCn.LiveTranslator.UnityPlugin"
    / "DirectoryTranslationHooks.cs"
)


def method_slice(source, start, end):
    start_index = source.index(start)
    end_index = source.index(end, start_index + len(start))
    return source[start_index:end_index]


class UnityProgressStaticTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.source = HOOKS.read_text(encoding="utf-8")

    def test_generic_observation_is_queued_before_cache_lookup(self):
        setter = method_slice(
            self.source,
            "private void ApplyGenericTextSetter",
            "private void ApplyGenericOnEnable",
        )
        on_enable = method_slice(
            self.source,
            "private void ApplyGenericOnEnable",
            "private void QueueGenericProgress",
        )
        self.assertLess(setter.index("QueueGenericProgress"), setter.index("_cache.TryGetAny"))
        self.assertLess(on_enable.index("QueueGenericProgress"), on_enable.index("_cache.TryGetAny"))

    def test_generic_progress_reuses_stability_and_instance_dedup(self):
        queue = method_slice(
            self.source,
            "private void QueueGenericProgress",
            "private void MarkGenericProgressDisplay",
        )
        flush = method_slice(
            self.source,
            "private void FlushStableGenericProgress",
            "private void RequeueGenericProgress",
        )
        self.assertIn("UnityComponentIdentity.Get(unityTarget)", queue)
        self.assertIn("GenericMissStableDelay", queue)
        self.assertIn("Repeated per-frame setters", queue)
        self.assertIn("_progress.Record", flush)
        self.assertIn("DisplayCanonical", flush)

    def test_generic_progress_resets_when_the_component_is_cleared(self):
        setter = method_slice(
            self.source,
            "private void ApplyGenericTextSetter",
            "private void ApplyGenericOnEnable",
        )
        on_enable = method_slice(
            self.source,
            "private void ApplyGenericOnEnable",
            "private void QueueGenericProgress",
        )
        reset = method_slice(
            self.source,
            "private void ResetGenericProgress",
            "private void FlushStableGenericProgress",
        )
        self.assertIn("string.IsNullOrEmpty(text)", setter)
        self.assertIn("ResetGenericProgress(target)", setter)
        self.assertIn("string.IsNullOrEmpty(source)", on_enable)
        self.assertIn("ResetGenericProgress(target)", on_enable)
        self.assertIn("_genericProgressStates.Remove(instanceId)", reset)

    def test_active_machine_translation_can_upgrade_only_while_binding_is_current(self):
        refresh = method_slice(
            self.source,
            "private void RefreshActiveGenericBindings",
            "private void RemoveActiveGenericBinding(ActiveGenericBinding binding)",
        )
        self.assertIn("binding.SourceCanonical", refresh)
        self.assertIn("binding.LastDisplayCanonical", refresh)
        self.assertIn("activeInHierarchy", refresh)
        self.assertIn("_cache.TryGetAny(binding.Source", refresh)
        self.assertIn("property.SetValue(binding.Target, translation", refresh)
        self.assertIn("ReferenceEquals(currentBinding, binding)", refresh)
        self.assertIn("RemoveActiveGenericBinding(binding)", refresh)

    def test_active_translation_bindings_are_tracked_on_every_apply_path_and_bounded(self):
        setter = method_slice(
            self.source,
            "private void ApplyGenericTextSetter",
            "private void ApplyGenericOnEnable",
        )
        on_enable = method_slice(
            self.source,
            "private void ApplyGenericOnEnable",
            "private void QueueGenericProgress",
        )
        stable_miss = method_slice(
            self.source,
            "private void FlushStableGenericMisses",
            "private void TrackActiveGenericBinding",
        )
        tracker = method_slice(
            self.source,
            "private void TrackActiveGenericBinding",
            "private void RemoveActiveGenericBinding(object target)",
        )
        self.assertIn("TrackActiveGenericBinding(target, text, translation)", setter)
        self.assertIn("TrackActiveGenericBinding(target, source, translation)", on_enable)
        self.assertIn("TrackActiveGenericBinding(pending.Target, pending.Source, translation)", stable_miss)
        self.assertIn("MaximumPendingGenericMisses", tracker)
        self.assertIn("PruneActiveGenericBindingsLocked", tracker)

    def test_known_cache_hit_progress_uses_protocol_kind_before_lookup(self):
        known = method_slice(
            self.source,
            "private bool TryTranslateKnown",
            "private bool EnsurePatched",
        )
        self.assertIn('? kind\n                    : "ui";', known)
        self.assertLess(known.index("RecordKnownProgress"), known.index("_cache.TryGet"))

    def test_known_progress_has_bounded_short_debounce(self):
        debounce = method_slice(
            self.source,
            "private bool RecordKnownProgress",
            "private bool TryTranslateKnown",
        )
        self.assertIn("KnownProgressDebounceInterval", debounce)
        self.assertIn("MaximumKnownProgressDebounceEntries", debounce)
        self.assertIn("PruneKnownProgressLocked", debounce)
        self.assertIn("_knownProgressRecentlySeen.Remove(oldestKey)", debounce)
        self.assertIn("_progress.Record", debounce)

    def test_writer_uses_fixed_shared_append_tsv_format(self):
        writer = method_slice(
            self.source,
            "private sealed class RuntimeProgressRecorder",
            "private sealed class RuntimeMissRecorder",
        )
        self.assertIn('"runtime-progress.tsv"', self.source)
        self.assertIn("FileMode.Append", writer)
        self.assertIn("FileMode.Create", writer)
        self.assertIn("FileShare.Read", writer)
        self.assertIn("MaximumRuntimeProgressFileBytes", writer)
        self.assertIn("currentSize + serializedBytes", writer)
        self.assertIn("writer.Write(serializedLine)", writer)
        self.assertIn("Convert.ToBase64String", writer)
        self.assertIn("MaximumRuntimeMissTextLength", writer)
        self.assertIn("NormalizeLocationField", writer)
        self.assertIn("char.IsControl(character)", writer)


if __name__ == "__main__":
    unittest.main()
