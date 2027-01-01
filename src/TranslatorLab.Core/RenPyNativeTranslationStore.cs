using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed record RenPyNativeSaveDiagnostics(
    int EntryCount = 0,
    int RenderedStringCount = 0,
    int ConflictingSourceCount = 0,
    int SkippedEntryCount = 0);

internal sealed record RenPyStandaloneFile(string RelativePath, byte[] Contents);
internal sealed record RenPyStandaloneSnapshot(
    IReadOnlyList<RenPyStandaloneFile> Files,
    RenPyNativeSaveDiagnostics Diagnostics)
{
    internal string? ScreenChoicesScript { get; init; }
}

internal sealed record RenPyNativeTranslationSnapshot(
    Dictionary<string, string> Entries,
    Dictionary<string, TranslationResultQuality> Qualities,
    Dictionary<string, string> SharedUi,
    long Revision);

/// <summary>
/// Owns a deliberately small, non-executable subset of Ren'Py translation source.
/// The old/new statements are usable by Ren'Py alone. Comments retain contextual
/// identities that a global string table cannot express, without running Python.
/// </summary>
internal sealed class RenPyNativeTranslationStore
{
    private const string Owner = "en-cn-live-translator.native-strings";
    private const string Header = "# TranslatorLAB native strings v1";
    private const string StandaloneHeader = "# TranslatorLAB standalone native strings v1";
    private const string PairPrefix = "# Language pair: ";
    private const string EntryPrefix = "# lt-entry ";
    private const string RevisionPrefix = "# lt-revision ";
    private const string FallbackPrefix = "# lt-source-fallback ";
    private const string FileName = "strings.rpy";
    private const long MaximumSourceBytes = 256L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly Regex LanguagePattern = new(@"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ReservedLanguages = new(StringComparer.Ordinal)
    {
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue",
        "def", "del", "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in",
        "is", "lambda", "nonlocal", "not", "or", "pass", "raise", "return", "try", "while", "with", "yield",
        "none", "_live_translator_fonts",
    };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _languagePrefix;
    private readonly string _sourcePath;
    private readonly string _manifestPath;
    private bool _loaded;
    private string? _knownSourceHash;
    private RenPySourceLanguageLayer? _sourceLayer;
    private bool _sourceLayerResolved;

    private sealed record Manifest(int SchemaVersion, string Owner, string SourceLanguage, string TargetLanguage, string LanguageName);
    private sealed record Entry(string Key, string Translation, TranslationResultQuality Quality, bool SharedUi = false);
    private sealed record Selection(string Source, string Translation, Entry[] Winners);
    private sealed record SourceFallback(string Source, string Translation);
    private sealed record Parsed(RenPyNativeTranslationSnapshot Snapshot, List<Entry> Entries, Dictionary<string, string> Strings);

    public RenPyNativeTranslationStore(
        string gameDirectory,
        string sourceLanguage,
        string targetLanguage,
        string? resolvedLanguageName = null,
        RenPySourceLanguageLayer? sourceLayer = null,
        bool sourceLayerResolved = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        ValidateLanguageCode(sourceLanguage);
        ValidateLanguageCode(targetLanguage);
        GameDirectory = Path.GetFullPath(gameDirectory);
        SourceLanguage = sourceLanguage;
        TargetLanguage = targetLanguage;
        _sourceLayer = sourceLayer;
        _sourceLayerResolved = sourceLayerResolved || sourceLayer is not null;
        LanguageName = resolvedLanguageName ?? PairLanguageName(GameDirectory, sourceLanguage, targetLanguage);
        if (!LanguagePattern.IsMatch(LanguageName) || ReservedLanguages.Contains(LanguageName))
            throw new ArgumentException("Ren'Py 语言标识必须是安全的 ASCII 名称。", nameof(resolvedLanguageName));
        ManagedDirectory = Path.Combine(GameDirectory, "tl", LanguageName, "live_translator");
        _sourcePath = Path.Combine(ManagedDirectory, FileName);
        _manifestPath = Path.Combine(ManagedDirectory, "manifest.json");
        _languagePrefix = sourceLanguage + '\u001e' + targetLanguage + '\u001e';
        ValidatePaths();
    }

    public string GameDirectory { get; }
    public string ManagedDirectory { get; }
    public string LanguageName { get; }
    public string SourceLanguage { get; }
    public string TargetLanguage { get; }
    public RenPyNativeSaveDiagnostics LastSaveDiagnostics { get; private set; } = new();
    internal bool OwnsKey(string key) => key.StartsWith(_languagePrefix, StringComparison.Ordinal);
    internal RenPySourceLanguageLayer? ResolveSourceLayer()
    {
        ValidatePaths();
        if (!_sourceLayerResolved)
        {
            _sourceLayer = RenPySourceLanguageLayer.Load(GameDirectory, SourceLanguage);
            _sourceLayerResolved = true;
        }
        return _sourceLayer;
    }

    internal void PreserveBeforeLanguageRepair()
    {
        _gate.Wait();
        try
        {
            var bytes = ReadOwnedSource();
            if (bytes is null) return;
            if (_loaded && Hash(bytes) != _knownSourceHash)
                throw new IOException("原生译文文件在语言检查期间被修改，未继续修复。");
            var directory = Path.Combine(GameDirectory, "LiveTranslatorData", "language-repairs");
            for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("译文备份路径不可包含重解析点。");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, LanguageName + "-" + Hash(bytes) + ".strings.rpy.backup");
            if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("译文备份文件不可为重解析点。");
            if (File.Exists(path))
            {
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    throw new IOException("已有的原生译文备份不匹配，未继续修复。");
                return;
            }
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var backup = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    backup.Write(bytes);
                    backup.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: false);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { _gate.Release(); }
    }

