using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Globalization;
using System.Text;

namespace TranslatorLab.App;

internal readonly record struct CachedTranslation(
    string Text,
    TranslationResultQuality Quality);

internal readonly record struct CachePublishResult(
    string Translation,
    TranslationResultQuality Quality,
    bool CandidateAccepted,
    bool StateChanged,
    bool TextChanged,
    long Revision);

internal readonly record struct CacheSaveResult(
    bool Saved,
    long Revision,
    int EntryCount);

internal readonly record struct CacheTranslationPublication(
    string Key,
    bool IsDisplayable,
    long MutationVersion,
    TranslationResultQuality? Quality);

internal sealed class CacheTranslationObservation : IDisposable
{
    private Action? _unsubscribe;

    internal CacheTranslationObservation(
        IReadOnlySet<string> initiallyDisplayableKeys,
        IReadOnlySet<string> initiallyRefinedKeys,
        long mutationVersion,
        Action unsubscribe)
    {
        InitiallyDisplayableKeys = initiallyDisplayableKeys;
        InitiallyRefinedKeys = initiallyRefinedKeys;
        MutationVersion = mutationVersion;
        _unsubscribe = unsubscribe;
    }

    public IReadOnlySet<string> InitiallyDisplayableKeys { get; }
    public IReadOnlySet<string> InitiallyRefinedKeys { get; }
    internal IReadOnlySet<string> InitiallyCorrectedKeys { get; init; } = new HashSet<string>();
    public long MutationVersion { get; }

    public void Dispose() => Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
}

internal sealed partial class TranslationCache
{
    private const int CurrentDocumentVersion = 5;
    internal const string NativeUiCacheKind = "native_ui";

    private sealed class CacheDocument
    {
        public CacheDocument() => AgeQuestions = new(() => FindAgeQuestions(Entries.Keys));

        [JsonIgnore]
        internal Lazy<HashSet<ScriptLine>> AgeQuestions { get; }

        [JsonPropertyOrder(0)]
        public int Version { get; set; } = CurrentDocumentVersion;

        [JsonPropertyOrder(1)]
        public long Revision { get; set; }

        [JsonPropertyOrder(2)]
        public Dictionary<string, string> Entries { get; set; } = new(StringComparer.Ordinal);

        [JsonPropertyOrder(3)]
        public Dictionary<string, TranslationResultQuality> Qualities { get; set; } =
            new(StringComparer.Ordinal);

        [JsonPropertyOrder(4)]
        public Dictionary<string, string> SharedUi { get; set; } = new(StringComparer.Ordinal);

