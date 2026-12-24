namespace TranslatorLab.App;

internal enum OfflineProjectOutcome { Completed, Cached, Empty, Incomplete, Failed, Paused, Stalled, ReleaseTimeout, Stopped }

internal sealed record OfflineProjectResult(GameProject Project, bool Retry, OfflineProjectOutcome Outcome,
    string? Detail = null)
{
    public OfflineFailureSummary? Failure { get; init; }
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
    bool OwnerStopping => false;
}

// One owner at a time, including startup, cancellation and durable cache disposal.
// No dispatcher or provider dependency. Tests can advance a synthetic monotonic clock.
internal sealed class OfflineProjectQueue
{
    internal Func<bool>? PausedByUser { get; init; }
    internal Action<OfflineTranslationSnapshot>? OnProgress { get; init; }
    internal TimeSpan IdleLimit { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan ReleaseLimit { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(5);
    internal Func<long> Timestamp { get; init; } = () => Environment.TickCount64;
    internal Func<CancellationToken, Task> Poll { get; init; } = ct => Task.Delay(500, ct);

    private readonly object _gate = new();
    private RunState? _run;
    private readonly record struct Attempt(GameProject Project, bool Retry);

    private sealed class RunState(CancellationToken stop)
    {
        internal readonly LinkedList<Attempt> Pending = new();
        internal readonly Dictionary<string, LinkedListNode<Attempt>> ById = new(StringComparer.OrdinalIgnoreCase);
        internal readonly CancellationToken Stop = stop;
        internal string? ActiveId;
        internal bool Closed;
        internal int FirstTotal, RetryTotal, FirstStarted, RetryStarted;

        internal void Add(GameProject project, bool retry, bool first = false)
        {
            var item = new Attempt(project, retry);
            ById.Add(project.Id, first ? Pending.AddFirst(item) : Pending.AddLast(item));
            if (retry) RetryTotal++;
            else FirstTotal++;
        }
    }

    // Promotion moves the existing attempt, including its retry status. Only a
    // new or explicitly revisited project gets a fresh first attempt.
    internal bool Prioritize(GameProject project)
    {
        lock (_gate)
        {
            if (_run is not { Closed: false } run || run.Stop.IsCancellationRequested ||
                string.IsNullOrWhiteSpace(project.Id) ||
                string.Equals(run.ActiveId, project.Id, StringComparison.OrdinalIgnoreCase)) return false;
            if (run.ById.TryGetValue(project.Id, out var node))
            {
                // Preserve ID spelling and retry status, refresh saved options.
                node.Value = new Attempt(project with { Id = node.Value.Project.Id }, node.Value.Retry);
                run.Pending.Remove(node);
                run.Pending.AddFirst(node);
            }
            else run.Add(project, retry: false, first: true);
            return true;
        }
    }

    internal async Task RunAsync(IReadOnlyList<GameProject> projects,
        Func<GameProject, CancellationToken, Task<IOfflineProjectSession>> start,
        Action<GameProject, bool, int, int> starting, Action<OfflineProjectResult> finished,
        CancellationToken stop)
    {
        var run = new RunState(stop);
        foreach (var project in projects.DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
            run.Add(project, retry: false);
        lock (_gate)
        {
            if (_run != null) throw new InvalidOperationException("An offline queue is already running.");
            _run = run;
        }
        try
        {
            while (true)
            {
                GameProject project;
                bool retry;
                int number, total;
                lock (_gate)
                {
                    // Close admission together with observing an empty queue.
                    // No successful click can land between this check and exit.
                    if (stop.IsCancellationRequested || run.Pending.First is not { } head)
                    {
                        run.Closed = true;
                        return;
                    }
                    (project, retry) = head.Value;
                    run.Pending.RemoveFirst();
                    run.ById.Remove(project.Id);
                    run.ActiveId = project.Id;
                    number = retry ? ++run.RetryStarted : ++run.FirstStarted;
                    total = retry ? run.RetryTotal : run.FirstTotal;
                }
                starting(project, retry, number, total);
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
                        result = await MonitorAsync(session, project, retry, stop);
                    }
                    finally
                    {
                        try { session.Detach(); }
                        finally { await ReleaseAsync(session, stop); }
                    }
                }
                catch (OperationCanceledException)
                {
                    result = new(project, retry, stop.IsCancellationRequested
                        ? OfflineProjectOutcome.Stopped : OfflineProjectOutcome.Stalled);
                }
                catch (TimeoutException)
                {
                    result = new(project, retry, OfflineProjectOutcome.ReleaseTimeout);
                }
                catch (Exception error)
                {
                    result = new(project, retry, OfflineProjectOutcome.Failed, error.Message);
                }
                lock (_gate)
                {
                    // Keep the current ID occupied until detach and durable release.
                    run.ActiveId = null;
                    if (!retry && result.NeedsRetry && !stop.IsCancellationRequested)
                        run.Add(project, retry: true);
                }
                finished(result);
            }
        }
        finally
        {
            lock (_gate) _run = null;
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

    private async Task<OfflineProjectResult> MonitorAsync(IOfflineProjectSession session, GameProject project,
        bool retry, CancellationToken stop)
    {
        long lastChange = Timestamp(), version = -1;
        int completed = -1;
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            if (session.OwnerStopping) return new(project, retry, OfflineProjectOutcome.Paused);
            var p = session.Progress;
            OnProgress?.Invoke(p);
            if (PausedByUser?.Invoke() == true && !p.IsFinished && !p.HasError)
            {
                lastChange = Timestamp();
                await Poll(stop);
                continue;
            }
            if (p.WasCancelled || !p.Enabled && !p.IsFinished) return new(project, retry, OfflineProjectOutcome.Paused);
            if (p.IsFinished && p.TotalLines <= 0) return new(project, retry, OfflineProjectOutcome.Empty);
            // Preserve the exact terminal snapshot before detaching or switching projects.
            if (p.HasError) return new(project, retry, OfflineProjectOutcome.Failed) { Failure = p.Failure };
            if (p.IsFinished)
            {
                if (p.FailedLines > 0 || p.RemainingLines > 0 || p.CompletedLines < p.TotalLines)
                    return new(project, retry, OfflineProjectOutcome.Incomplete) { Failure = p.Failure };
                return new(project, retry, session.CachedLines >= p.TotalLines
                    ? OfflineProjectOutcome.Cached : OfflineProjectOutcome.Completed);
            }
            // Activity logs, polling and changing ETA are not forward progress.
            if (p.ProgressVersion > version || p.CompletedLines > completed)
            {
                version = Math.Max(version, p.ProgressVersion);
                completed = Math.Max(completed, p.CompletedLines);
                lastChange = Timestamp();
            }
            else if (Timestamp() - lastChange >= IdleLimit.TotalMilliseconds)
                return new(project, retry, OfflineProjectOutcome.Stalled);
            await Poll(stop);
        }
    }
}

// A bounded, replace-only diagnostic for unattended runs. No names, paths,
// provider responses, script text or translations. Never used to infer a hit.
internal sealed class OfflineQueueReport(string directory, int total)
{
    internal int Total { get; set; } = total;
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private readonly List<object> _attempts = [];
    private long _updated;
    private string? _current;
    private bool _retry;
    private OfflineTranslationSnapshot? _progress;

    internal void Start(GameProject project, bool retry)
    {
        _current = project.Id;
        _retry = retry;
        _progress = null;
        Save("Running");
    }

    internal void Progress(OfflineTranslationSnapshot progress)
    {
        _progress = progress;
        if (Environment.TickCount64 - _updated >= 15_000) Save("Running");
    }

    internal void End(OfflineProjectResult result)
    {
        _attempts.Add(new { id = result.Project.Id, retry = result.Retry, outcome = result.Outcome.ToString(),
            finished = DateTimeOffset.UtcNow, progress = _progress });
        _progress = null;
        _current = null;
        Save("Running");
    }

    internal void Finish(bool stopped) => Save(stopped ? "Stopped" : "Ended");

    private void Save(string state)
    {
        _updated = Environment.TickCount64;
        string? temp = null;
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "offline-queue.json");
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                started = _start, updated = DateTimeOffset.UtcNow, total = Total, state,
                current = _current, retry = _retry, progress = _progress, attempts = _attempts
            });
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
            temp = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // A missing diagnostic must not prevent translation or durable cache saves.
            if (temp != null) { try { File.Delete(temp); } catch { } }
        }
    }
}
