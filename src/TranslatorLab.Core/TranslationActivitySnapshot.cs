using System.Collections.Concurrent;

namespace TranslatorLab.App;

internal sealed record TranslationServiceActivity(
    string Provider,
    int ActiveRequests,
    int WaitingRequests,
    TranslationRequestStage Stage,
    DateTimeOffset UpdatedAtUtc);

internal sealed record TranslationWorkActivitySnapshot(
    int PendingRequests,
    long QueuedRequests,
    int ActiveProviderRequests,
    int WaitingProviderRequests,
    bool IsProviderCircuitOpen,
    IReadOnlyList<TranslationServiceActivity> Providers)
{
    // Current service health is independent of in-flight attempts and log retention.
    public IReadOnlyList<TranslationProviderHealthSnapshot> ProviderHealth { get; init; } = [];
}

internal enum TranslationSessionMode { OfflineOnly, LiveAttached }

// This record is also serialized in offline-queue.json. Never retain provider
// messages, source/target text, file names or request identifiers here.
internal sealed record OfflineChapterFailure
{
    public int Chapter { get; }
    public int ChapterRows { get; }
    public string Code { get; }

    internal OfflineChapterFailure(int number, int rows, string? code)
    {
        Chapter = number + 1;
        ChapterRows = rows;
        // Single provider calls wrap service codes, rolling calls pass raw values.
        if (code?.StartsWith("OFFLINE_", StringComparison.Ordinal) == true) code = code[8..];
        Code = code switch
        {
            "OUTPUT_LIMIT" or "CHAPTER_LIMIT" or "INPUT_LIMIT" or "CHAPTER_ALIGNMENT"
                or "CHAPTER_MARKERS" or "CHAPTER_OUTPUT_REJECTED" or "INVALID_OUTPUT"
                or "TARGET_LANGUAGE" or "LANGUAGE_INVALID" or "COOLDOWN" or "INFERENCE_FAILED" => code,
            _ => "CHAPTER_FAILED"
        };
    }
}

internal sealed record OfflineFailureSummary(int RemainingLines, int FailedChapters,
    IReadOnlyList<OfflineChapterFailure> Chapters);

internal sealed record OfflineTranslationSnapshot(bool Enabled, bool IsScanning, int TotalLines,
    int CompletedLines, int RemainingLines, bool PrioritizingLiveText)
{
    // Finished means the pass has stopped and any pending save has settled.
    // Failed lines remain untranslated and must not inflate CompletedLines.
    public bool IsFinished { get; init; }
    public bool HasError { get; init; }
    public int FailedLines { get; init; }
    public OfflineFailureSummary? Failure { get; init; }
    public bool WasCancelled { get; init; }
    public long ProgressVersion { get; init; }
}

internal sealed record CatalogActivitySnapshot(
    int Total = 0,
    int Translated = 0,
    int Cached = 0,
    int Failed = 0,
    bool Processed = false,
    bool HasError = false,
    bool WasCancelled = false)
{
    public OfflineFailureSummary? Failure { get; init; }
}

internal sealed record TranslationRuntimeActivitySnapshot(
    TranslationWorkActivitySnapshot Work,
    CatalogActivitySnapshot Catalog,
    bool BackgroundStarted,
    bool IsDisposed,
    bool HasTerminalGameExited)
{
    public TranslationProgressSnapshot Progress { get; init; } = new();
    public int PendingRequests => Work.PendingRequests;
    public long QueuedRequests => Work.QueuedRequests;
    public int ActiveProviderRequests => Work.ActiveProviderRequests;
    public int WaitingProviderRequests => Work.WaitingProviderRequests;
    public bool IsProviderCircuitOpen => Work.IsProviderCircuitOpen;
    public IReadOnlyList<TranslationServiceActivity> Providers => Work.Providers;
    public IReadOnlyList<TranslationProviderHealthSnapshot> ProviderHealth => Work.ProviderHealth;
    public bool KnownCatalogCompleted => Catalog.Total > 0 && Catalog.Processed
        && Catalog.Translated + Catalog.Cached == Catalog.Total && Catalog.Failed == 0
        && !Catalog.HasError && !Catalog.WasCancelled;
}

/// <summary>
/// Bounded by existing in-flight provider attempts. Snapshots contain only active
/// operations, never text/history, and never enumerate the translation cache.
/// Timeline sampling/drops cannot affect these live counts.
/// </summary>
internal sealed class TranslationServiceActivityTracker
{
    private sealed record State(TranslationRequestStage Stage, DateTimeOffset Timestamp);
    private readonly ConcurrentDictionary<(long Attempt, string Provider), State> _active = new();

    public void Update(long attempt, string provider, TranslationRequestProgress progress)
    {
        var key = (attempt, provider);
        if (progress.Stage is TranslationRequestStage.BranchCompleted
            or TranslationRequestStage.BranchCancelled or TranslationRequestStage.BranchSkipped
            or TranslationRequestStage.BranchFailed)
        {
            _active.TryRemove(key, out _);
            return;
        }

        _active[key] = new State(progress.Stage, progress.Timestamp.ToUniversalTime());
    }

    public void FinishAttempt(long attempt)
    {
        foreach (var key in _active.Keys)
        {
            if (key.Attempt == attempt)
            {
                _active.TryRemove(key, out _);
            }
        }
    }

    public IReadOnlyList<TranslationServiceActivity> Snapshot() => _active.ToArray()
        .GroupBy(static pair => pair.Key.Provider, StringComparer.Ordinal)
        .Select(static group =>
        {
            var states = group.Select(static pair => pair.Value).ToArray();
            var latest = states.MaxBy(static state => state.Timestamp)!;
            var waiting = states.Count(static state => state.Stage == TranslationRequestStage.WaitingForCapacity);
            return new TranslationServiceActivity(group.Key, states.Length - waiting, waiting,
                latest.Stage, latest.Timestamp);
        })
        .OrderBy(static item => item.Provider, StringComparer.Ordinal)
        .ToArray();
}