        [JsonPropertyOrder(5)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int RpgMakerTextSyntaxVersion { get; set; }

        [JsonPropertyOrder(6)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string,string>? ChoiceReviews { get; set; }

        [JsonPropertyOrder(7)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? InterfaceMenus { get; set; }

        [JsonIgnore]
        public HashSet<string> ExplicitGeneratedKeys { get; set; } = new(StringComparer.Ordinal);

        [JsonIgnore]
        public bool RequiresSave { get; set; }
    }

    private readonly record struct NameMigrationCandidate(
        string RawKey,
        string CanonicalKey,
        string Translation,
        TranslationResultQuality Quality,
        bool UntranslatedDraft,
        bool IsContextual);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _gate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly string _path;
    private readonly RenPyNativeTranslationStore? _nativeStore;
    private readonly Dictionary<string, string> _entries;
    private readonly Dictionary<string, TranslationResultQuality> _qualities;
    private readonly Dictionary<string, string> _sharedUi;
    private readonly int _rpgMakerTextSyntaxVersion;
    private long _contentRevision;
    private long _mutationVersion;
    private long _savedVersion;
    internal event Action<CacheTranslationPublication>? TranslationPublished;

    public TranslationCache(string path, RenPyNativeTranslationStore? nativeStore = null, bool repairRpgMakerText = false)
        : this(path, nativeStore, repairRpgMakerText, null) { }

    private TranslationCache(string path, RenPyNativeTranslationStore? nativeStore, bool repairRpgMakerText,
        string? activePair, bool libraryRenPy = false)
    {
        if (repairRpgMakerText && nativeStore is not null)
            throw new ArgumentException("RPG Maker 文本修复不能用于 Ren'Py 原生存储。", nameof(repairRpgMakerText));
        _path = path;
        _nativeStore = nativeStore;
        _libraryRenPy = libraryRenPy;
        UsesRpgMakerTextSyntax = repairRpgMakerText;
        var native = nativeStore?.Load();
        if (nativeStore is not null && native is null && File.Exists(path))
            PreserveLegacySnapshot(path);
        var document = Load(path, out var originalJson);
        byte[]? originalLegacyJson = null;
        if (nativeStore is not null && native is null && File.Exists(path + ".before-native-v1.json"))
        {
            var legacy = Load(path + ".before-native-v1.json", out originalLegacyJson);
            // If a derived JSON view was removed or rebuilt for another pair,
            // retain the original pair for its first native migration.
            foreach (var pair in legacy.Entries.Where(pair => nativeStore.OwnsKey(pair.Key)))
            {
                if (!document.Entries.TryAdd(pair.Key, pair.Value)) continue;
                if (legacy.Qualities.TryGetValue(pair.Key, out var quality)) document.Qualities[pair.Key] = quality;
            }
            foreach (var pair in legacy.SharedUi.Where(pair => nativeStore.OwnsKey(pair.Key)))
                document.SharedUi.TryAdd(pair.Key, pair.Value);
        }
        if (nativeStore is not null)
        {
            if (native is not null)
            {
                // Only replace this language pair. Other pairs remain available
                // for their own later migration from the same legacy document.
                foreach (var key in document.Entries.Keys.Where(nativeStore.OwnsKey).ToArray())
                { document.Entries.Remove(key); document.Qualities.Remove(key); }
                foreach (var key in document.SharedUi.Keys.Where(nativeStore.OwnsKey).ToArray())
                    document.SharedUi.Remove(key);
                foreach (var pair in native.Entries) document.Entries[pair.Key] = pair.Value;
                foreach (var pair in native.Qualities) document.Qualities[pair.Key] = pair.Value;
                foreach (var pair in native.SharedUi) document.SharedUi[pair.Key] = pair.Value;
                document.Revision = Math.Max(document.Revision, native.Revision) + 1;
            }
            // The derived live view must reflect native manual edits, and the
            // first legacy-only session must eventually create native source.
            document.RequiresSave = true;
        }
        RejectedLabelCount = QuarantineLeakedLines(document, path, nativeStore, originalJson, originalLegacyJson);
        (RejectedLanguageEntryCount, RejectedDraftErrorCount) = QuarantineLanguageErrors(document, path,
            nativeStore, originalJson, originalLegacyJson, activePair, libraryRenPy, repairRpgMakerText);
        if (repairRpgMakerText && document.RpgMakerTextSyntaxVersion < RpgMakerTextSyntax.Version)
        {
            var repair = QuarantineLegacyRpgMakerText(document, path, originalJson);
            RejectedRpgMakerEntryCount = repair.Count;
            RpgMakerRepairBackupPath = repair.BackupPath;
            document.RpgMakerTextSyntaxVersion = RpgMakerTextSyntax.Version;
            document.RequiresSave = true;
        }
        _rpgMakerTextSyntaxVersion = document.RpgMakerTextSyntaxVersion;
        _entries = document.Entries;
        _qualities = document.Qualities;
        foreach (var key in _entries.Keys) IndexName(key);
        _sharedUi = document.SharedUi;
        _choiceReviews = document.ChoiceReviews ?? new(StringComparer.Ordinal);
        if (UsesRenPySyntax && document.InterfaceMenus is { } buttons)
            foreach (var key in buttons)
                if (key is not null && IsInterfaceMenuKey(key)) _interfaceMenus.Add(key);
        _contentRevision = Math.Max(0, document.Revision);
        _mutationVersion = Math.Max(0, document.Revision);
        _savedVersion = document.RequiresSave
            ? _mutationVersion - 1
            : _mutationVersion;
    }

    public string Path => _path;
    public RenPyNativeTranslationStore? NativeStore => _nativeStore;
    internal int RejectedLabelCount { get; }
    internal int RejectedDraftErrorCount { get; }
    public int RejectedLanguageEntryCount { get; }
    public bool UsesRpgMakerTextSyntax { get; }
    public int RejectedRpgMakerEntryCount { get; }
    public string? RpgMakerRepairBackupPath { get; }

    private static (int Count, string? BackupPath) QuarantineLegacyRpgMakerText(
        CacheDocument document, string path, byte[]? originalJson)
    {
        var rejected = document.Entries.Where(pair =>
        {
            // A synthesized legacy Final is not evidence of provider authorship.
            // Unknown provenance, Curated and shared UI remain untouched.
            if (!document.ExplicitGeneratedKeys.Contains(pair.Key)
                || !document.Qualities.TryGetValue(pair.Key, out var quality)
                || quality is not (TranslationResultQuality.MachineDraft or TranslationResultQuality.CodexFinal)) return false;
            var parts = pair.Key.Split('\u001e');
            return parts.Length is 4 or 5
                && RpgMakerTextSyntax.HasLegacyProtectionResidue(parts[^1], pair.Value, parts[1], document.RpgMakerTextSyntaxVersion);
        }).Select(pair => pair.Key).ToArray();
        if (rejected.Length == 0) return (0, null);
        if (originalJson is null) throw new IOException("缺少原始缓存字节，未继续隔离 RPG Maker 旧译文。");
        var backup = PreserveRepairJson(path, originalJson, "rpgmaker-text-repairs");
        foreach (var key in rejected)
        {
            document.Entries.Remove(key);
            document.Qualities.Remove(key);
        }
        document.Revision++;
        document.RequiresSave = true;
        return (rejected.Length, backup);
    }

    private (int Language, int Draft) QuarantineLanguageErrors(CacheDocument document, string path,
        RenPyNativeTranslationStore? nativeStore, byte[]? originalJson, byte[]? originalLegacyJson,
        string? activePair, bool libraryRenPy, bool rpgMaker)
    {
        var rejected = new List<string>();
        var drafts = 0;
        foreach (var (key, value) in document.Entries)
        {
            var quality = document.Qualities.GetValueOrDefault(key, TranslationResultQuality.CodexFinal);
            var parts = key.Split('\u001e');
            if (HasWrongLanguage(parts, value, quality)) rejected.Add(key);
            else if (quality == TranslationResultQuality.MachineDraft
                && (activePair == null || key.StartsWith(activePair, StringComparison.Ordinal))
                && nativeStore?.OwnsKey(key) != false
                && (HasCachedDraftError(parts, value, document, rpgMaker, UsesRenPySyntax)
                    || (libraryRenPy || nativeStore != null) && !string.IsNullOrWhiteSpace(value)
                       && RenPyTextProtector.DamagedUiTemplate(parts, value)))
            {
                // Retain only the endpoints of rejected wire sequences. The
                // next line may continue one, even after its first row is gone.
                if (parts.Length is 4 or 5 && parts[2] == "dialogue" && value != null
                    && ChapterRowLeak.Inspect(parts[^1],value,0,out var ids))
                {
                    if (ids.Last != 0) _removedRowIds[key] = ids;
                    else if (parts.Length == 5 && value == "001") (_removedBareFirstIds ??= new(StringComparer.Ordinal)).Add(key);
                }
                rejected.Add(key);
                drafts++;
            }
        }
        var rejectedShared = document.SharedUi.Where(pair => HasWrongLanguage(pair.Key, pair.Value, TranslationResultQuality.Curated))
            .Select(pair => pair.Key).ToArray();
        if (rejected.Count == 0 && rejectedShared.Length == 0) return (0, 0);

        // All recoverable source snapshots must be durable before removing even
        // one entry. A blocked/conflicting backup aborts construction unchanged.
        if (originalJson is not null) PreserveLanguageRepairJson(path, originalJson);
        if (originalLegacyJson is not null) PreserveLanguageRepairJson(path, originalLegacyJson);
        nativeStore?.PreserveBeforeLanguageRepair();
        foreach (var key in rejected)
        {
            document.Entries.Remove(key);
            document.Qualities.Remove(key);
        }
        foreach (var key in rejectedShared) document.SharedUi.Remove(key);
        document.Revision++;
        document.RequiresSave = true;
        return (rejected.Count + rejectedShared.Length - drafts, drafts);
    }

    private static bool HasWrongLanguage(string key, string? translation, TranslationResultQuality quality) =>
        HasWrongLanguage(key.Split('\u001e'), translation, quality);

    private static bool HasWrongLanguage(string[] parts, string? translation, TranslationResultQuality quality)
    {
        if (string.IsNullOrWhiteSpace(translation)) return false;
        if (parts.Length is not (4 or 5)) return false;
        if (quality == TranslationResultQuality.Curated)
        {
            // Explicitly curated short foreign terms are ambiguous. Automated
            // drafts do not receive this exemption, including one-word answers.
            var trimmed = translation.Trim();
            if (!trimmed.Any(char.IsWhiteSpace)
                && new StringInfo(trimmed).LengthInTextElements <= 6) return false;
        }
        return TargetLanguageValidation.HasUnexpectedKoreanText(parts[^1], translation, parts[1], parts[2]);
    }

    private static void PreserveLanguageRepairJson(string sourcePath, byte[] bytes) =>
        PreserveRepairJson(sourcePath, bytes, "language-repairs");

    private static string PreserveRepairJson(string sourcePath, byte[] bytes, string folderName)
    {
        var fullSourcePath = System.IO.Path.GetFullPath(sourcePath);
        var directory = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(fullSourcePath)!, folderName);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var backup = System.IO.Path.Combine(directory, "translations-" + hash + ".json.backup");
        ValidateRepairPath(fullSourcePath);
        ValidateRepairPath(backup);
        Directory.CreateDirectory(directory);
        ValidateRepairPath(backup);
        if (File.Exists(backup))
        {
            VerifyRepairBackup(backup, bytes);
            return backup;
        }
        var temporary = System.IO.Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                writer.Write(bytes);
                writer.Flush(flushToDisk: true);
            }
            ValidateRepairPath(backup);
            try { File.Move(temporary, backup); }
            catch (IOException) when (File.Exists(backup)) { VerifyRepairBackup(backup, bytes); }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return backup;
    }

