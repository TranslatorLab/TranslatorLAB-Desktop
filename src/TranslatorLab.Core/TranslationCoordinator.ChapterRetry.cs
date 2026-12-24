namespace TranslatorLab.App;

internal enum ChapterRetryResult { Completed, Failed, Busy, Stale }

internal sealed partial class TranslationCoordinator
{
    private TaskCompletionSource? _manualRetry;
    private int _waitingForChapterWriter;
    internal bool HasPendingManualRetry => Volatile.Read(ref _waitingForChapterWriter) != 0;

    internal async Task<ChapterRetryResult> RetryFailedChapterAsync(TranslationGroupDetails details,
        TranslationChapterIdentity identity, bool restoreHistory, Action<OfflineChapterFailure> failed,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CancellationTokenSource stop;
        lock (_chapterRouteGate)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            if (_manualRetry != null) return ChapterRetryResult.Busy;
            stop = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
            _manualRetry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        using (stop)
        try
        {
            var number = identity.Chapter - 1;
            if (_submitChapter == null || (uint)number >= (uint)_chapters.Count
                || !details.SameScope(TranslationDetails) || !details.IsFailedChapter(identity)
                || !MatchesChapter(identity)) return ChapterRetryResult.Stale;
            if (Volatile.Read(ref _activeGroup) is { } group && group.Chapters.TryGetValue(number, out var slot)
                && !slot.Task.IsCompleted) return ChapterRetryResult.Busy;

            // Stop refilling the rolling envelope while this waiter is queued.
            // Never cancel other admitted chapters, or start a new catalog pass.
            Volatile.Write(ref _waitingForChapterWriter, 1);
            try { await _chapterGate.WaitAsync(stop.Token).ConfigureAwait(false); }
            finally { Volatile.Write(ref _waitingForChapterWriter, 0); }
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                if (!MatchesChapter(identity)) return ChapterRetryResult.Stale;
                var layer = identity.Layer;
                if (!_chapters[number].Any(e => MissingLine(e,layer))) return ChapterRetryResult.Stale;
                if (!TranslationDetails.IsFailedChapter(identity) &&
                    (!restoreHistory || !RestoreFailedChapter(details,identity))) return ChapterRetryResult.Stale;

                // Observe only the selected chapter for throughput on a newly
                // opened offline session. This never queues per-line work.
                foreach (var e in _chapters[number])
                {
                    stop.Token.ThrowIfCancellationRequested();
                    ObserveProgress(e.Kind,layer,e.Text);
                }
                var key = (number,layer);
                var cooling = _failedChapters.Remove(key, out var prior);
                bool finished = false;
                using var slice = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                Volatile.Write(ref _runningChapter, new BackgroundChapter(number,slice));
                try
                {
                    var accepted = await SubmitChapterAsync(number,slice.Token,failed,layer).ConfigureAwait(false);
                    if (layer != NativeIdentityContext("dialogue")) return ChapterRetryResult.Stale;
                    finished = true;
                    Interlocked.Increment(ref _offlineGenerationVersion);
                    return accepted ? ChapterRetryResult.Completed : ChapterRetryResult.Failed;
                }
                catch (OperationCanceledException) when (slice.IsCancellationRequested && !stop.IsCancellationRequested)
                {
                    // A visible miss preempted this request. Do not quietly turn
                    // the user's single click into a recurring background job.
                    return ChapterRetryResult.Busy;
                }
                finally
                {
                    Volatile.Write(ref _runningChapter,null);
                    // A late validation failure during a native layer change
                    // must not replace the original cooldown of the old layer.
                    if (!finished)
                    {
                        if (cooling) _failedChapters[key] = prior;
                        else _failedChapters.Remove(key);
                    }
                }
            }
            finally { _chapterGate.Release(); }
        }
        finally
        {
            lock (_chapterRouteGate)
            {
                _manualRetry!.TrySetResult();
                _manualRetry = null;
            }
        }
    }
}
