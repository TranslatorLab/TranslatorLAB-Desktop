namespace TranslatorLab.App;

// Reuse the existing progress tracker's cache identities and publication
// sequence. Snapshot cost depends on the current slots and five recent items,
// never on the size of the catalog, the cache or a chapter.
internal sealed partial class TranslationProgressTracker
{
    private readonly bool _requiresRefined;
    private readonly Dictionary<string, GroupState> _layers = new(StringComparer.Ordinal);
    private bool _catalogScanned;

    private sealed class Counts
    {
        internal int Total, Completed, Cached, Failed;
        internal long RetainedBytes;
        internal List<Entry>? Members;
        internal Chapter[]? Failures;
        internal TranslationGroupCount Snapshot => new(Total, Completed, Cached, Failed);
    }

    private sealed class GroupState
    {
        internal readonly Counts Names = new(), Interface = new(), Choices = new(), Other = new(), Story = new(), Chapters = new();
        internal readonly HashSet<Chapter> Active = [];
        internal readonly List<Chapter> Recent = new(5);
        internal readonly List<Entry> Rows = [];
        internal TranslationGroupDetails? Reader;
        internal Chapter[] Index = [];
        internal int Linked, Focus = -1;
        internal bool Indexed, Initialized;

        internal TranslationGroupsSnapshot Snapshot(bool scanned) => new(Names.Snapshot, Interface.Snapshot, Other.Snapshot,
            Story.Snapshot, Chapters.Snapshot,
            Active.Select(chapter => chapter.Snapshot(Focus)).ToArray(),
            Recent.Select(chapter => chapter.Snapshot(-1)).ToArray(), scanned) { Choices = this.Choices.Snapshot };
    }

    // One entry can occur several times inside one or more chapters. The
    // line counters are unique identities; the chapter counts are occurrences.
    private sealed partial class Entry
    {
        internal Counts? Group;
        internal bool GroupDone, GroupCached, GroupFailed, Permanent;
        internal bool Native;
        internal string Kind = "", Source = "", Translation = "", Context = "";
        internal bool Corrected;
        internal int ActiveOccurrences;
        internal long Bytes => 240L + 2L*(Source.Length + Translation.Length + Context.Length);

        internal void SetTranslation(string? value)
        {
            value ??= "";
            if (Group != null) Group.RetainedBytes += 2L*(value.Length-Translation.Length);
            Translation = value;
        }
        internal Chapter? FirstChapter;
        internal List<Chapter>? OtherOccurrences;

        internal void SetFailed(bool failed)
        {
            if (Group == null || GroupDone || GroupFailed == failed) return;
            GroupFailed = failed;
            Group.Failed += failed ? 1 : -1;
        }
    }

    private sealed class Chapter(int number, int size, Counts totals, TranslationChapterIdentity identity)
    {
        internal readonly int Number = number;
        internal readonly TranslationChapterIdentity Identity = identity;
        internal bool Retry;
        internal List<Entry>? RetryingRows;
        internal readonly Entry[] Rows = new Entry[size];
        internal int Generated;
        private int _completed, _cached;
        private bool _failed;
        internal bool Complete => _completed == size;
        internal bool Cached => _cached == size;
        internal bool Failed => _failed;

        internal void Adjust(int delta, bool cached)
        {
            if (Complete) totals.Completed--;
            if (_cached == size) totals.Cached--;
            _completed += delta;
            if (cached) _cached += delta;
            if (Complete)
            {
                totals.Completed++;
                SetFailed(false);
            }
            if (_cached == size) totals.Cached++;
        }

        internal void SetFailed(bool failed)
        {
            if (_failed == failed) return;
            _failed = failed;
            totals.Failed += failed ? 1 : -1;
            totals.Failures = null;
        }

        internal TranslationChapterActivity Snapshot(int focus) => new(Number+1, size, _completed,
            Math.Max(_completed, Generated), focus == Number);
    }

    private static string Layer(string context)
    {
        if (!context.StartsWith(RenPyNativeLanguageContext.Prefix, StringComparison.Ordinal)) return "";
        // The empty native source language is still a scoped key. Keep it
        // distinct from ordinary unscoped cache identities.
        if (context.EndsWith(':')) return context;
        return RenPyNativeLanguageContext.TryRead(context, out var language, out _)
            ? RenPyNativeLanguageContext.Scope(language, "") : "";
    }

