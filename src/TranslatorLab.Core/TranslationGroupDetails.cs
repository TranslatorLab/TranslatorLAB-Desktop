using System.Text.Json.Serialization;

namespace TranslatorLab.App;

internal enum TranslationLineGroup { Names, Interface, Choices, Other, StoryLines }
internal enum TranslationDetailStatus { Pending, Active, Completed, Cached, Failed, Native, ChapterNotSaved }

internal sealed record TranslationLineDetail(int Position, string Kind,
    [property:JsonIgnore] string Source, [property:JsonIgnore] string Translation, TranslationDetailStatus Status)
{
    internal bool CanCorrect { get; init; }
    internal bool IsCorrected { get; init; }
    public override string ToString() => $"{Position} {Kind} {Status}";
}

internal sealed record TranslationChapterDetail(int Chapter, int TotalLines, int CompletedLines,
    int GeneratedLines, bool IsFocused, TranslationDetailStatus Status);
internal sealed record TranslationChapterIdentity(int Chapter, string Fingerprint, string Layer);
internal sealed record TranslationDetailPage<T>(int Total, int Offset, IReadOnlyList<T> Items);

// This handle can outlive the worker. Paging never opens the game or writes
// any text. Only explicit user corrections persist. Offsets are zero-based,
// displayed line positions and chapter numbers are one-based.
internal abstract class TranslationGroupDetails
{
    internal const int PageLimit = 200;
    internal virtual long EstimatedBytes => 0;
    internal virtual string SourceLanguage => "";
    internal virtual string TargetLanguage => "";
    internal virtual string Layer => "";
    internal virtual string ProjectId => "";
    internal virtual void AttachCorrectionWriter(FileStream writer) { }
    internal virtual Task SaveCorrectionAsync(TranslationLineGroup group,int chapter,TranslationLineDetail original,
        string translation,CancellationToken token) =>
        Task.FromException(new TranslationCorrectionException(TranslationCorrectionError.ReadOnly));
    internal bool SameScope(TranslationGroupDetails other) =>
        ProjectId.Length != 0 && ProjectId == other.ProjectId && Layer == other.Layer &&
        SourceLanguage == other.SourceLanguage && TargetLanguage == other.TargetLanguage;

    internal abstract TranslationDetailPage<TranslationLineDetail> ReadLines(TranslationLineGroup group,
        int offset = 0, int limit = 100, int chapter = 0);
    internal abstract TranslationDetailPage<TranslationChapterDetail> ReadChapters(
        int offset = 0, int limit = 100, bool failedOnly = false);
    internal virtual bool TryGetChapterIdentity(int chapter, out TranslationChapterIdentity identity)
    {
        identity = null!;
        return false;
    }
    internal virtual bool IsFailedChapter(TranslationChapterIdentity identity) => false;
    internal virtual TranslationChapterIdentity[] FailedIdentities() => [];

    protected static TranslationDetailPage<T> Page<T>(int total, int offset, int limit, Func<int,T> read)
    {
        offset = Math.Clamp(offset,0,total);
        var count = Math.Min(total-offset,Math.Clamp(limit,0,PageLimit));
        var items = new T[count];
        for (int i=0;i<count;i++) items[i] = read(offset+i);
        return new(total,offset,items);
    }

    internal static TranslationGroupDetails Preview(IReadOnlyList<TranslationLineDetail> names,
        IReadOnlyList<TranslationLineDetail> ui, IReadOnlyList<TranslationLineDetail> other,
        IReadOnlyList<TranslationLineDetail> story, IReadOnlyList<TranslationChapterDetail> chapters,
        IReadOnlyList<TranslationLineDetail>? choices = null)
        => new Sample(names,ui,other,story,chapters,choices ?? []);

    private sealed class Sample(IReadOnlyList<TranslationLineDetail> names,
        IReadOnlyList<TranslationLineDetail> ui, IReadOnlyList<TranslationLineDetail> other,
        IReadOnlyList<TranslationLineDetail> story, IReadOnlyList<TranslationChapterDetail> chapters,
        IReadOnlyList<TranslationLineDetail> choices)
        : TranslationGroupDetails
    {
        internal override TranslationDetailPage<TranslationLineDetail> ReadLines(TranslationLineGroup group,
            int offset, int limit, int chapter)
        {
            if (chapter != 0)
            {
                int start = 0;
                foreach (var item in chapters)
                {
                    if (item.Chapter == chapter)
                        return Page(Math.Min(item.TotalLines,story.Count-start),offset,limit,
                            i => story[start+i] with { Position=i+1 });
                    start += item.TotalLines;
                    if (start >= story.Count) break;
                }
                return new(0,0,[]);
            }
            IReadOnlyList<TranslationLineDetail> rows = group switch
            {
                TranslationLineGroup.Names => names,
                TranslationLineGroup.Interface => ui,
                TranslationLineGroup.Choices => choices,
                TranslationLineGroup.Other => other,
                TranslationLineGroup.StoryLines => story,
                _ => []
            };
            return Page(rows.Count,offset,limit,i => rows[i]);
        }

        internal override TranslationDetailPage<TranslationChapterDetail> ReadChapters(int offset, int limit, bool failedOnly)
        {
            var rows = failedOnly ? chapters.Where(c => c.Status == TranslationDetailStatus.Failed).ToArray() : chapters;
            return Page(rows.Count,offset,limit,i => rows[i]);
        }
    }
}

internal sealed partial class TranslationRuntime
{
    internal TranslationGroupDetails TranslationDetails
    {
        get
        {
            var view = _coordinator.TranslationDetails;
            if (Volatile.Read(ref _writerLease) is { } writer) view.AttachCorrectionWriter(writer);
            return view;
        }
    }
}

internal sealed partial class TranslationCoordinator
{
    internal TranslationGroupDetails TranslationDetails => _progress.Details(NativeIdentityContext("dialogue"));

    internal bool TryGetChapterIdentity(int chapter, out TranslationChapterIdentity identity) =>
        TranslationDetails.TryGetChapterIdentity(chapter,out identity);

    internal bool MatchesChapter(TranslationChapterIdentity identity) =>
        TryGetChapterIdentity(identity.Chapter,out var actual) && actual == identity;

    internal bool IsFailedChapter(TranslationChapterIdentity identity) => TranslationDetails.IsFailedChapter(identity);

    internal bool RestoreFailedChapter(TranslationGroupDetails history, TranslationChapterIdentity identity)
    {
        var current = TranslationDetails;
        if (!current.SameScope(history) || !MatchesChapter(identity) || !history.IsFailedChapter(identity)) return false;
        return _progress.RestoreFailures(NativeIdentityContext("dialogue"), history.FailedIdentities(), identity);
    }
}

internal sealed partial class TranslationCache
{
    // Only the exact stored value. TryGetEntry also performs recall and
    // materializes aliases, so it cannot be used for a read-only details view.
    internal string? PublishedText(string key)
    {
        lock (_gate) return _entries.GetValueOrDefault(key);
    }
}
