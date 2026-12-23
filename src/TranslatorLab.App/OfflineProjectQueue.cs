namespace TranslatorLab.App;

internal enum OfflineProjectOutcome { Completed, Cached, Empty, Incomplete, Failed, Paused, Stalled, ReleaseTimeout, Stopped }

internal sealed record OfflineProjectResult(GameProject Project, bool Retry, OfflineProjectOutcome Outcome,
    string? Detail = null)
{
    public bool NeedsRetry => Outcome is not (OfflineProjectOutcome.Completed or OfflineProjectOutcome.Cached
        or OfflineProjectOutcome.Stopped);
}

internal interface IOfflineProjectSession : IAsyncDisposable
{
    // Attach/detach run only on the queue owner. Dispose must be UI-independent.
    void Attach() { }
    void Detach() { }
    OfflineTranslationSnapshot Progress { get; }
    int CachedLines { get; }
}

// One owner at a time, including startup, cancellation and durable cache disposal.
// No dispatcher or provider dependency. Tests can advance a synthetic monotonic clock.
internal sealed class OfflineProjectQueue
{
    internal TimeSpan IdleLimit { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan ReleaseLimit { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(5);
    internal Func<long> Timestamp { get; init; } = () => Environment.TickCount64;
    internal Func<CancellationToken, Task> Poll { get; init; } = ct => Task.Delay(500, ct);

    internal async Task RunAsync(IReadOnlyList<GameProject> projects,
        Func<GameProject, CancellationToken, Task<IOfflineProjectSession>> start,
        Action<GameProject, bool, int, int> starting, Action<OfflineProjectResult> finished,
        CancellationToken stop)
    {
        var pending = projects.DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToList();
        for (var pass = 0; pass < 2 && pending.Count > 0; pass++)
        {
            var retry = new List<GameProject>();
            for (int i = 0; i < pending.Count; i++)
            {
                if (stop.IsCancellationRequested) return;
                var project = pending[i];
                starting(project, pass != 0, i + 1, pending.Count);
                OfflineProjectResult result;
                try
                {
                    stop.ThrowIfCancellationRequested();
                    using var opening = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    opening.CancelAfter(IdleLimit);
                    var pendingOpen = start(project, opening.Token);
                    IOfflineProjectSession session;
                    try { session = await pendingOpen.WaitAsync(opening.Token); }
                    catch (OperationCanceledException)
                    {
                        _ = DiscardLateAsync(pendingOpen);
                        throw;
                    }
                    try
                    {
                        opening.CancelAfter(Timeout.InfiniteTimeSpan);
                        opening.Token.ThrowIfCancellationRequested();
                        session.Attach();
                        var outcome = await MonitorAsync(session, stop);
                        result = new(project, pass != 0, outcome);
                    }
                    finally
                    {
                        try { session.Detach(); }
                        finally { await ReleaseAsync(session, stop); }
                    }
                }
                catch (OperationCanceledException)
                {
                    result = new(project, pass != 0, stop.IsCancellationRequested
                        ? OfflineProjectOutcome.Stopped : OfflineProjectOutcome.Stalled);
                }
                catch (TimeoutException)
                {
                    result = new(project, pass != 0, OfflineProjectOutcome.ReleaseTimeout);
                }
                catch (Exception error)
                {
                    result = new(project, pass != 0, OfflineProjectOutcome.Failed, error.Message);
                }
                finished(result);
                if (stop.IsCancellationRequested) return;
                if (result.NeedsRetry) retry.Add(project);
            }
            pending = retry;
        }
    }

    // A blocked external file scan or provider must not hold the queue. The
    // returned runtime owns its lease until its own cleanup actually finishes.
    private static async Task DiscardLateAsync(Task<IOfflineProjectSession> pending)
    {
        try
        {
            var detached = await pending.ConfigureAwait(false);
            await Task.Run(async () => await detached.DisposeAsync()).ConfigureAwait(false);
        }
        catch { /* late cancellation, startup failure or cleanup failure */ }
    }

    private async Task ReleaseAsync(IOfflineProjectSession session, CancellationToken stop)
    {
        var release = Task.Run(async () => await session.DisposeAsync());
        _ = release.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try { await release.WaitAsync(ReleaseLimit, stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            try { await release.WaitAsync(StopGrace); }
            catch (TimeoutException) { throw new OperationCanceledException(stop); }
        }
    }

    private async Task<OfflineProjectOutcome> MonitorAsync(IOfflineProjectSession session, CancellationToken stop)
    {
        long lastChange = Timestamp(), version = -1;
        int completed = -1;
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var p = session.Progress;
            if (p.WasCancelled || !p.Enabled && !p.IsFinished) return OfflineProjectOutcome.Paused;
            if (p.IsFinished && p.TotalLines <= 0) return OfflineProjectOutcome.Empty;
            if (p.HasError) return OfflineProjectOutcome.Failed;
            if (p.IsFinished)
            {
                if (p.FailedLines > 0 || p.RemainingLines > 0 || p.CompletedLines < p.TotalLines)
                    return OfflineProjectOutcome.Incomplete;
                return session.CachedLines >= p.TotalLines
                    ? OfflineProjectOutcome.Cached : OfflineProjectOutcome.Completed;
            }
            // Activity logs, polling and changing ETA are not forward progress.
            if (p.ProgressVersion > version || p.CompletedLines > completed)
            {
                version = Math.Max(version, p.ProgressVersion);
                completed = Math.Max(completed, p.CompletedLines);
                lastChange = Timestamp();
            }
            else if (Timestamp() - lastChange >= IdleLimit.TotalMilliseconds)
                return OfflineProjectOutcome.Stalled;
            await Poll(stop);
        }
    }
}