    private GroupState State(string context)
    {
        var key = Layer(context);
        if (!_layers.TryGetValue(key, out var state)) _layers[key] = state = new();
        return state;
    }

    internal TranslationGroupsSnapshot Groups(string layer)
    {
        lock (_gate)
            return _layers.TryGetValue(Layer(layer), out var state)
                ? state.Snapshot(_catalogScanned)
                : TranslationGroupsSnapshot.Empty with { IsCatalogInitialized = _catalogScanned };
    }

    internal bool HasGroupCatalog(string layer)
    {
        lock (_gate) return State(layer).Initialized;
    }

    internal bool HasChapterIndex(string layer)
    {
        lock (_gate) return State(layer).Indexed;
    }

    internal void RegisterGroupRow(string kind, string context, string text, bool native, bool speaker = true, bool choice = false)
    {
        if (kind=="ui" && _cache.IsInterfaceMenuAlias(_sourceLanguage,_targetLanguage,context,text,out var layer))
            (kind,context)=("menu",layer);
        var key = TranslationCache.Key(_sourceLanguage, _targetLanguage, kind, context, text);
        var initial = InitialText(key);
        lock (_gate)
        {
            if (_disposed) return;
            var entry = GetOrAdd(key);
            if (entry.MutationVersion == _observation.MutationVersion && !entry.Curated)
                entry.SetTranslation(initial);
            RegisterRow(entry, kind, context, text, native, catalog:true, speaker:speaker, choice:choice);
        }
    }

    private void RegisterRow(Entry entry, string kind, string context, string text, bool permanent,
        bool catalog = false, bool speaker = true, bool choice = false)
    {
        entry.Permanent |= permanent;
        entry.Native |= catalog && permanent;
        if (entry.Group == null)
        {
            var state = State(context);
            entry.Kind = kind;
            entry.Context = TranslationCache.IdentityContext(kind,context);
            entry.Source = text;
            state.Rows.Add(entry);
            entry.Group = kind switch
            {
                "name" when speaker => state.Names,
                "menu" when choice || _cache.UsesRpgMakerTextSyntax
                    && CatalogChoice.IsRpgMakerChoice(context) => state.Choices,
                "ui" or "menu" => state.Interface,
                "dialogue" => state.Story,
                _ => state.Other,
            };
            entry.Group.Total++;
            entry.Group.Members?.Add(entry);
            entry.Group.RetainedBytes += entry.Bytes;
            entry.GroupCached = entry.Permanent || (catalog || entry.MutationVersion == _observation.MutationVersion)
                && (_requiresRefined ? entry.Refined : entry.Displayable);
        }
        else if (entry.Permanent && !entry.GroupCached)
        {
            entry.GroupCached = true;
            if (entry.GroupDone) entry.Group.Cached++;
        }
        UpdateGroupRow(entry);
    }

    private void UpdateGroupRow(Entry entry) => UpdateGroupRow(entry,_requiresRefined);

    private static void UpdateGroupRow(Entry entry,bool requiresRefined)
    {
        if (entry.Group is not { } group) return;
        var done = entry.Permanent || (requiresRefined ? entry.Refined : entry.Displayable);
        if (entry.GroupDone == done) return;
        entry.SetFailed(false);
        entry.GroupDone = done;
        var delta = done ? 1 : -1;
        group.Completed += delta;
        if (entry.GroupCached) group.Cached += delta;
        entry.FirstChapter?.Adjust(delta, entry.GroupCached);
        if (entry.OtherOccurrences != null)
            foreach (var chapter in entry.OtherOccurrences) chapter.Adjust(delta, entry.GroupCached);
        if (!done) entry.GroupCached = false;
    }