    private static void VerifyRepairBackup(string path, byte[] expected)
    {
        ValidateRepairPath(path);
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
            throw new IOException("已有的译文 JSON 备份不匹配，未继续隔离旧译文。");
    }

    private static void ValidateRepairPath(string path)
    {
        for (string? current = System.IO.Path.GetFullPath(path); current is not null; current = System.IO.Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("译文 JSON 备份路径不可包含重解析点，未继续修复。");
        }
    }

    private static void PreserveLegacySnapshot(string path)
    {
        var backup = path + ".before-native-v1.json";
        if (File.Exists(backup)) return;
        var temporary = backup + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { source.CopyTo(destination); destination.Flush(flushToDisk: true); }
            // Publish the complete raw snapshot atomically without overwriting
            // one already created by another language or process.
            try { File.Move(temporary, backup); }
            catch (IOException) when (File.Exists(backup)) { }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal CacheTranslationObservation SubscribeDisplayableTranslations(
        string sourceLanguage,
        string targetLanguage,
        Action<CacheTranslationPublication> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var languagePrefix = string.Join('\u001e', sourceLanguage, targetLanguage) + '\u001e';
        Action<CacheTranslationPublication> subscription = publication =>
        {
            if (publication.Key.StartsWith(languagePrefix, StringComparison.Ordinal))
            {
                observer(publication);
            }
        };

        lock (_gate)
        {
            // Mutations capture their observers under this same gate. An older
            // delayed notification cannot reach a subscription created here;
            // its value is already represented by the initial snapshot.
            var initiallyDisplayableKeys = _entries
                .Where(pair => pair.Key.StartsWith(languagePrefix, StringComparison.Ordinal)
                    && IsDisplayable(pair.Value, QualityForKey(pair.Key))
                    && IsSafeOwnedRenPyTranslation(pair.Key, pair.Value) && !CopiedRpgDisplay(pair.Key, pair.Value))
                .Select(static pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);
            var initiallyRefinedKeys = initiallyDisplayableKeys
                .Where(key => QualityForKey(key) >= TranslationResultQuality.CodexFinal)
                .ToHashSet(StringComparer.Ordinal);
            TranslationPublished += subscription;
            return new CacheTranslationObservation(
                initiallyDisplayableKeys,
                initiallyRefinedKeys,
                _mutationVersion,
                () =>
                {
                    lock (_gate)
                    {
                        TranslationPublished -= subscription;
                    }
                })
            {
                InitiallyCorrectedKeys = initiallyRefinedKeys.Where(key=>QualityForKey(key)==TranslationResultQuality.Curated)
                    .ToHashSet(StringComparer.Ordinal)
            };
        }
    }

    private IReadOnlyDictionary<string,string> _menuLabels = new Dictionary<string,string>();
    internal bool InstallSharedUi(string sourceLanguage, string targetLanguage)
    {
        if (!CommonGameUiTranslations.English(sourceLanguage)) return false;
        var labels=CommonGameUiTranslations.Labels(targetLanguage);
        lock (_gate)
        {
            var changed = false;
            _menuLabels=labels;
            var sharedPrefix = string.Join('\u001e', sourceLanguage, targetLanguage,
                CommonGameUiTranslations.CacheKind) + '\u001e';
            foreach (var key in _sharedUi.Keys.Where(key => key.StartsWith(sharedPrefix, StringComparison.Ordinal)
                         && !labels.ContainsKey(key[sharedPrefix.Length..]))
                         .ToArray())
            {
                _sharedUi.Remove(key);
                changed = true;
            }
            foreach (var pair in labels)
            {
                var key = Key(sourceLanguage, targetLanguage, CommonGameUiTranslations.CacheKind, pair.Key);
                if (_sharedUi.TryGetValue(key, out var existing) && existing == pair.Value) continue;
                _sharedUi[key] = pair.Value;
                changed = true;
            }
            if (changed)
            {
                _contentRevision++;
                _mutationVersion++;
            }
            return changed;
        }
    }

    private bool TryGetSharedUi(string sourceLanguage, string targetLanguage, string kind,
        string context, string text, out string translation)
    {
        translation = null!;
        var scoped = RenPyNativeLanguageContext.TryRead(context, out var languageLayer, out var original);
        if (kind != "ui" || (scoped ? original : context) is not ("menu:main" or "menu:preferences" or "menu:save" or "menu:load"))return false;
        var exactKey = Key(sourceLanguage, targetLanguage, NativeUiCacheKind, scoped ? context : "", text);
        var observeNative = (_libraryRenPy || _nativeStore?.OwnsKey(exactKey) == true) && kind == "ui";
        if (observeNative && _sharedUi.TryGetValue(exactKey, out var nativeOverride))
        {
            translation = nativeOverride;
            return !string.IsNullOrWhiteSpace(translation)
                && IsSafeOwnedRenPyTranslation(exactKey, translation);
        }
        if (RenPyNativeLanguageContext.TryRead(context, out var nativeLanguage, out _)
            && !RenPySourceLanguageLayer.LanguageAliases("en").Contains(nativeLanguage)
            && !(nativeLanguage.Length == 0 && sourceLanguage == "en")) return false;
        if (!CommonGameUiTranslations.English(sourceLanguage)
            || !CommonGameUiTranslations.TryResolve(text, out var label, out _,
                out var prefix, out var suffix)) return false;
        var key = Key(sourceLanguage, targetLanguage, CommonGameUiTranslations.CacheKind, label);
        if (!_sharedUi.TryGetValue(key, out var installed) || !_menuLabels.TryGetValue(label,out var reviewed) || installed != reviewed) return false;
        translation = prefix + installed + suffix;
        if(observeNative && !scoped)
        {
            _sharedUi[exactKey]=translation;
            _contentRevision++;
            _mutationVersion++;
        }
        return true;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    internal long Revision
    {
        get
        {
            lock (_gate)
            {
                return _contentRevision;
            }
        }
    }

    public bool TryGet(string sourceLanguage, string targetLanguage, string kind, string text, out string translation)
        => TryGet(sourceLanguage, targetLanguage, kind, string.Empty, text, out translation);

    public bool TryGet(
        string sourceLanguage,
        string targetLanguage,
        string kind,
        string context,
        string text,
        out string translation)
    {
        Recall(sourceLanguage, targetLanguage, kind, context, text);
        RecallCharacter(sourceLanguage, targetLanguage, kind, context, text);
        lock (_gate)
        {
            if (TryGetSharedUi(sourceLanguage, targetLanguage, kind, context, text, out translation)) return true;
            var key = Key(sourceLanguage, targetLanguage, kind, context, text);
            if (kind == "ui" && _interfaceMenus.Count>0)
                key = InterfaceMenuFallback(sourceLanguage, targetLanguage, context, text, key);
            if (_entries.TryGetValue(key, out translation!) && IsSafeOwnedRenPyTranslation(key, translation)
                && !CopiedRpgDisplay(key, translation)) return true;
            translation = null!;
            return false;
        }
    }

    internal bool TryGetEntry(
        string sourceLanguage,
        string targetLanguage,
        string kind,
        string text,
        out CachedTranslation translation) => TryGetEntry(
            sourceLanguage,
            targetLanguage,
            kind,
            string.Empty,
            text,
            out translation);

    internal bool TryGetEntry(
        string sourceLanguage,
        string targetLanguage,
        string kind,
        string context,
        string text,
        out CachedTranslation translation)
    {
        Recall(sourceLanguage, targetLanguage, kind, context, text);
        RecallCharacter(sourceLanguage, targetLanguage, kind, context, text);
        lock (_gate)
        {
            if (TryGetSharedUi(sourceLanguage, targetLanguage, kind, context, text, out var shared))
            {
                translation = new CachedTranslation(shared, TranslationResultQuality.Curated);
                return true;
            }
            var key = Key(sourceLanguage, targetLanguage, kind, context, text);
            if (kind == "ui" && _interfaceMenus.Count>0)
                key = InterfaceMenuFallback(sourceLanguage, targetLanguage, context, text, key);
            if (!_entries.TryGetValue(key, out var value) || !IsSafeOwnedRenPyTranslation(key, value)
                || CopiedRpgDisplay(key, value))
            {
                translation = default;
                return false;
            }

            translation = new CachedTranslation(value, QualityForKey(key));
            return true;
        }
    }

    public void Set(string sourceLanguage, string targetLanguage, string kind, string text, string translation)
        => Set(sourceLanguage, targetLanguage, kind, string.Empty, text, translation);

    public void Set(
        string sourceLanguage,
        string targetLanguage,
        string kind,
        string context,
        string text,
        string translation)
    {
        Publish(
            sourceLanguage,
            targetLanguage,
            kind,
            context,
            text,
            translation,
            TranslationResultQuality.CodexFinal,
            replaceEqualQuality: true);
    }

    internal bool CanPublishChapterLine(string sourceLanguage, string targetLanguage, string kind,
        string context, string source, string translation)
    {
        var key = Key(sourceLanguage, targetLanguage, kind, context, source);
        translation = GameGlossary.Correct(sourceLanguage, targetLanguage, kind, source, translation);
        lock (_gate)
            return !LeakedLine(key, translation, TranslationResultQuality.MachineDraft)
                && IsSafeOwnedRenPyTranslation(key, translation, TranslationResultQuality.MachineDraft)
                && !CopiedRpgDisplay(key, translation, TranslationResultQuality.MachineDraft)
                && !IsNativeScriptCode(kind, context, source)
                && !HasDefiniteDraftError(sourceLanguage, targetLanguage, kind, source, translation)
                && !(UsesRenPySyntax && HasDisplacedRenPyVariable(sourceLanguage, targetLanguage, kind, source, translation))
                && !(UsesRpgMakerTextSyntax && RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, translation, targetLanguage, kind, sourceLanguage));
    }

    // The bridge still sees the ordinary menu key. Store only digests to
    // distinguish a previous context-free draft from one checked against
    // this prompt. A failed/cancelled review leaves the last value intact.
    private readonly Dictionary<string,string> _choiceReviews;
    private static string ChoiceDigest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal bool NeedsChoiceReview(string source,string target,string layer,string text,string previous)
    {
        if (previous.Length==0 || !TryGetEntry(source,target,"menu",layer,text,out var old)
            || old.Quality!=TranslationResultQuality.MachineDraft) return false;
        var key=ChoiceDigest(Key(source,target,"menu",layer,text));
        lock (_gate)
            return _choiceReviews.GetValueOrDefault(key)!=ChoiceDigest(previous+"\0"+old.Text);
    }

    internal CachePublishResult Publish(
        string sourceLanguage,
        string targetLanguage,
        string kind,
        string context,
        string text,
        string translation,
        TranslationResultQuality quality,
        bool replaceEqualQuality,
        string choiceHistory = "")
    {
        CachePublishResult result;
        CacheTranslationPublication publication;
        Action<CacheTranslationPublication>? observers;
        lock (_gate)
        {
            var key = Key(sourceLanguage, targetLanguage, kind, context, text);
            if (quality == TranslationResultQuality.MachineDraft)
            {
                translation = GameGlossary.Correct(sourceLanguage,targetLanguage,kind,text,translation);
                if (kind is "menu" or "dialogue" && LinkedNames is {} links && links.Language==sourceLanguage
                    && links.Target==targetLanguage && links.Layer==IdentityContext("name",context))
                    translation=links.RestoreEcho(kind,text,translation,this);
            }
            if (LeakedLine(key, translation, quality) || !IsSafeOwnedRenPyTranslation(key, translation, quality)
                || quality == TranslationResultQuality.MachineDraft
                    && (IsNativeScriptCode(kind, context, text)
                        || CopiedRpgDisplay(key, translation, quality)
                        || HasDefiniteDraftError(sourceLanguage, targetLanguage, kind, text, translation)
                        || UsesRenPySyntax && HasDisplacedRenPyVariable(sourceLanguage, targetLanguage, kind, text, translation)
                        || UsesRpgMakerTextSyntax && RpgMakerTextSyntax.HasUntranslatedVisibleBracket(text, translation, targetLanguage, kind, sourceLanguage)))
            {
                var retained = _entries.TryGetValue(key, out var existing)
                    && IsSafeOwnedRenPyTranslation(key, existing) && !CopiedRpgDisplay(key, existing);
                return new CachePublishResult(retained ? existing! : text,
                    retained ? QualityForKey(key) : quality, CandidateAccepted: false,
                    StateChanged: false, TextChanged: false, Revision: _contentRevision);
            }
            if (UsesRpgMakerTextSyntax && kind == "description" && quality == TranslationResultQuality.MachineDraft)
                translation = RpgMakerEffectLabel.Format(sourceLanguage, targetLanguage, text, translation);
            bool reviewed=kind=="menu" && choiceHistory.Length!=0 && quality==TranslationResultQuality.MachineDraft;
            bool RecordReview()
            {
                if (!reviewed) return false;
                var identity=ChoiceDigest(key);
                var stamp=ChoiceDigest(choiceHistory+"\0"+translation);
                if (_choiceReviews.GetValueOrDefault(identity)==stamp) return false;
                _choiceReviews[identity]=stamp;
                return true;
            }
            if (_entries.TryGetValue(key, out var current) && IsSafeOwnedRenPyTranslation(key, current)
                && !CopiedRpgDisplay(key, current))
            {
                var currentQuality = QualityForKey(key);
                var qualityComparison = quality.CompareTo(currentQuality);
                var sameText = string.Equals(current, translation, StringComparison.Ordinal);
                if (qualityComparison < 0
                    || qualityComparison == 0 && !sameText && !replaceEqualQuality)
                {
                    return new CachePublishResult(
                        current,
                        currentQuality,
                        CandidateAccepted: false,
                        StateChanged: false,
                        TextChanged: false,
                        Revision: _contentRevision);
                }

                var qualityChanged = qualityComparison > 0;
                var textChanged = !sameText;
                if (!qualityChanged && !textChanged)
                {
                    var recorded=RecordReview();
                    if (recorded) _mutationVersion++;
                    return new CachePublishResult(
                        current,
                        currentQuality,
                        CandidateAccepted: true,
                        StateChanged: recorded,
                        TextChanged: false,
                        Revision: _contentRevision);
                }

                _entries[key] = translation;
                _qualities[key] = quality;
                _mutationVersion++;
                if (textChanged)
                {
                    _contentRevision++;
                }

                result = new CachePublishResult(
                    translation,
                    quality,
                    CandidateAccepted: true,
                    StateChanged: true,
                    TextChanged: textChanged,
                    Revision: _contentRevision);
            }
            else
            {
                _entries[key] = translation;
                _qualities[key] = quality;
                _mutationVersion++;
                _contentRevision++;
                result = new CachePublishResult(
                    translation,
                    quality,
                    CandidateAccepted: true,
                    StateChanged: true,
                    TextChanged: true,
                    Revision: _contentRevision);
            }

            RecordReview();
            if (kind == "name") IndexName(key);
            publication = new CacheTranslationPublication(
                key, IsDisplayable(translation, quality), _mutationVersion, quality);
            observers = TranslationPublished;
        }

        NotifyTranslationPublished(observers, publication);
        return result;
    }

    internal bool TrySetIfAbsent(
        string sourceLanguage,
        string targetLanguage,
        string kind,
        string context,
        string text,
        string translation)
    {
        CacheTranslationPublication publication;
        Action<CacheTranslationPublication>? observers;
        lock (_gate)
        {
            var key = Key(sourceLanguage, targetLanguage, kind, context, text);
            if (!IsSafeOwnedRenPyTranslation(key, translation)) return false;
            if (_entries.ContainsKey(key))
            {
                return false;
            }

            _entries[key] = translation;
            IndexName(key);
            _qualities[key] = TranslationResultQuality.CodexFinal;
            _mutationVersion++;
            _contentRevision++;
            publication = new CacheTranslationPublication(
                key,
                IsDisplayable(translation, TranslationResultQuality.CodexFinal),
                _mutationVersion,
                TranslationResultQuality.CodexFinal);
            observers = TranslationPublished;
        }

        NotifyTranslationPublished(observers, publication);
        return true;
    }

    internal bool Remove(
        string sourceLanguage,
        string targetLanguage,
        string kind,
        string context,
        string text)
    {
        CacheTranslationPublication publication;
        Action<CacheTranslationPublication>? observers;
        lock (_gate)
        {
            var key = Key(sourceLanguage, targetLanguage, kind, context, text);
            if (!_entries.Remove(key))
            {
                return false;
            }

            IndexName(key, true);
            if (kind=="menu" && _choiceReviews.Count!=0) _choiceReviews.Remove(ChoiceDigest(key));
            _qualities.Remove(key);
            _mutationVersion++;
            _contentRevision++;
            publication = new CacheTranslationPublication(key, false, _mutationVersion, null);
            observers = TranslationPublished;
        }

        NotifyTranslationPublished(observers, publication);
        return true;
    }

    private static bool IsDisplayable(string translation, TranslationResultQuality quality) =>
        !string.IsNullOrWhiteSpace(translation) && quality >= TranslationResultQuality.MachineDraft;

    private bool IsSafeOwnedRenPyTranslation(string key, string translation, TranslationResultQuality? quality = null)
    {
        if (!_libraryRenPy && (_nativeStore is null || !_nativeStore.OwnsKey(key))) return true;
        var parts = key.Split('\u001e');
        // A legacy human or unclassified edit may have used doubled braces
        // literally. Apply the new template rejection only to explicit drafts.
        return parts.Length is 4 or 5
            && RenPyTextProtector.HasSameRenPyControls(parts[^1], translation,
                checkTemplateTags: (quality ?? QualityForKey(key)) == TranslationResultQuality.MachineDraft);
    }

    private static void NotifyTranslationPublished(
        Action<CacheTranslationPublication>? observers,
        CacheTranslationPublication publication)
    {
        if (observers is null)
        {
            return;
        }

        // A statistics subscriber must not invalidate a committed cache write
        // or prevent another subscriber from receiving that same mutation.
        foreach (Action<CacheTranslationPublication> observer in observers.GetInvocationList())
        {
            try
            {
                observer(publication);
            }
            catch (Exception)
            {
            }
        }
    }

    private TranslationResultQuality QualityForKey(string key) =>
        _qualities.TryGetValue(key, out var quality)
        && Enum.IsDefined(quality)
            ? quality
            : TranslationResultQuality.CodexFinal;

    public async Task SaveAsync(CancellationToken cancellationToken) =>
        _ = await SaveCoreAsync(force: true, cancellationToken).ConfigureAwait(false);

    internal async Task SavePendingAsync(CancellationToken cancellationToken) =>
        _ = await SaveCoreAsync(force: false, cancellationToken).ConfigureAwait(false);

    internal Task<CacheSaveResult> SavePendingWithResultAsync(
        CancellationToken cancellationToken) =>
        SaveCoreAsync(force: false, cancellationToken);

    internal async Task<RenPyNativeTranslationStore?> SaveNativePackageAsync(CancellationToken cancellationToken)
    {
        if (_nativeStore is null) return null;
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CacheDocument snapshot;
            lock (_gate) { snapshot = SnapshotDocument(); }
            await _nativeStore.SaveAsync(snapshot.Entries, snapshot.Qualities, snapshot.SharedUi,
                snapshot.Revision, cancellationToken).ConfigureAwait(false);
            // Exporting an idle project's native files must not rewrite a live
            // process's JSON view or mark that independent view as saved.
            return _nativeStore;
        }
        finally { _saveGate.Release(); }
    }

