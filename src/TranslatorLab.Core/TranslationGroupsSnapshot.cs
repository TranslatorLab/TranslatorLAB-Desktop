namespace TranslatorLab.App;

// The only data exposed to the dashboard are counts and one-based indices.
// Cached is the subset of Completed already satisfied at discovery. Generated
// is a provisional worker watermark, never a publication or a success signal.
internal sealed record TranslationGroupCount(int Total, int Completed, int Cached, int Failed)
{
    public int Pending => Math.Max(0, Total - Completed - Failed);
}

internal sealed record TranslationChapterActivity(int Chapter, int TotalLines, int CompletedLines,
    int GeneratedLines, bool IsFocused);

internal sealed record TranslationGroupsSnapshot(TranslationGroupCount Names, TranslationGroupCount Interface,
    TranslationGroupCount Other, TranslationGroupCount StoryLines, TranslationGroupCount Chapters,
    IReadOnlyList<TranslationChapterActivity> ActiveChapters, IReadOnlyList<TranslationChapterActivity> RecentChapters,
    bool IsCatalogInitialized)
{
    internal TranslationGroupCount Choices { get; init; } = new(0,0,0,0);
    private static readonly TranslationGroupCount Zero = new(0,0,0,0);
    internal static TranslationGroupsSnapshot Empty { get; } = new(Zero,Zero,Zero,Zero,Zero,[],[],false);
}

internal static class CatalogChoice
{
    internal static bool Verbatim(CatalogEntry entry) =>
        entry.Kind=="menu" && !IsRpgMakerChoice(entry.Context) && IsChoice(entry)
        && RenPyTextProtector.DisplayControlOnly(entry.Text);

    internal static bool IsRpgMakerChoice(string? location) =>
        location is "event:show-choices" or "event:script-choices"
        || location != null && location.StartsWith("rpgm:", StringComparison.Ordinal)
            && (location.Contains(":choice/", StringComparison.Ordinal)
                || location.StartsWith("rpgm:runtime:menu:", StringComparison.Ordinal)
                || location.StartsWith("rpgm:pluginjs:", StringComparison.Ordinal));

    internal static bool IsChoice(CatalogEntry entry) => entry.Kind == "menu" &&
        (IsRpgMakerChoice(entry.Context) || entry.ChoiceMenu > 0 || entry.Context?.StartsWith("screen-choice:", StringComparison.Ordinal)==true
            || entry.StoryChapter > 0 && entry.Context?.StartsWith("screen:",StringComparison.Ordinal)!=true);
}

// Both the project pass and the dashboard must use the same admission rule.
// Typed rows have independent cache identities. Unstructured pickle fallbacks
// and aliases retain the original first-occurrence policy.
internal sealed class CatalogAdmission(bool renPySyntax = false, bool rpgMakerSyntax = false, int capacity = 0)
{
    private readonly HashSet<(string Kind,string Text)> _seen = new(capacity);
    private readonly HashSet<string> _originals = new(capacity, StringComparer.Ordinal);

    internal bool Admit(CatalogEntry entry, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        // RPG Maker asks for a separate description even when a short
        // help text happens to equal the displayed item or actor name.
        if (!_originals.Add(text) && (entry.Kind is not ("dialogue" or "menu" or "ui" or "name")
                && !(rpgMakerSyntax && entry.Kind == "description")
            || entry.StoryChapter <= 0 && entry.Source?.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase) == true
                && entry.Node?.StartsWith("pickle@0x", StringComparison.Ordinal) == true
                && !entry.Node.Contains("/marked:", StringComparison.Ordinal))) return false;
        if (!_seen.Add((entry.Kind, text))) return false;
        // A bare Ren'Py value (even inside styles) has no words for the
        // model. Its rendered value remains eligible at runtime. Do not
        // create an identity translation or suppress malformed input.
        return !renPySyntax || entry.Kind is not ("ui" or "menu")
            || !RenPyTextProtector.DisplayControlOnly(text);
    }
}

internal sealed partial class TranslationCoordinator
{
    internal TranslationGroupsSnapshot TranslationGroups => _progress.Groups(NativeIdentityContext("dialogue"));