    public RenPyNativeTranslationSnapshot? Load()
    {
        _gate.Wait();
        try
        {
            var bytes = ReadOwnedSource();
            _loaded = true;
            _knownSourceHash = bytes is null ? null : Hash(bytes);
            if (bytes is null) return null;
            var parsed = Parse(bytes);
            LastSaveDiagnostics = Describe(parsed.Entries);
            return parsed.Snapshot;
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(
        IReadOnlyDictionary<string, string> entries,
        IReadOnlyDictionary<string, TranslationResultQuality> qualities,
        IReadOnlyDictionary<string, string> sharedUi,
        long revision,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ValidateOwnership();
            Directory.CreateDirectory(ManagedDirectory);
            await using var writer = await AcquireWriterAsync(cancellationToken).ConfigureAwait(false);
            var current = ReadOwnedSource(allowWriterOnly: true);
            var currentHash = current is null ? null : Hash(current);
            if (_loaded && currentHash != _knownSourceHash)
                throw new IOException("原生译文文件已被其他程序或人工修改，请重新载入后再保存。");
            if (current is not null) _ = Parse(current); // Never overwrite malformed or injected source.
            var records = entries.Where(pair => OwnsKey(pair.Key))
                .Select(pair => new Entry(pair.Key, pair.Value,
                    qualities.TryGetValue(pair.Key, out var quality) && Enum.IsDefined(quality)
                        ? quality : TranslationResultQuality.CodexFinal))
                .Concat(sharedUi.Where(pair => OwnsKey(pair.Key))
                    .Select(pair => new Entry(pair.Key, pair.Value, TranslationResultQuality.Curated, true)))
                .OrderBy(entry => entry.Key, StringComparer.Ordinal).ThenBy(entry => entry.SharedUi).ToList();
            var content = Render(records, Math.Max(0, revision), includeMetadata: true);
            var bytes = Utf8.GetBytes(content);
            if (bytes.LongLength > MaximumSourceBytes)
                throw new InvalidDataException("原生译文文件超出安全大小限制。");
            cancellationToken.ThrowIfCancellationRequested();
            if (current is null || !current.AsSpan().SequenceEqual(bytes))
                await WriteAtomicallyAsync(_sourcePath, bytes, cancellationToken).ConfigureAwait(false);
            if (!File.Exists(_manifestPath))
            {
                // Identity is stable, so subsequent saves only replace the one source file.
                var manifest = new Manifest(1, Owner, SourceLanguage, TargetLanguage, LanguageName);
                await WriteAtomicallyAsync(_manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions), CancellationToken.None).ConfigureAwait(false);
            }
            _loaded = true;
            _knownSourceHash = Hash(bytes);
            LastSaveDiagnostics = Describe(records);
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<RenPyStandaloneFile>> GetStandaloneFilesAsync(CancellationToken cancellationToken = default) =>
        (await GetStandaloneSnapshotAsync(cancellationToken).ConfigureAwait(false)).Files;

    public async Task<RenPyStandaloneSnapshot> GetStandaloneSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var bytes = ReadOwnedSource();
            if (bytes is null) return new(Array.Empty<RenPyStandaloneFile>(), new());
            var parsed = Parse(bytes);
            var choices = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var clean = Render(parsed.Entries, parsed.Snapshot.Revision, includeMetadata: false, choices);
            return new(new[] { new RenPyStandaloneFile($"game/tl/{LanguageName}/live_translator/{FileName}", Utf8.GetBytes(clean)) },
                Describe(parsed.Entries)) { ScreenChoicesScript = RenderScreenChoices(choices) };
        }
        finally { _gate.Release(); }
    }

