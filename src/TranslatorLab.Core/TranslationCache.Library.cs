namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    // Only exact keys from the current build enter the bridge JSON. The historical
    // candidates must never enter a bridge's text-only fallback index wholesale.
    private CacheDocument? _memory;
    private bool _libraryRenPy;
    internal bool UsesRenPySyntax => _libraryRenPy || _nativeStore != null;
    private string? _libraryLayer;
    private string? _formerLayer;
    internal int MemoryCount => _memory?.Entries.Count ?? 0;

    internal static TranslationCache OpenLibrary(GameLibrary library, string source, string target,
        CancellationToken token, IProgress<string>? progress = null, string? sourceLayer = null)
    {
        var engine = library.Source.Engine;
        var rpg = engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz;
        var cachePath = System.IO.Path.Combine(library.Data, "translations.json");
        GameLibrary.Guard(cachePath);
        var pair = source + '\u001e' + target + '\u001e';
        var cache = new TranslationCache(cachePath, null, rpg, pair, libraryRenPy: engine == GameEngineKind.RenPy)
        {
            _libraryLayer = engine == GameEngineKind.RenPy ? sourceLayer ?? "" : null,
            _formerLayer = engine == GameEngineKind.RenPy
                ? new RenPyNativeTranslationStore(library.Source.DataDirectory, source, target).LanguageName : null
        };
        if (!File.Exists(cachePath)) cache._savedVersion = -1;
        var file = "memory-" + GameLibrary.Hash(pair) + ".json";
        var path = System.IO.Path.Combine(library.Data, file);
        GameLibrary.Guard(path);
        if (!File.Exists(path))
        {
            var memory = new CacheDocument();
            var conflicts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var origins = new List<string>();
            void Add(string key, string value, TranslationResultQuality quality)
            {
                if (!key.StartsWith(pair, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(value)
                    || !cache.IsSafeOwnedRenPyTranslation(key, value, quality)) return;
                var parts = key.Split('\u001e');
                if (HasWrongLanguage(parts, value, quality) || quality == TranslationResultQuality.MachineDraft
                    && HasCachedDraftError(parts, value, null, rpg)) return;
                if (memory.Entries.TryGetValue(key, out var prior))
                {
                    if (prior != value)
                    {
                        if (!conflicts.TryGetValue(key, out var options)) conflicts[key] = options = [prior];
                        if (!options.Contains(value)) options.Add(value);
                    }
                    if (memory.Qualities[key] >= quality) return;
                }
                memory.Entries[key] = value;
                memory.Qualities[key] = quality;
            }
            foreach (var (directory, original) in library.Sources())
            {
                token.ThrowIfCancellationRequested();
                if (directory == null) continue;
                if (original == null) GameLibrary.Guard(directory);
                if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("译库目录不能是链接。");
                // Parse the original as data only. Never construct a repairing cache at the old path.
                if (original?.Engine == GameEngineKind.RenPy)
                {
                    var store = new RenPyNativeTranslationStore(original.DataDirectory, source, target);
                    try
                    {
                        if (store.Load() is { } native)
                        {
                            origins.Add(store.ManagedDirectory);
                            foreach (var item in native.Entries)
                                Add(item.Key, item.Value, native.Qualities.GetValueOrDefault(item.Key, TranslationResultQuality.CodexFinal));
                            foreach (var item in native.SharedUi)
                                if (item.Key.StartsWith(pair, StringComparison.Ordinal)) memory.SharedUi.TryAdd(item.Key, item.Value);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
                    {
                        progress?.Report("旧语言包无法安全读取，保留原件并尝试 JSON：" + ex.Message);
                        origins.Add("unreadable: " + store.ManagedDirectory);
                    }
                }
                foreach (var name in new[] { "translations.json", original == null ? file : "translations.json.before-native-v1.json" })
                {
                    var old = System.IO.Path.Combine(directory, name);
                    if (!File.Exists(old)) continue;
                    if ((File.GetAttributes(old) & FileAttributes.ReparsePoint) != 0) throw new IOException("旧缓存不能是链接。");
                    var doc = Load(old);
                    origins.Add(old);
                    foreach (var item in doc.Entries)
                    {
                        token.ThrowIfCancellationRequested();
                        var quality = doc.Qualities.GetValueOrDefault(item.Key, TranslationResultQuality.CodexFinal);
                        if (rpg && doc.RpgMakerTextSyntaxVersion < RpgMakerTextSyntax.Version
                            && doc.ExplicitGeneratedKeys.Contains(item.Key) && quality != TranslationResultQuality.Curated
                            && RpgMakerTextSyntax.HasLegacyProtectionResidue(item.Key.Split('\u001e')[^1], item.Value, target, doc.RpgMakerTextSyntaxVersion)) continue;
                        Add(item.Key, item.Value, quality);
                    }
                    foreach (var item in doc.SharedUi)
                        if (item.Key.StartsWith(pair, StringComparison.Ordinal)) memory.SharedUi.TryAdd(item.Key, item.Value);
                }
            }
            memory.RpgMakerTextSyntaxVersion = rpg ? RpgMakerTextSyntax.Version : 0;
            token.ThrowIfCancellationRequested();
            GameLibrary.Atomic(path + ".sources.json", new { source, target, origins, conflicts, candidates = memory.Entries.Count });
            GameLibrary.Atomic(path, memory, JsonOptions);
            if (conflicts.Count > 0) progress?.Report($"发现 {conflicts.Count} 条历史译文差异，已保留候选记录。");
        }
        cache._memory = Load(path);
        cache.RepairGlossary(source,target,token);
        if (cache.RejectedLabelCount > 0)
            progress?.Report($"已备份并隔离 {cache.RejectedLabelCount} 条混入对白的标签，遇到时重新翻译。");
        if (cache.RejectedDraftErrorCount > 0)
            progress?.Report($"已备份并隔离 {cache.RejectedDraftErrorCount} 条有明显错误的机器译文，遇到时重新翻译。");
        return cache;
    }

    private bool Recall(string source, string target, string kind, string context, string text)
    {
        if (RecallMemory(source, target, kind, context, text)) return true;
        if (UsesRenPySyntax && CommonGameUiTranslations.TrySavePageTab(source, target, kind, context, text, out var tab)
            && (_libraryRenPy || _nativeStore!.OwnsKey(Key(source, target, kind, context, text))))
            return TrySetIfAbsent(source, target, kind, context, text, tab);
        // Compiled screen literals also occur outside menu:* contexts. Keep
        // their exact key, preserving prior imports and user edits.
        if (kind != "ui" || !UsesRenPySyntax
            || !CommonGameUiTranslations.TryNumberedUiLabel(source, target, text, out var translated)
            || (!_libraryRenPy && !_nativeStore!.OwnsKey(Key(source, target, kind, context, text)))
            || (RenPyNativeLanguageContext.TryRead(context, out var layer, out _) && layer.Length != 0
                && !RenPySourceLanguageLayer.LanguageAliases("en").Contains(layer))) return false;
        return TrySetIfAbsent(source, target, kind, context, text, translated);
    }

    private bool RecallMemory(string source, string target, string kind, string context, string text)
    {
        if (_memory == null) return false;
        var key = Key(source, target, kind, context, text);
        lock (_gate)
        {
            if (_entries.ContainsKey(key)) return false;
            if (_libraryRenPy && kind == "ui")
            {
                var ui = Key(source, target, NativeUiCacheKind, context, text);
                if (_memory.SharedUi.TryGetValue(ui, out var translated) && IsSafeOwnedRenPyTranslation(ui, translated)
                    && _sharedUi.TryAdd(ui, translated)) { _mutationVersion++; _contentRevision++; }
            }
        }
        // Quarantine is completed during startup, before concurrent lookups.
        // Historical snapshots stay read-only. An old draft echo must not
        // hide a usable earlier spelling in the same source language layer.
        bool TryCandidate(string candidate, out string value)
        {
            if (!_memory.Entries.TryGetValue(candidate, out value!)) return false;
            if (_libraryRenPy && CommonGameUiTranslations.IsMistypedSavePageDraft(source, target, kind, context, text, value)
                && _memory.Qualities.GetValueOrDefault(candidate, TranslationResultQuality.CodexFinal)
                    == TranslationResultQuality.MachineDraft) return false;
            if (kind == "dialogue" && _shiftedDrafts.Contains(key)
                && _memory.Qualities.GetValueOrDefault(candidate, TranslationResultQuality.CodexFinal) == TranslationResultQuality.MachineDraft)
                return false;
            return kind != "name"
                || _memory.Qualities.GetValueOrDefault(candidate, TranslationResultQuality.CodexFinal)
                    != TranslationResultQuality.MachineDraft
                || !HasDefiniteDraftError(source, target, kind, text, value);
        }
        // Older Ren'Py sessions ran on our synthetic destination layer. Translate
        // only that wrapper back to the same source layer; never strip speaker,
        // menu identity, engine language, interpolation or control-code scope.
        if (!TryCandidate(key, out var value))
        {
            if (_formerLayer == null || !RenPyNativeLanguageContext.TryRead(context, out var layer, out var inner)
                || layer != _libraryLayer) return false;
            var prior = Key(source, target, kind, RenPyNativeLanguageContext.Scope(_formerLayer, inner), text);
            if (!TryCandidate(prior, out value))
            {
                if (layer != "") return false;
                prior = Key(source, target, kind, inner, text);
                if (!TryCandidate(prior, out value)) return false;
            }
            key = prior;
        }
        if (UsesRpgMakerTextSyntax && _memory.ExplicitGeneratedKeys.Contains(key)
            && _memory.Qualities.GetValueOrDefault(key)!=TranslationResultQuality.Curated
            && RpgMakerTextSyntax.HasLegacyProtectionResidue(text,value,target,_memory.RpgMakerTextSyntaxVersion))
            return false;
        if (target == "es" && _memory.Qualities.TryGetValue(key, out var quality)
            && quality == TranslationResultQuality.MachineDraft && value.StartsWith("soy ", StringComparison.OrdinalIgnoreCase)
            && HasCachedDraftError(key.Split('\u001e'), value, _memory)) return false;
        return Publish(source, target, kind, context, text, value,
            _memory.Qualities.GetValueOrDefault(key, TranslationResultQuality.CodexFinal), false).StateChanged;
    }

    internal int RecallCatalog(IEnumerable<CatalogEntry> entries, string source, string target, CancellationToken token)
    {
        int count = 0;
        if (MemoryCount == 0 && _memory?.SharedUi.Count is not > 0) return count;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var context = entry.Context ?? "";
            if (_libraryLayer != null && !RenPyNativeLanguageContext.TryRead(context, out _, out _))
                context = RenPyNativeLanguageContext.Scope(_libraryLayer, context);
            if (Recall(source, target, entry.Kind, context, entry.Text)) count++;
            // RPG Maker's static contexts describe provenance. Offline results
            // use a scene-free key. Restore that key alongside any exact hit,
            // never copy a contextual value into another branch or role.
            if (UsesRpgMakerTextSyntax && context.Length > 0
                && entry.Kind is "dialogue" or "menu" or "ui" or "description"
                && !context.StartsWith(RenPyNativeLanguageContext.Prefix, StringComparison.Ordinal)
                && RecallMemory(source, target, entry.Kind, "", entry.Text)) count++;
        }
        return count;
    }

    internal TranslationCache ExportSnapshot(string folder, string source, string target, RenPySourceLanguageLayer? layer)
    {
        var game = System.IO.Path.Combine(folder, "game");
        GameLibrary.Guard(game);
        Directory.CreateDirectory(game);
        var copy = new TranslationCache(System.IO.Path.Combine(folder, "snapshot.json"),
            new RenPyNativeTranslationStore(game, source, target, sourceLayer: layer, sourceLayerResolved: true));
        lock (_gate)
        {
            foreach (var item in _entries) copy._entries[item.Key] = item.Value;
            foreach (var item in _qualities) copy._qualities[item.Key] = item.Value;
            foreach (var item in _sharedUi) copy._sharedUi[item.Key] = item.Value;
            foreach (var key in copy._entries.Keys) copy.IndexName(key);
            copy._contentRevision = _contentRevision;
        }
        return copy;
    }
}