    private CacheDocument SnapshotDocument() => new()
    {
        Revision = _contentRevision,
        Entries = new Dictionary<string, string>(_entries, StringComparer.Ordinal),
        Qualities = new Dictionary<string, TranslationResultQuality>(_qualities, StringComparer.Ordinal),
        SharedUi = new Dictionary<string, string>(_sharedUi, StringComparer.Ordinal),
        RpgMakerTextSyntaxVersion = _rpgMakerTextSyntaxVersion,
        ChoiceReviews = _choiceReviews.Count==0 ? null : new(_choiceReviews,StringComparer.Ordinal),
        InterfaceMenus = _interfaceMenus.Count==0 ? null : _interfaceMenus.ToArray(),
    };

    private async Task<CacheSaveResult> SaveCoreAsync(
        bool force,
        CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken);
        string? temporaryPath = null;
        try
        {
            // Take the snapshot only after acquiring the asynchronous writer
            // gate. A later concurrent save therefore includes every entry
            // observed by an earlier save and cannot overwrite it with an
            // older snapshot.
            CacheDocument snapshot;
            long snapshotMutationVersion;
            lock (_gate)
            {
                if (!force && _mutationVersion <= _savedVersion)
                {
                    return new CacheSaveResult(
                        Saved: false,
                        Revision: _contentRevision,
                        EntryCount: _entries.Count);
                }

                snapshotMutationVersion = _mutationVersion;
                snapshot = SnapshotDocument();
            }

            if (_nativeStore is not null)
                await _nativeStore.SaveAsync(snapshot.Entries, snapshot.Qualities, snapshot.SharedUi,
                    snapshot.Revision, cancellationToken).ConfigureAwait(false);

            var directory = System.IO.Path.GetDirectoryName(_path)
                ?? throw new InvalidOperationException("缓存路径没有父目录。");
            Directory.CreateDirectory(directory);
            temporaryPath = System.IO.Path.Combine(
                directory,
                $".{System.IO.Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(
                temporaryPath,
                JsonSerializer.Serialize(snapshot, JsonOptions),
                cancellationToken);
            if (File.Exists(_path))
            {
                File.Replace(
                    temporaryPath,
                    _path,
                    destinationBackupFileName: null,
                    ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temporaryPath, _path);
            }
            temporaryPath = null;
            lock (_gate)
            {
                _savedVersion = Math.Max(_savedVersion, snapshotMutationVersion);
            }

            return new CacheSaveResult(
                Saved: true,
                Revision: snapshot.Revision,
                EntryCount: snapshot.Entries.Count);
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (exception is IOException
                                                  or UnauthorizedAccessException)
                {
                }
            }