    // Exact keys are required for Ren'Py old/new lookup. The live cache
    // deliberately trims keys, so the creator and reviewer bypass that cache.
    internal RenPyStandaloneSnapshot CreatorSnapshot(IReadOnlyDictionary<string,string> exact,CancellationToken token)
    {
        var bytes=CreatorTable(SourceLanguage,TargetLanguage,LanguageName,exact,token);
        return new([new RenPyStandaloneFile($"game/tl/{LanguageName}/live_translator/{FileName}",bytes)],
            new(exact.Count,exact.Count));
    }

    internal static byte[] CreatorTable(string source,string target,string language,
        IReadOnlyDictionary<string,string> exact,CancellationToken token)
    {
        if(exact.Count is 0 or >250000)throw new InvalidDataException("No usable translations or too many entries.");
        var text=new StringBuilder(StandaloneHeader).Append('\n').Append(PairPrefix).Append(source)
            .Append(" -> ").Append(target).Append("\n\ntranslate ").Append(language).Append(" strings:\n");
        foreach(var (key,value) in exact.OrderBy(k=>k.Key,StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if(!CreatorReview.Safe(key,value))throw new InvalidDataException("Unsafe translation in project.");
            text.Append("\n    old ").Append(QuoteExact(key)).Append("\n    new ").Append(QuoteExact(value)).Append('\n');
            if(text.Length>64*1024*1024)throw new InvalidDataException("Translation table too large for review.");
        }
        var output=text.ToString();
        if(Utf8.GetByteCount(output)>64*1024*1024)throw new InvalidDataException("Translation table too large for review.");
        return Utf8.GetBytes(output);
    }

    private static string QuoteExact(string value)
    {
        var literal=Quote(value);
        if(!value.Contains("  ",StringComparison.Ordinal) && !value.Contains('\t'))return literal;
        var result=new StringBuilder(literal.Length);
        for(int i=0;i<literal.Length;i++)
        {
            if(literal[i]=='\\' && i+1<literal.Length)
            {
                if(literal[++i]=='t')result.Append("\\u0009");
                else result.Append('\\').Append(literal[i]);
            }
            else if(literal[i]==' ' && i>0 && literal[i-1]==' ')result.Append("\\u0020");
            else result.Append(literal[i]);
        }
        return result.ToString();
    }

    private Parsed Parse(byte[] bytes)
    {
        var text = Utf8.GetString(bytes);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var standalone = lines.Length > 0 && lines[0].TrimStart('\uFEFF') is StandaloneHeader or "# EN-CN Live Translator standalone native strings v1";
        if (lines.Length == 0 || (!standalone && lines[0].TrimStart('\uFEFF') is not (Header or "# EN-CN Live Translator native strings v1")))
            throw SyntaxError(1);
        var records = new List<Entry>();
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        var fallbacks = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenKeys = new HashSet<(string, bool)>();
        long revision = 0;
        bool sawRevision = false, sawPair = false, inStrings = false;
        string? old = null;
        for (var index = 1; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.StartsWith(PairPrefix, StringComparison.Ordinal))
            {
                if (sawPair || inStrings || line != PairPrefix + SourceLanguage + " -> " + TargetLanguage)
                    throw SyntaxError(index + 1);
                sawPair = true;
                continue;
            }
            if (line.StartsWith(EntryPrefix, StringComparison.Ordinal))
            {
                if (standalone || inStrings || line.Length > 8 * 1024 * 1024) throw SyntaxError(index + 1);
                try
                {
                    var entry = JsonSerializer.Deserialize<Entry>(Convert.FromBase64String(line[EntryPrefix.Length..]), JsonOptions);
                    if (entry is null || entry.Key is null || entry.Translation is null || !OwnsKey(entry.Key)
                        || !Enum.IsDefined(entry.Quality) || !seenKeys.Add((entry.Key, entry.SharedUi)))
                        throw SyntaxError(index + 1);
                    records.Add(entry);
                }
                catch (Exception error) when (error is JsonException or FormatException)
                { throw SyntaxError(index + 1); }
                continue;
            }
            if (line.StartsWith(FallbackPrefix, StringComparison.Ordinal))
            {
                if (inStrings || line.Length > 8 * 1024 * 1024) throw SyntaxError(index + 1);
                try
                {
                    var fallback = JsonSerializer.Deserialize<SourceFallback>(Convert.FromBase64String(line[FallbackPrefix.Length..]), JsonOptions);
                    if (fallback is null || string.IsNullOrEmpty(fallback.Source) || fallback.Translation is null
                        || !fallbacks.TryAdd(fallback.Source, fallback.Translation)) throw SyntaxError(index + 1);
                }
                catch (Exception error) when (error is JsonException or FormatException) { throw SyntaxError(index + 1); }
                continue;
            }
            if (line.StartsWith(RevisionPrefix, StringComparison.Ordinal))
            {
                if (sawRevision || inStrings || !long.TryParse(line[RevisionPrefix.Length..], NumberStyles.None,
                        CultureInfo.InvariantCulture, out revision)) throw SyntaxError(index + 1);
                sawRevision = true;
                continue;
            }
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')) continue;
            if (line == $"translate {LanguageName} strings:" && !inStrings)
            { inStrings = true; continue; }
            if (!inStrings || !line.StartsWith("    ", StringComparison.Ordinal)) throw SyntaxError(index + 1);
            var statement = line.Trim();
            if (statement.StartsWith("old ", StringComparison.Ordinal) && old is null)
                old = ReadString(statement[4..], index + 1);
            else if (statement.StartsWith("new ", StringComparison.Ordinal) && old is not null)
            {
                if (!strings.TryAdd(old, ReadString(statement[4..], index + 1))) throw SyntaxError(index + 1);
                old = null;
            }
            else throw SyntaxError(index + 1);
        }
        if (old is not null || !sawPair || (!standalone && !sawRevision) || (inStrings && strings.Count == 0)) throw SyntaxError(lines.Length);

        var originalSelections = SelectStrings(records, out _, out _).ToDictionary(item => item.Source, StringComparer.Ordinal);
        foreach (var selection in originalSelections.Values)
        {
            if (!strings.ContainsKey(selection.Source))
                records.RemoveAll(entry => CanExportContext(entry) && GetSource(entry) == selection.Source);
        }
        foreach (var pair in strings)
        {
            // An inherited English fallback is displayable source, not a completed
            // Chinese translation. Manual changes still become explicit curated entries.
            if (fallbacks.TryGetValue(pair.Key, out var inherited) && inherited == pair.Value) continue;
            if (originalSelections.TryGetValue(pair.Key, out var previous))
            {
                if (pair.Value == previous.Translation) continue;
                var winners = previous.Winners.ToHashSet();
                for (var index = 0; index < records.Count; index++)
                    if (winners.Contains(records[index]))
                        records[index] = records[index] with { Translation = pair.Value, Quality = TranslationResultQuality.Curated };
            }
            else
            {
                var matching = records.Where(entry => CanExportContext(entry) && GetSource(entry) == pair.Key).ToArray();
                if (matching.Length > 0)
                {
                    // Adding an explicit old/new pair resolves a previously reported conflict.
                    for (var index = 0; index < records.Count; index++)
                        if (CanExportContext(records[index]) && GetSource(records[index]) == pair.Key)
                            records[index] = records[index] with { Translation = pair.Value, Quality = TranslationResultQuality.Curated };
                }
                else
                {
                    var knownUi = CommonGameUiTranslations.Supports(SourceLanguage, TargetLanguage)
                        && CommonGameUiTranslations.TryResolve(pair.Key, out _, out _, out _, out _);
                    records.Add(new Entry(TranslationCache.Key(SourceLanguage, TargetLanguage,
                        knownUi ? TranslationCache.NativeUiCacheKind : "dialogue", pair.Key),
                        pair.Value, TranslationResultQuality.Curated, SharedUi: knownUi));
                }
            }
        }
        var resultEntries = new Dictionary<string, string>(StringComparer.Ordinal);
        var qualities = new Dictionary<string, TranslationResultQuality>(StringComparer.Ordinal);
        var shared = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in records)
        {
            if (entry.SharedUi) shared.Add(entry.Key, entry.Translation);
            else { resultEntries.Add(entry.Key, entry.Translation); qualities.Add(entry.Key, entry.Quality); }
        }
        return new Parsed(new(resultEntries, qualities, shared, revision), records, strings);
    }

    private string Render(List<Entry> records, long revision, bool includeMetadata,
        SortedDictionary<string, string>? screenChoices = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine(includeMetadata ? Header : StandaloneHeader);
        builder.Append(PairPrefix).Append(SourceLanguage).Append(" -> ").Append(TargetLanguage).Append('\n');
        if (includeMetadata)
        {
            builder.Append(RevisionPrefix).Append(revision.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (var entry in records.OrderBy(entry => entry.Key, StringComparer.Ordinal).ThenBy(entry => entry.SharedUi))
            {
                var encoded = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(entry, JsonOptions));
                if (encoded.Length + EntryPrefix.Length > 8 * 1024 * 1024)
                    throw new InvalidDataException("单条原生译文超出安全大小限制。");
                builder.Append(EntryPrefix).Append(encoded).Append('\n');
            }
        }
        var selections = SelectStrings(records, out _, out _, screenChoices);
        var rendered = selections.ToDictionary(item => item.Source, item => item.Translation, StringComparer.Ordinal);
        var inherited = new Dictionary<string, string>(StringComparer.Ordinal);
        if (ResolveSourceLayer() is { } layer)
        {
            foreach (var item in layer.Strings)
            {
                if (rendered.ContainsKey(item.Original)) continue;
                var value = rendered.TryGetValue(item.Translation, out var translated) ? translated : item.Translation;
                if (item.Original == value) continue;
                if (inherited.TryGetValue(item.Original, out var previous) && previous != value)
                    throw new InvalidDataException("来源语言包含有歧义的字符串回退，未覆盖译文。");
                inherited[item.Original] = value;
            }
        }
        foreach (var pair in inherited.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var marker = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new SourceFallback(pair.Key, pair.Value), JsonOptions));
            if (marker.Length + FallbackPrefix.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("单条来源语言回退超出安全大小限制。");
            builder.Append(FallbackPrefix).Append(marker).Append('\n');
            rendered.Add(pair.Key, pair.Value);
        }
        if (rendered.Count > 0)
        {
            builder.Append('\n').Append("translate ").Append(LanguageName).Append(" strings:\n");
            foreach (var pair in rendered.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                builder.Append("\n    old ").Append(Quote(pair.Key))
                    .Append("\n    new ").Append(Quote(pair.Value)).Append('\n');
        }
        return builder.ToString();
    }

    private string? RenderScreenChoices(SortedDictionary<string, string> choices)
    {
        if (choices.Count == 0) return null;
        var script = new StringBuilder("init 916 python in _lt_native_languages:\n    _tl_screen_choices[")
            .Append(Quote(LanguageName)).Append("] = {\n");
        foreach (var (source, translation) in choices)
            script.Append("        ").Append(Quote(source)).Append(": ").Append(Quote(translation)).Append(",\n");
        return script.Append("    }\n").ToString();
    }

    // Only a verified UI substitution can use this disambiguation. A conflict
    // still has no global old/new pair, even if a screen can resolve it.
    private static string? ScreenChoice(string source, Entry[] winners)
    {
        string? ui = null, layer = null;
        bool dialogue = false;
        foreach (var winner in winners)
        {
            var parts = winner.Key.Split('\u001e');
            if (winner.SharedUi || parts[2] is not ("ui" or "dialogue")) return null;
            var language = "";
            if (parts.Length == 5 && parts[3].StartsWith(RenPyNativeLanguageContext.Prefix, StringComparison.Ordinal)
                && !RenPyNativeLanguageContext.TryRead(parts[3], out language, out _)) return null;
            layer ??= language;
            if (language != layer) return null;
            if (parts[2] == "dialogue") dialogue = true;
            else if (ui is null) ui = winner.Translation;
            else if (ui != winner.Translation) return null;
        }
        return dialogue && ui != null && source.Trim() != ui.Trim() ? ui : null;
    }

    private List<Selection> SelectStrings(List<Entry> records, out int conflicts, out int skipped,
        SortedDictionary<string, string>? screenChoices = null)
    {
        conflicts = 0;
        skipped = records.Count(entry => !CanRender(entry));
        var selected = new List<Selection>();
        foreach (var group in records.Where(CanRender).GroupBy(entry => GetSource(entry)!, StringComparer.Ordinal))
        {
            // Shared menu vocabulary must never displace a game-specific contextual choice.
            var candidates = group.Any(entry => !entry.SharedUi) ? group.Where(entry => !entry.SharedUi).ToArray() : group.ToArray();
            var highestQuality = candidates.Max(entry => entry.Quality);
            var winners = candidates.Where(entry => entry.Quality == highestQuality).ToArray();
            var translations = winners.Select(entry => entry.Translation).Distinct(StringComparer.Ordinal).ToArray();
            if (translations.Length != 1)
            {
                conflicts++;
                if (screenChoices != null && ScreenChoice(group.Key, winners) is { } choice)
                    screenChoices.Add(group.Key, choice);
                continue;
            }
            selected.Add(new(group.Key, translations[0], winners));
        }
        return selected.OrderBy(item => item.Source, StringComparer.Ordinal).ToList();
    }

    private RenPyNativeSaveDiagnostics Describe(List<Entry> entries)
    {
        var selected = SelectStrings(entries, out var conflicts, out var skipped);
        return new(entries.Count, selected.Count, conflicts, skipped);
    }

    private bool CanRender(Entry entry) => CanExportContext(entry) && entry.Quality >= TranslationResultQuality.MachineDraft
        && (!entry.SharedUi || entry.Key.Split('\u001e')[2] == TranslationCache.NativeUiCacheKind)
        && GetSource(entry) is { Length: > 0 } source
        && !DiagnosticTextPolicy.IsRenPyParseReport(source)
        && !string.IsNullOrWhiteSpace(entry.Translation)
        && RenPyTextProtector.HasSameRenPyControls(source, entry.Translation,
            checkTemplateTags: entry.Quality == TranslationResultQuality.MachineDraft)
        && !source.Any(character => char.IsControl(character) && character is not '\n' and not '\t')
        && !entry.Translation.Any(character => char.IsControl(character) && character is not '\n' and not '\t');

    private bool CanExportContext(Entry entry)
    {
        var parts = entry.Key.Split('\u001e');
        if (parts.Length != 5 || !parts[3].StartsWith(RenPyNativeLanguageContext.Prefix, StringComparison.Ordinal)) return true;
        // Native old/new tables are global within this generated language. Keep
        // foreign layer entries as contextual metadata, never as base strings.
        return RenPyNativeLanguageContext.TryRead(parts[3], out var language, out _)
            && (language.Length == 0 || language == LanguageName || language == ResolveSourceLayer()?.LanguageName);
    }

    private static string? GetSource(Entry entry)
    {
        var parts = entry.Key.Split('\u001e');
        return parts.Length is 4 or 5 ? parts[^1] : null;
    }

    private static string Quote(string text)
    {
        // Keep the existing bounded JSON literal subset and its safe reader,
        // including compatibility with previously generated surrogate escapes.
        // Python does not combine JSON's two \u escapes into one astral scalar:
        // write the actual UTF-8 scalar instead. Walk escapes so a literal
        // backslash followed by "uD83D" is never mistaken for an escaped glyph.
        var literal = JsonSerializer.Serialize(text, JsonOptions);
        var result = new StringBuilder(literal.Length);
        for (var index = 0; index < literal.Length; index++)
        {
            if (literal[index] != '\\' || index + 1 >= literal.Length)
            {
                result.Append(literal[index]);
                continue;
            }
            if (literal[index + 1] == 'u' && index + 12 <= literal.Length
                && literal[index + 6] == '\\' && literal[index + 7] == 'u'
                && ushort.TryParse(literal.AsSpan(index + 2, 4), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var high) && char.IsHighSurrogate((char)high)
                && ushort.TryParse(literal.AsSpan(index + 8, 4), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var low) && char.IsLowSurrogate((char)low))
            {
                result.Append((char)high).Append((char)low);
                index += 11;
            }
            else
            {
                result.Append(literal[index]).Append(literal[index + 1]);
                index++;
            }
        }
        return result.ToString();
    }

    internal static string ReadString(string literal, int line)
    {
        if (!literal.StartsWith('"') || !literal.EndsWith('"')) throw SyntaxError(line);
        try { return JsonSerializer.Deserialize<string>(literal) ?? throw SyntaxError(line); }
        catch (JsonException) { throw SyntaxError(line); }
    }

    private byte[]? ReadOwnedSource(bool allowWriterOnly = false)
    {
        ValidateOwnership(allowWriterOnly);
        if (!File.Exists(_sourcePath))
        {
            if (File.Exists(_manifestPath)) throw new InvalidDataException("原生语言包的译文文件缺失，已停止读取以保护已有译文。");
            return null;
        }
        if (new FileInfo(_sourcePath).Length > MaximumSourceBytes) throw new InvalidDataException("原生译文文件超出安全大小限制。");
        return File.ReadAllBytes(_sourcePath);
    }

    private void ValidateOwnership(bool allowWriterOnly = false)
    {
        ValidatePaths();
        if (!Directory.Exists(ManagedDirectory)) return;
        var children = Directory.GetFileSystemEntries(ManagedDirectory);
        if (!File.Exists(_manifestPath))
        {
            if (children.Any(path => Path.GetFileName(path) is not (FileName or "strings.rpyc" or ".writer.lock")
                || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0))
                throw new IOException("目标语言包目录包含非本软件管理的文件，已停止操作以避免覆盖。");
            if (File.Exists(_sourcePath))
            {
                if (new FileInfo(_sourcePath).Length > MaximumSourceBytes) throw new InvalidDataException("原生译文文件超出安全大小限制。");
                // Recover an interrupted first commit or a clean package made
                // by our exporter. A header alone never permits Python code:
                // the complete bounded source and language pair are validated.
                _ = Parse(File.ReadAllBytes(_sourcePath));
            }
            else if (children.Any(path => Path.GetFileName(path) != ".writer.lock"))
                throw new IOException("目标语言包缺少可确认来源的译文文件，已停止操作。");
            return;
        }
        Manifest? manifest;
        try
        {
            if (new FileInfo(_manifestPath).Length > 16 * 1024) throw new JsonException();
            manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(_manifestPath, Utf8), JsonOptions);
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        { throw new InvalidDataException("原生语言包管理信息无效，已停止操作以保护已有文件。"); }
        if (manifest is null || manifest.SchemaVersion != 1 || manifest.Owner != Owner
            || manifest.SourceLanguage != SourceLanguage || manifest.TargetLanguage != TargetLanguage || manifest.LanguageName != LanguageName)
            throw new InvalidDataException("目标语言包不属于当前语言对或不受当前版本支持。");
        foreach (var path in children)
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0
                || Path.GetFileName(path) is not (FileName or "strings.rpyc" or "manifest.json" or ".writer.lock"))
                throw new IOException("目标语言包目录包含非本软件管理的文件，已停止操作以避免覆盖。");
        }
    }

    private void ValidatePaths()
    {
        foreach (var path in new[] { GameDirectory, Path.Combine(GameDirectory, "tl"), Path.GetDirectoryName(ManagedDirectory)!, ManagedDirectory,
                     _sourcePath, _manifestPath, Path.Combine(ManagedDirectory, ".writer.lock") })
            if ((Directory.Exists(path) || File.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("原生语言包路径不能经过符号链接或重解析点。");
    }

    private async Task<FileStream> AcquireWriterAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidatePaths();
            try { return new FileStream(Path.Combine(ManagedDirectory, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 50) { await Task.Delay(100, cancellationToken).ConfigureAwait(false); }
        }
    }

    private static async Task WriteAtomicallyAsync(string path, byte[] contents, CancellationToken cancellationToken)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, contents, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static InvalidDataException SyntaxError(int line) => new($"原生译文文件第 {line} 行格式无效；请修复后重试，现有译文不会被覆盖。");
    private static void ValidateLanguageCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 40 || code.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
            throw new ArgumentException("语言代码格式无效。", nameof(code));
    }

    internal static string StandardLanguageName(string language) => language.ToLowerInvariant() switch
    {
        "zh" or "zh-cn" or "zh-hans" => "schinese",
        "zh-tw" or "zh-hk" or "zh-hant" => "tchinese",
        "en" => "english", "ja" => "japanese", "ko" => "korean", "ru" => "russian",
        "de" => "german", "fr" => "french", "es" => "spanish", "it" => "italian", "pt" => "portuguese",
        _ => language.Replace('-', '_').ToLowerInvariant(),
    };

    private static string PairLanguageName(string gameDirectory, string source, string target)
    {
        var name = "live_translator_" + StandardLanguageName(target);
        var suffix = "_from_" + source.Replace('-', '_').ToLowerInvariant();
        if (source != "en") return name + suffix;
        // Keep the established English package and all of its cached translations.
        // A legacy package owned by another pair must remain intact when the
        // player selects English again; use a separate native language instead.
        var manifest = Path.Combine(gameDirectory, "tl", name, "live_translator", "manifest.json");
        foreach (var path in new[] { gameDirectory, Path.Combine(gameDirectory, "tl"),
                     Path.Combine(gameDirectory, "tl", name), Path.GetDirectoryName(manifest)!, manifest })
            if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("原生语言包路径不能经过符号链接或重解析点。");
        if (File.Exists(manifest) && new FileInfo(manifest).Length <= 4096)
        {
            try
            {
                var prior = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(manifest), JsonOptions);
                if (prior is { SchemaVersion: 1, Owner: Owner } && prior.LanguageName == name
                    && (prior.SourceLanguage != source || prior.TargetLanguage != target))
                    return name + suffix;
            }
            catch (JsonException) { /* Existing ownership validation reports an invalid manifest. */ }
        }
        return name;
    }
}