    internal void IndexTranslationGroups(IReadOnlyList<CatalogEntry> entries, CatalogSourceBatchIndex index,
        CancellationToken token)
    {
        var layer = NativeIdentityContext("dialogue");
        if (_progress.HasGroupCatalog(layer)) return;
        var admitted = new CatalogAdmission(_cache.UsesRenPySyntax, _cache.UsesRpgMakerTextSyntax,
            CatalogCachePlan.Current.Capacity(entries.Count, 512));
        var contexts = new Dictionary<string,string>(StringComparer.Ordinal);
        var hint = NativeSourceLanguageHint;
        // The source index strips Context, and a database item and an actor
        // can share the same name key. Prefer the actual speaker in that case.
        var speakers = new HashSet<string>(StringComparer.Ordinal);
        var choices = new HashSet<string>(StringComparer.Ordinal);
        var buttons = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (CatalogSpeaker.IsSpeaker(entry)) speakers.Add(TextIdentity.Canonicalize(entry.Text));
            if (CatalogChoice.IsChoice(entry)) choices.Add(TextIdentity.Canonicalize(entry.Text));
            else if (_cache.UsesRenPySyntax && entry.Kind == "menu"
                && (entry.Context?.StartsWith("screen:",StringComparison.Ordinal)==true
                    || entry.Context=="compiled-ast" && entry.StoryChapter < 0)
                && !RenPyTextProtector.DisplayControlOnly(entry.Text))
                buttons.Add(TextIdentity.Canonicalize(entry.Text));
        }
        if (_cache.UsesRenPySyntax)
        {
            buttons.ExceptWith(choices);
            if (_cache.IndexInterfaceMenus(_settings.SourceLanguage,_settings.TargetLanguage,layer,buttons))
                ScheduleCacheSave();
        }
        // Reuse the already ordered static index. Register once before a live
        // launch, even if no whole-project pass will ever be requested.
        foreach (var entry in index.Sources.OrderBy(s => s.Source, StringComparer.OrdinalIgnoreCase)
                     .SelectMany(s => s.Entries).Concat(entries))
        {
            token.ThrowIfCancellationRequested();
            var text = TextIdentity.Canonicalize(entry.Text);
            if (!admitted.Admit(entry,text)) continue;
            if (!contexts.TryGetValue(entry.Kind, out var context))
                contexts[entry.Kind] = context = AdapterCatalog != null ? NativeIdentityContext(entry.Kind) : layer;
            _progress.RegisterGroupRow(entry.Kind, context, text,
                NativeTextPolicy.IsAlreadyChinese(text, _settings.TargetLanguage, _settings.SourceLanguage, hint),
                speaker:entry.Kind != "name" || speakers.Contains(text),
                choice:entry.Kind == "menu" && choices.Contains(text));
        }
        _progress.RegisterChapterRows(layer, _chapters, token);
    }

    // A native-language change may leave us on a runtime-only layer. Keep
    // showing the identities actually observed there. Do not assume the static
    // chapters are valid unless the scheduler really submits work from them.
    private void EnsureGroupChapters(string layer, CancellationToken token)
    {
        if (_progress.HasChapterIndex(layer)) return;
        var hint = NativeSourceLanguageHint;
        foreach (var entry in _chapters.SelectMany(chapter => chapter).Concat(_speakerLabels.Values))
        {
            token.ThrowIfCancellationRequested();
            var text = TextIdentity.Canonicalize(entry.Text);
            _progress.RegisterGroupRow(entry.Kind, layer, text,
                CatalogChoice.Verbatim(entry) || NativeTextPolicy.IsAlreadyChinese(text, _settings.TargetLanguage, _settings.SourceLanguage, hint));
        }
        _progress.RegisterChapterRows(layer, _chapters, token, wholeCatalog:false);
    }

    internal void MarkUnresolvedGroupRow(CatalogEntry entry, string layer) =>
        _progress.MarkUnresolved(TranslationCache.Key(_settings.SourceLanguage, _settings.TargetLanguage,
            entry.Kind, layer, entry.Text));
}
