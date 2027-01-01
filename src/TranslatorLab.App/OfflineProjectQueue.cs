namespace TranslatorLab.App;

// A missing registered executable is different from a missing dependency
// inside an otherwise valid game. Do not export file names or exception text.
internal sealed class MissingOfflineGameException : IOException
{
    public static void Check(string executable)
    {
        try
        {
            if (!File.GetAttributes(executable).HasFlag(FileAttributes.Directory)) return;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        throw new MissingOfflineGameException();
    }
}

internal enum OfflineProjectOutcome { Completed, Cached, Empty, Incomplete, Failed, Paused, Stalled, ReleaseTimeout, Stopped }

internal sealed record OfflineProjectResult(GameProject Project, bool Retry, OfflineProjectOutcome Outcome,
    string? Detail = null)
{
    public OfflineFailureSummary? Failure { get; init; }
    public OfflineFaultStage? FaultStage { get; init; }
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
    internal Func<GameProject, Task?>? ActiveChapterRetry { get; init; }
    internal TimeSpan IdleLimit { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan ReleaseLimit { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(5);
    internal Func<long> Timestamp { get; init; } = () => Environment.TickCount64;
    internal Func<CancellationToken, Task> Poll { get; init; } = ct => Task.Delay(500, ct);

    internal bool RetryUnfinished { get; init; } = true;
    internal bool RestrictToInitialProjects { get; init; }
    private readonly object _gate = new();
    private RunState? _run;
    private readonly record struct Attempt(GameProject Project, bool Retry);

    private sealed class RunState(CancellationToken stop)
    {
        internal readonly LinkedList<Attempt> Pending = new();
        internal readonly Dictionary<string, LinkedListNode<Attempt>> ById = new(StringComparer.OrdinalIgnoreCase);
        internal readonly CancellationToken Stop = stop;
        internal HashSet<string>? AllowedIds;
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
                (run.AllowedIds != null && !run.AllowedIds.Contains(project.Id)) ||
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
        if (RestrictToInitialProjects) run.AllowedIds = new(run.ById.Keys, StringComparer.OrdinalIgnoreCase);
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
                var stage = OfflineFaultStage.Open;
                try
                {
                    stop.ThrowIfCancellationRequested();
                    // A manual retry can still own this project's library. It has
                    // its own generation timeout. The open deadline starts only
                    // when the queue can actually try to acquire the library.
                    if (ActiveChapterRetry?.Invoke(project) is { } manual)
                    {
                        await manual.WaitAsync(stop);
                        stop.ThrowIfCancellationRequested();
                    }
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
                        stage = OfflineFaultStage.Translate;
                        result = await MonitorAsync(session, project, retry, stop);
                    }
                    finally
                    {
                        // Keep the original stage if unwinding an earlier exception.
                        var previous = stage;
                        stage = OfflineFaultStage.Release;
                        try { session.Detach(); }
                        finally { await ReleaseAsync(session, stop); }
                        stage = previous;
                    }
                }
                catch (OperationCanceledException)
                {
                    result = new(project, retry, stop.IsCancellationRequested
                        ? OfflineProjectOutcome.Stopped : OfflineProjectOutcome.Stalled)
                        { FaultStage = stop.IsCancellationRequested ? null : stage };
                }
                catch (OfflineLiveOnlyException) when (stage == OfflineFaultStage.Open)
                {
                    result = new(project, retry, OfflineProjectOutcome.Failed)
                        { FaultStage = OfflineFaultStage.LiveOnly };
                }
                catch (UnityCrashHandlerException) when (stage == OfflineFaultStage.Open)
                {
                    result = new(project, retry, OfflineProjectOutcome.Failed)
                        { FaultStage = OfflineFaultStage.UnityCrashHandler };
                }
                catch (MissingOfflineGameException) when (stage == OfflineFaultStage.Open)
                {
                    result = new(project, retry, OfflineProjectOutcome.Failed)
                        { FaultStage = OfflineFaultStage.MissingGame };
                }
                catch (TimeoutException) when (stage == OfflineFaultStage.Release)
                {
                    result = new(project, retry, OfflineProjectOutcome.ReleaseTimeout) { FaultStage = stage };
                }
                catch (Exception error)
                {
                    result = new(project, retry, OfflineProjectOutcome.Failed, error.Message) { FaultStage = stage };
                }
                lock (_gate)
                {
                    // Keep the current ID occupied until detach and durable release.
                    run.ActiveId = null;
                    if (RetryUnfinished && !retry && result.NeedsRetry && !stop.IsCancellationRequested)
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
            // A normal empty pass also sets HasError. A scan or save exception
            // before the first row must take precedence over the zero count.
            if (p.IsFinished && p.FaultStage.HasValue)
                return new(project, retry, OfflineProjectOutcome.Failed) { Failure = p.Failure, FaultStage = p.FaultStage };
            if (p.IsFinished && p.TotalLines <= 0) return new(project, retry, OfflineProjectOutcome.Empty);
            // Finish also sets HasError for any remaining lines. Only a terminal
            // snapshot without a stage fault can classify those gaps as incomplete.
            if (p.IsFinished && (p.FailedLines > 0 || p.RemainingLines > 0 || p.CompletedLines < p.TotalLines))
                return new(project, retry, OfflineProjectOutcome.Incomplete) { Failure = p.Failure };
            if (p.HasError) return new(project, retry, OfflineProjectOutcome.Failed) { Failure = p.Failure };
            if (p.IsFinished)
            {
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
                return new(project, retry, OfflineProjectOutcome.Stalled)
                    { FaultStage = p.IsScanning ? OfflineFaultStage.Scan : OfflineFaultStage.Translate };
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
    private bool _retry, _paused;
    private OfflineTranslationSnapshot? _progress;

    internal void Start(GameProject project, bool retry)
    {
        _current = project.Id;
        _retry = retry;
        _paused = false;
        _progress = null;
        Save("Running");
    }

    internal void Progress(OfflineTranslationSnapshot progress, bool pausedByUser = false)
    {
        _progress = progress;
        // A cancelled pass can also be yielding to a different game. Only a
        // deliberate user hold suspends the queue, and transitions cannot wait
        // for the next periodic write.
        var paused = pausedByUser && !progress.IsFinished && !progress.HasError;
        var changed = _paused != paused;
        _paused = paused;
        if (changed || Environment.TickCount64 - _updated >= 15_000) Save(paused ? "Paused" : "Running");
    }

    internal void End(OfflineProjectResult result)
    {
        _attempts.Add(new { id = result.Project.Id, retry = result.Retry, outcome = result.Outcome.ToString(),
            finished = DateTimeOffset.UtcNow, progress = _progress, failureStage = result.FaultStage?.ToString() });
        _paused = false;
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