    internal void RegisterChapterRows(string layer, IReadOnlyList<IReadOnlyList<CatalogEntry>> chapters,
        CancellationToken token, bool wholeCatalog = true)
    {
        lock (_gate)
        {
            var state = State(layer);
            if (_disposed || state.Initialized) return;
            if (state.Index.Length == 0) state.Index = new Chapter[chapters.Count];
            state.Chapters.Total = chapters.Count;
            // Resume at the next whole chapter if registration was cancelled.
            for (int i = state.Linked; i < chapters.Count; ++i)
            {
                token.ThrowIfCancellationRequested();
                var rows = chapters[i];
                var chapter = state.Index[i] = new Chapter(i, rows.Count, state.Chapters, Identity(layer,i,rows));
                state.Chapters.RetainedBytes += 384L + rows.Count*16L;
                state.Chapters.Failures = null;
                for (int line = 0; line < rows.Count; ++line)
                {
                    var row = rows[line];
                    var key = TranslationCache.Key(_sourceLanguage, _targetLanguage, row.Kind, layer, row.Text);
                    var entry = chapter.Rows[line] = GetOrAdd(key);
                    if (entry.Group == null) RegisterRow(entry, row.Kind, layer, row.Text,
                        CatalogChoice.Verbatim(row), catalog:true);
                    // A choice counts once in its own group and still advances
                    // every chapter occurrence. Never count it as a UI button.
                    var destination = row.Kind == "menu" ? state.Choices : state.Story;
                    if (entry.Group is { } prior && prior != destination)
                    {
                        prior.Total--;
                        destination.Total++;
                        prior.Members = destination.Members = null;
                        prior.RetainedBytes -= entry.Bytes;
                        destination.RetainedBytes += entry.Bytes;
                        if (entry.GroupDone) { prior.Completed--; destination.Completed++; }
                        if (entry.GroupDone && entry.GroupCached) { prior.Cached--; destination.Cached++; }
                        if (entry.GroupFailed) { prior.Failed--; destination.Failed++; }
                        entry.Group = destination;
                    }
                    if (entry.FirstChapter == null) entry.FirstChapter = chapter;
                    else (entry.OtherOccurrences ??= []).Add(chapter);
                    if (entry.GroupDone) chapter.Adjust(1, entry.GroupCached);
                }
                state.Linked++;
            }
            state.Indexed = true;
            state.Initialized = wholeCatalog;
            _catalogScanned = true;
        }
    }

    internal void MarkUnresolved(string key)
    {
        lock (_gate)
            if (!_disposed && _entries.TryGetValue(key, out var entry)) entry.SetFailed(true);
    }

    private Chapter? Find(GroupState state, int number) =>
        !_disposed && state.Indexed && (uint)number < (uint)state.Index.Length ? state.Index[number] : null;

    internal void BeginChapter(string layer, int number, bool focused = false)
    {
        lock (_gate)
        {
            var state = State(layer);
            if (Find(state, number) is not { } chapter || !state.Active.Add(chapter)) return;
            state.Recent.Remove(chapter);
            chapter.Generated = 0;
            chapter.Retry = chapter.Failed;
            chapter.SetFailed(false);
            foreach (var entry in chapter.Rows)
            {
                entry.ActiveOccurrences++;
                if (entry.GroupFailed) (chapter.RetryingRows ??= []).Add(entry);
                entry.SetFailed(false);
            }
            if (focused) state.Focus = number;
        }
    }

    internal void FocusChapter(string layer, int number)
    {
        lock (_gate) State(layer).Focus = number;
    }

    internal void ChapterWatermark(string layer, int number, int done)
    {
        lock (_gate)
        {
            var state = State(layer);
            if (Find(state, number) is { } chapter && state.Active.Contains(chapter)
                && done > chapter.Generated && done <= chapter.Rows.Length)
                chapter.Generated = done;
        }
    }

    // Cancellation withdraws the provisional watermark, never counts as a
    // rejection. A subsequent publication can satisfy a failed duplicate.
    internal void EndChapter(string layer, int number, bool cancelled = false)
    {
        lock (_gate)
        {
            var state = State(layer);
            if (Find(state, number) is not { } chapter) return;
            bool active = state.Active.Remove(chapter);
            if (state.Focus == number) state.Focus = -1;
            chapter.Generated = 0;
            if (active)
            {
                foreach (var entry in chapter.Rows) entry.ActiveOccurrences--;
                if (cancelled && chapter.RetryingRows != null)
                    foreach (var entry in chapter.RetryingRows) entry.SetFailed(true);
                chapter.RetryingRows = null;
            }
            if (cancelled && (!active || !chapter.Retry || chapter.Complete) || !active && chapter.Complete) return;
            chapter.SetFailed(!chapter.Complete);
            if (!chapter.Complete)
                foreach (var row in chapter.Rows) row.SetFailed(true);
            state.Recent.Remove(chapter);
            if (state.Recent.Count == 5) state.Recent.RemoveAt(4);
            state.Recent.Insert(0, chapter);
        }
    }
}
