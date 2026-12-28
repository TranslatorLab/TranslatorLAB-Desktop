namespace TranslatorLab.App;

internal sealed partial class TranslationRuntime
{
    private Task<ChapterRetryResult>? _chapterRetryTask;
    private sealed record PendingRetry(CancellationToken Producer, TranslationChapterIdentity Identity, OfflineChapterFailure? Issue);
    private PendingRetry? _retryBeforeFinish;

    // This entry point also works immediately after StartOfflineAsync, without
    // starting the full project producer, a bridge, or a live game.
    internal Task<ChapterRetryResult> RetryFailedChapterAsync(TranslationGroupDetails details,
        TranslationChapterIdentity identity, CancellationToken cancellationToken)
    {
        lock (_disposeGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<ChapterRetryResult>(cancellationToken);
            if (_chapterRetryTask is { IsCompleted:false }) return Task.FromResult(ChapterRetryResult.Busy);
            return _chapterRetryTask = Task.Run(async () =>
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, _catalogPretranslationCancellation.Token);
                bool standalone = SessionMode == TranslationSessionMode.OfflineOnly
                    && Volatile.Read(ref _backgroundWorkStarted) == 0;
                OfflineChapterFailure? issue = null;
                var result = await _coordinator.RetryFailedChapterAsync(details,identity,standalone,
                    failure => issue = failure,stop.Token).ConfigureAwait(false);
                if (result is not (ChapterRetryResult.Completed or ChapterRetryResult.Failed)) return result;
                await _cache.SavePendingAsync(stop.Token).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                RefreshRetryProgress(standalone,identity,issue);
                return result;
            });
        }
    }

    // The UI observes the original result or exception. During shutdown only
    // drain the operation, before closing the cache, provider and writer lease.
    private async Task DrainFailedChapterRetryAsync()
    {
        if (_chapterRetryTask is Task pending)
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void RefreshRetryProgress(bool standalone, TranslationChapterIdentity identity, OfflineChapterFailure? issue)
    {
        lock (_gameProcessGate)
        {
            if (_disposed != 0 || !OfflineTranslationEnabled || SessionMode != TranslationSessionMode.OfflineOnly
                || identity.Layer != _coordinator.NativeIdentityContext("dialogue")) return;
            var previous = Volatile.Read(ref _catalogActivity);
            // A producer may already have counted the old misses but still
            // be flushing them. It owns its terminal transition until Finish.
            if (!standalone && !ReferenceEquals(previous, Volatile.Read(ref _offlineTerminal)))
            {
                if (_catalogRunCancellation is { IsCancellationRequested:false } run)
                    _retryBeforeFinish = new(run.Token,identity,issue);
                return;
            }
            if (standalone && _backgroundWorkStarted != 0) return;
            var activity = RetryActivity(previous,standalone,identity,issue);
            if (ReferenceEquals(previous,activity)) return;
            Volatile.Write(ref _offlineTerminal,activity);
            Volatile.Write(ref _catalogActivity,activity);
            Interlocked.Increment(ref _offlineScanVersion);
        }
    }

    // Called under _gameProcessGate before the single terminal publication.
    // The token binds the correction to this exact producer, never its successor.
    private CatalogActivitySnapshot ReconcileChapterRetry(CatalogActivitySnapshot terminal, CancellationToken producer)
    {
        var pending = _retryBeforeFinish;
        _retryBeforeFinish = null;
        if (pending == null || pending.Producer != producer || !OfflineTranslationEnabled
            || SessionMode != TranslationSessionMode.OfflineOnly
            || pending.Identity.Layer != _coordinator.NativeIdentityContext("dialogue")) return terminal;
        return RetryActivity(terminal,false,pending.Identity,pending.Issue);
    }

    private CatalogActivitySnapshot RetryActivity(CatalogActivitySnapshot previous, bool standalone,
        TranslationChapterIdentity identity, OfflineChapterFailure? issue)
    {
        // A missing Failure on a completed pass can mean a save, configuration
        // or provider error. Never erase it by inferring success from memory.
        if (!standalone && previous.Failure == null) return previous;
        if (_coordinator.RetryCounts(identity.Layer) is not { } retry) return previous;
        var (total,done,cached,failed) = retry.Counts;
        if (!standalone) cached = Math.Min(done,previous.Cached);
        int remaining = total - done;
        if (!standalone && total != previous.Total) return previous;
        // An isolated click did not attempt the entire catalog. Unattempted
        // rows remain pending; do not relabel them as failed translations.
        if (!standalone) failed = remaining;
        var activity = new CatalogActivitySnapshot(total,done-cached,cached,failed,Processed:true,
            HasError:failed != 0 || _coordinator.RequiredResultQuality < _coordinator.ConfiguredResultQuality);
        if (failed == 0) return activity;
        var details = _coordinator.TranslationDetails;
        var page = details.ReadChapters(0,3,failedOnly:true);
        var examples = new List<OfflineChapterFailure>(3);
        if (issue != null && details.IsFailedChapter(identity)) examples.Add(issue);
        foreach (var item in page.Items)
        {
            if (examples.Count == 3) break;
            if (item.Chapter == issue?.Chapter) continue;
            examples.Add(previous.Failure?.Chapters.FirstOrDefault(c => c.Chapter == item.Chapter)
                ?? new OfflineChapterFailure(item.Chapter-1,item.TotalLines,null));
        }
        return activity with
        {
            Failure = new OfflineFailureSummary(remaining,page.Total,examples.ToArray())
                { RemainingByKind = retry.RemainingByKind }
        };
    }
}

internal sealed partial class TranslationCoordinator
{
    internal (TranslationGroupCount Counts, IReadOnlyDictionary<string,int> RemainingByKind)? RetryCounts(string layer) =>
        _progress.RetryCounts(layer);
}

internal sealed partial class TranslationProgressTracker
{
    // A retry can satisfy repeated lines in several chapters. Count each cache
    // identity once, including choices, after publication. Dashboard groups
    // mix kinds (e.g. compiled chat in Story), so use the stored row kinds.
    // This scan runs only when a manual retry settles, never on a UI tick.
    internal (TranslationGroupCount Counts, IReadOnlyDictionary<string,int> RemainingByKind)? RetryCounts(string layer)
    {
        lock (_gate)
        {
            if (_disposed || !_layers.TryGetValue(Layer(layer), out var state) || !state.Initialized) return null;
            int done = 0, cached = 0, failed = 0;
            var remaining = new Dictionary<string,int>(StringComparer.Ordinal);
            foreach (var row in state.Rows)
            {
                if (row.GroupDone)
                {
                    done++;
                    if (row.GroupCached) cached++;
                    continue;
                }
                if (row.GroupFailed) failed++;
                var category = OfflineFailureSummary.Category(row.Kind);
                remaining[category] = remaining.GetValueOrDefault(category) + 1;
            }
            return (new TranslationGroupCount(state.Rows.Count,done,cached,failed), remaining);
        }
    }
}
