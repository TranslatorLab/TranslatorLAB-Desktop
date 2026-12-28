using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace TranslatorLab.App;

internal sealed partial class TranslationProgressTracker
{
    private readonly string _projectId;
    private readonly TranslationCache.CorrectionSession _corrections;

    private static string ProjectFingerprint(string path) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));

    private string? InitialText(string key) =>
        _observation.InitiallyDisplayableKeys.Contains(key) ? _cache.PublishedText(key) : null;

    // Bind every occurrence, not just a chapter number or its first line.
    // Length prefixes make separators inside a string unambiguous. Nothing
    // here is persisted. A moved or edited chapter requires a fresh run.
    private TranslationChapterIdentity Identity(string layer, int number, IReadOnlyList<CatalogEntry> rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Append(string? value)
        {
            var bytes = MemoryMarshal.AsBytes(value.AsSpan());
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        Append(_projectId);
        Append(_sourceLanguage);
        Append(_targetLanguage);
        Append(layer);
        Append(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var row in rows)
        {
            Append(row.Source);
            Append(row.Node);
            Append(row.Kind);
            Append(TextIdentity.Canonicalize(row.Text));
        }
        return new(number+1,Convert.ToHexString(hash.GetHashAndReset()),layer);
    }

    internal TranslationGroupDetails Details(string layer)
    {
        lock (_gate)
        {
            var state = State(layer);
            return state.Reader ??= new View(_gate,state,_projectId,_sourceLanguage,_targetLanguage,layer,_corrections);
        }
    }

    // Restore review state only. No values, progress stamps, generation work
    // or cooldowns are imported from the previous session.
    internal bool RestoreFailures(string layer, TranslationChapterIdentity[] failed, TranslationChapterIdentity selected)
    {
        lock (_gate)
        {
            var state = State(layer);
            if (_disposed || !state.Indexed || state.Active.Count != 0 || !failed.Contains(selected)
                || Find(state,selected.Chapter-1) is not { Complete:false } chapter || chapter.Identity != selected)
                return false;
            foreach (var identity in failed)
            {
                var item = Find(state,identity.Chapter-1);
                if (item == null || item.Complete || item.Identity != identity) continue;
                item.SetFailed(true);
                foreach (var row in item.Rows) row.SetFailed(true);
            }
            return true;
        }
    }

    // Deliberately references only one language's counters, original string
    // references, positions and accepted translation references. In particular
    // it cannot keep the tracker, cache, catalog, runtime or provider alive.
    private sealed class View(object gate, GroupState state, string projectId, string source,
        string target, string layer,TranslationCache.CorrectionSession corrections) : TranslationGroupDetails
    {
        internal override string ProjectId => projectId;
        internal override string SourceLanguage => source;
        internal override string TargetLanguage => target;
        internal override string Layer => layer;
        internal override long EstimatedBytes
        {
            get
            {
                lock (gate)
                    return 2048L + state.Names.RetainedBytes + state.Interface.RetainedBytes + state.Choices.RetainedBytes +
                        state.Other.RetainedBytes + state.Story.RetainedBytes + state.Chapters.RetainedBytes;
            }
        }

        private Chapter? At(int chapter) => chapter >= 1 && chapter <= state.Linked ? state.Index[chapter-1] : null;
        private Chapter[] Failed() => state.Chapters.Failures ??=
            state.Index.Take(state.Linked).Where(c => c.Failed).ToArray();

        internal override bool TryGetChapterIdentity(int chapter, out TranslationChapterIdentity identity)
        {
            lock (gate)
            {
                identity = At(chapter)?.Identity!;
                return identity != null;
            }
        }

        internal override bool IsFailedChapter(TranslationChapterIdentity identity)
        {
            lock (gate)
                return At(identity.Chapter) is { Failed:true } item && item.Identity == identity;
        }

        internal override TranslationChapterIdentity[] FailedIdentities()
        {
            lock (gate) return Failed().Select(c => c.Identity).ToArray();
        }

        internal override TranslationDetailPage<TranslationChapterDetail> ReadChapters(int offset,int limit,bool failedOnly)
        {
            lock (gate)
            {
                var rows = failedOnly ? Failed() : state.Index;
                return Page(failedOnly ? rows.Length : state.Linked,offset,limit,i =>
                {
                    var chapter = rows[i];
                    var activity = chapter.Snapshot(state.Focus);
                    var status = chapter.Complete
                        ? chapter.Cached ? TranslationDetailStatus.Cached : TranslationDetailStatus.Completed
                        : state.Active.Contains(chapter) ? TranslationDetailStatus.Active
                        : chapter.Failed ? TranslationDetailStatus.Failed : TranslationDetailStatus.Pending;
                    return new TranslationChapterDetail(activity.Chapter,activity.TotalLines,activity.CompletedLines,
                        activity.GeneratedLines,activity.IsFocused,status);
                });
            }
        }

        internal override TranslationDetailPage<TranslationLineDetail> ReadLines(TranslationLineGroup group,
            int offset,int limit,int chapter)
        {
            lock (gate)
            {
                if (chapter != 0)
                {
                    var item = At(chapter);
                    if (item == null) return new(0,0,[]);
                    bool active = state.Active.Contains(item);
                    return Page(item.Rows.Length,offset,limit,
                        i => Line(item.Rows[i],i+1,active,item.Failed,group,chapter));
                }
                var counts = group switch
                {
                    TranslationLineGroup.Names => state.Names,
                    TranslationLineGroup.Interface => state.Interface,
                    TranslationLineGroup.Choices => state.Choices,
                    TranslationLineGroup.Other => state.Other,
                    TranslationLineGroup.StoryLines => state.Story,
                    _ => null
                };
                if (counts == null) return new(0,0,[]);
                // Build an index of references only the first time a group is
                // opened. Further pages cost at most PageLimit small records.
                var rows = counts.Members ??= state.Rows.Where(e => e.Group == counts).ToList();
                return Page(rows.Count,offset,limit,i => Line(rows[i],i+1,
                    rows[i].ActiveOccurrences > 0,rows[i].GroupFailed,group,chapter));
            }
        }

        // Do not accept a synthetic record or a row from another project.
        // Tokens disappear with paged-out UI rows and are never serialized.
        private sealed record Selection(Entry Row, TranslationLineGroup Group,int Chapter,long Version);
        private readonly ConditionalWeakTable<TranslationLineDetail,Selection> _selections = new();

        private TranslationLineDetail Line(Entry entry, int position, bool active, bool failed,
            TranslationLineGroup group,int chapter)
        {
            var status = entry.Native ? TranslationDetailStatus.Native
                : entry.GroupDone ? entry.GroupCached ? TranslationDetailStatus.Cached : TranslationDetailStatus.Completed
                : active ? TranslationDetailStatus.Active
                : !failed ? TranslationDetailStatus.Pending
                // Chapter validation rejects a batch. Its unresolved rows do
                // not each have a reported translation error. The flat list
                // may refer to a later occurrence of the same identity.
                : chapter != 0 || entry.FirstChapter?.Failed == true
                    || entry.OtherOccurrences?.Exists(static c => c.Failed) == true
                    ? TranslationDetailStatus.ChapterNotSaved : TranslationDetailStatus.Failed;
            var item = new TranslationLineDetail(position,entry.Kind,entry.Source,entry.Native ? entry.Source : entry.Translation,status)
            {
                CanCorrect = !entry.Permanent && !entry.Native && !entry.Curated && corrections.Supported &&
                    (chapter==0 || group==TranslationLineGroup.StoryLines) && LayerOf(entry)==TranslationProgressTracker.Layer(layer),
                IsCorrected = entry.Corrected && !entry.Permanent
            };
            if (item.CanCorrect) _selections.Add(item,new(entry,group,chapter,entry.MutationVersion));
            return item;
        }

        private static string LayerOf(Entry entry) => TranslationProgressTracker.Layer(entry.Context);
        internal override void AttachCorrectionWriter(FileStream writer) => corrections.Attach(writer);

        internal override Task SaveCorrectionAsync(TranslationLineGroup group,int chapter,TranslationLineDetail original,
            string translation,CancellationToken token) => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!original.CanCorrect) throw new TranslationCorrectionException(TranslationCorrectionError.ReadOnly);
            if (!_selections.TryGetValue(original,out var selected) || selected.Group!=group || selected.Chapter!=chapter)
                throw new TranslationCorrectionException(TranslationCorrectionError.Stale);
            var row=selected.Row;
            TranslationResultQuality? previous;
            lock (gate)
            {
                if (row.Permanent || row.Curated || row.Native || LayerOf(row)!=TranslationProgressTracker.Layer(layer) ||
                    row.MutationVersion!=selected.Version || row.Translation!=original.Translation ||
                    row.Corrected!=original.IsCorrected)
                    throw new TranslationCorrectionException(TranslationCorrectionError.Stale);
                previous=!row.Displayable ? null : row.Corrected ? TranslationResultQuality.Curated :
                    row.Refined ? TranslationResultQuality.CodexFinal : TranslationResultQuality.MachineDraft;
            }
            corrections.Save(source,target,row.Kind,row.Context,row.Source,original.Translation,previous,translation,
                corrected =>
                {
                    // Retired views no longer receive cache notifications.
                    lock (gate)
                    {
                        row.SetTranslation(corrected);
                        row.Corrected=row.Displayable=row.Refined=true;
                        row.MutationVersion++;
                        UpdateGroupRow(row,true);
                    }
                },token,related=>
                {
                    lock (gate)
                    {
                        foreach (var entry in state.Rows)
                        {
                            var key=TranslationCache.Key(source,target,entry.Kind,entry.Context,entry.Source);
                            if (entry.Corrected || entry.Curated || entry.Native || entry.Permanent || entry.Refined
                                || !related.TryGetValue(key,out var updated)) continue;
                            entry.SetTranslation(updated);
                            entry.MutationVersion++;
                        }
                    }
                });
        },token);
    }
}