            _saveGate.Release();
        }
    }

    public static string Key(string sourceLanguage, string targetLanguage, string kind, string text) =>
        string.Join('\u001e', sourceLanguage, targetLanguage, kind, TextIdentity.Canonicalize(text));

    public static string Key(
        string sourceLanguage,
        string targetLanguage,
        string kind,
        string context,
        string text)
    {
        context = IdentityContext(kind, context);
        return context.Length == 0
            ? Key(sourceLanguage, targetLanguage, kind, text)
            : string.Join(
                '\u001e',
                sourceLanguage,
                targetLanguage,
                kind,
                context,
                TextIdentity.Canonicalize(text));
    }

    internal static string IdentityContext(string? kind, string? context)
    {
        // A displayed name is a glossary identity, not a branch-specific line.
        // Once "Anna" has been translated, every dialogue box, tooltip and
        // database occurrence must share that one value instead of opening a
        // new provider request for each scene-specific context.
        if (string.Equals(kind?.Trim(), "name", StringComparison.OrdinalIgnoreCase))
        {
            if (RenPyNativeLanguageContext.TryRead(context, out var language, out _))
                return RenPyNativeLanguageContext.Scope(language, "");
            return string.Empty;
        }

        return TextIdentity.Canonicalize(context ?? string.Empty);
    }

    private static CacheDocument Load(string path) => Load(path, out _);

    // A linked installation can read this snapshot while the owner atomically
    // replaces its cache. Keep the opened version stable without blocking the swap.
    internal static FileStream OpenSnapshotForRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static CacheDocument Load(string path, out byte[]? originalBytes)
    {
        originalBytes = null;
        try
        {
            using (var input = OpenSnapshotForRead(path))
            {
                var length = input.Length;
                if (length > Array.MaxLength) throw new IOException("译文缓存过大，无法完整读取。");
                originalBytes = new byte[(int)length];
                input.ReadExactly(originalBytes);
            }
            using var reader = new StreamReader(new MemoryStream(originalBytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var document = JsonSerializer.Deserialize<CacheDocument>(reader.ReadToEnd(), JsonOptions);
            if (document?.Entries is null)
            {
                throw new JsonException("缓存文档缺少有效的 entries 对象。");
            }

            // Explicit JSON null is valid input syntax but carries no recorded
            // provenance. Normalize it before name migration reads the map.
            if (document.Qualities is null)
            {
                document.Qualities = new(StringComparer.Ordinal);
                document.RequiresSave = true;
            }
            document.ExplicitGeneratedKeys = document.Qualities
                .Where(pair => pair.Value is TranslationResultQuality.MachineDraft or TranslationResultQuality.CodexFinal)
                .Select(pair => TryReadKey(pair.Key, out _, out var canonical) ? canonical : pair.Key)
                .ToHashSet(StringComparer.Ordinal);

            var loadedVersion = document.Version;
            document.SharedUi ??= new(StringComparer.Ordinal);
            // Older bridges ignore this separate field. Never leave reserved
            // entries in their generic by-text input when upgrading a cache.
            var legacySharedKeys = document.Entries.Keys.Where(key =>
            {
                var parts = key.Split('\u001e');
                return parts.Length is 4 or 5 && parts[2] == CommonGameUiTranslations.CacheKind;
            }).ToArray();
            foreach (var key in legacySharedKeys)
            {
                document.SharedUi.TryAdd(key, document.Entries[key]);
                document.Entries.Remove(key);
                document.Qualities?.Remove(key);
            }
            if (legacySharedKeys.Length > 0)
            {
                document.Revision++;
                document.RequiresSave = true;
            }
            var contextualNamesCollapsed = CollapseContextualNames(document);
            document.Revision = Math.Max(0, document.Revision);
            document.Entries = NormalizeLegacyEntries(document.Entries);
            document.Qualities = NormalizeQualities(
                document.Qualities ?? new Dictionary<string, TranslationResultQuality>(
                    StringComparer.Ordinal),
                document.Entries);
            if (loadedVersion < 4)
            {
                // v1.2.38 was the first Microsoft-draft release. Its protected
                // Ren'Py tags were sent directly adjacent to translatable text,
                // so Azure could preserve the first and last English words as
                // though they were part of the placeholder boundary. Drafts
                // are deliberately disposable; remove only that low-quality
                // generation once, while preserving all CodexFinal and legacy
                // user-curated entries.
                var staleDraftKeys = document.Qualities
                    .Where(static pair =>
                        pair.Value == TranslationResultQuality.MachineDraft)
                    .Select(static pair => pair.Key)
                    .ToArray();
                foreach (var staleDraftKey in staleDraftKeys)
                {
                    document.Entries.Remove(staleDraftKey);
                    document.Qualities.Remove(staleDraftKey);
                }

                if (staleDraftKeys.Length > 0)
                {
                    document.Revision++;
                }
            }

            if (contextualNamesCollapsed)
            {
                // v5 turns every contextual five-part name key into one
                // four-part glossary key. Increment the content revision so a
                // running bridge that observes the migrated file reloads it.
                document.Revision++;
            }

            if (loadedVersion < CurrentDocumentVersion || contextualNamesCollapsed)
            {
                document.RequiresSave = true;
            }

            document.Version = CurrentDocumentVersion;
            return document;
        }
        catch (FileNotFoundException)
        {
            return new CacheDocument();
        }
        catch (DirectoryNotFoundException)
        {
            return new CacheDocument();
        }
        catch (Exception exception)
        {
            // A failed read/migration is not an empty cache. Abort before any
            // startup or incremental save can replace the existing source.
            throw new IOException("无法读取或迁移译文缓存，已保留原文件，未继续覆盖。请检查缓存文件：" + path,
                exception);
        }
    }

    private static Dictionary<string, string> NormalizeLegacyEntries(
        IReadOnlyDictionary<string, string> entries)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        // Prefer entries already in canonical form if an old cache contains
        // both whitespace variants. Four-part keys remain byte-for-byte
        // compatible; five-part keys add branch/context identity before text.
        foreach (var pair in entries)
        {
            if (!TryReadKey(pair.Key, out _, out var canonicalKey))
            {
                result[pair.Key] = pair.Value;
                continue;
            }

            if (string.Equals(pair.Key, canonicalKey, StringComparison.Ordinal))
            {
                result[canonicalKey] = pair.Value;
            }
        }

        foreach (var pair in entries)
        {
            if (!TryReadKey(pair.Key, out _, out var canonicalKey))
            {
                continue;
            }

            result.TryAdd(canonicalKey, pair.Value);
        }

        return result;
    }

    private static Dictionary<string, TranslationResultQuality> NormalizeQualities(
        IReadOnlyDictionary<string, TranslationResultQuality> qualities,
        IReadOnlyDictionary<string, string> entries)
    {
        var normalized = new Dictionary<string, TranslationResultQuality>(StringComparer.Ordinal);
        foreach (var pair in qualities)
        {
            if (!TryReadKey(pair.Key, out _, out var canonicalKey)
                || !entries.ContainsKey(canonicalKey)
                || !Enum.IsDefined(pair.Value))
            {
                continue;
            }

            if (string.Equals(pair.Key, canonicalKey, StringComparison.Ordinal))
            {
                normalized[canonicalKey] = pair.Value;
            }
        }

        foreach (var pair in qualities)
        {
            if (!TryReadKey(pair.Key, out _, out var canonicalKey)
                || !entries.ContainsKey(canonicalKey)
                || !Enum.IsDefined(pair.Value))
            {
                continue;
            }

            normalized.TryAdd(canonicalKey, pair.Value);
        }

        // v1/v2 documents and manually maintained caches have no provenance.
        // They were produced by the former Codex-only pipeline (or explicitly
        // curated by the user), so preserving them as final prevents a newly
        // enabled machine provider from silently downgrading established work.
        foreach (var key in entries.Keys)
        {
            normalized.TryAdd(key, TranslationResultQuality.CodexFinal);
        }

        return normalized;
    }

    private static bool TryReadKey(
        string key,
        out string[] parts,
        out string canonicalKey)
    {
        parts = key.Split('\u001e');
        canonicalKey = string.Empty;
        if (parts.Length == 4)
        {
            canonicalKey = Key(parts[0], parts[1], parts[2], parts[3]);
            return true;
        }

        if (parts.Length == 5)
        {
            canonicalKey = Key(parts[0], parts[1], parts[2], parts[3], parts[4]);
            return true;
        }

        return false;
    }

    private static bool CollapseContextualNames(CacheDocument document)
    {
        var candidates = new List<NameMigrationCandidate>();
        foreach (var pair in document.Entries)
        {
            var parts = pair.Key.Split('\u001e');
            if ((parts.Length != 4 && parts.Length != 5)
                || !string.Equals(parts[2], "name", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var quality = document.Qualities.TryGetValue(pair.Key, out var recordedQuality)
                          && Enum.IsDefined(recordedQuality)
                ? recordedQuality
                : TranslationResultQuality.CodexFinal;
            // A scene id can collapse, but native languages remain separate.
            var canonical = Key(parts[0], parts[1], parts[2], parts.Length == 5 ? parts[3] : "", parts[^1]);
            candidates.Add(new NameMigrationCandidate(
                pair.Key, canonical, pair.Value, quality,
                UntranslatedDraft: quality == TranslationResultQuality.MachineDraft
                    && HasDefiniteDraftError(parts[0], parts[1], parts[2], parts[^1], pair.Value),
                IsContextual: parts.Length == 5 && pair.Key != canonical));
        }

        var changed = false;
        foreach (var group in candidates.GroupBy(
                     static candidate => candidate.CanonicalKey,
                     StringComparer.Ordinal))
        {
            if (!group.Any(static candidate => candidate.IsContextual))
            {
                continue;
            }

            var sameResultCounts = group
                .GroupBy(static candidate => (candidate.Quality, candidate.Translation))
                .ToDictionary(static values => values.Key, static values => values.Count());
            var selected = group
                .OrderByDescending(static candidate => candidate.Quality)
                // A legacy, already-translated spelling must survive when a
                // same-quality global echo would otherwise win and be removed.
                .ThenBy(static candidate => candidate.UntranslatedDraft)
                .ThenBy(static candidate => candidate.IsContextual)
                .ThenByDescending(candidate => sameResultCounts[(candidate.Quality, candidate.Translation)])
                .ThenBy(static candidate => candidate.RawKey, StringComparer.Ordinal)
                .First();

            foreach (var candidate in group)
            {
                document.Entries.Remove(candidate.RawKey);
                document.Qualities.Remove(candidate.RawKey);
            }

            document.Entries[selected.CanonicalKey] = selected.Translation;
            document.Qualities[selected.CanonicalKey] = selected.Quality;
            changed = true;
        }

        return changed;
    }
}
