namespace TranslatorLab.App.Tests;

public sealed class OfflineProjectPriorityTests
{
    private static GameProject P(string id) => new() { Id = id, DisplayName = id };
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private sealed class Session(Func<Task>? release = null) : IOfflineProjectSession
    {
        public OfflineTranslationSnapshot Progress => new(true, false, 2, 2, 0, false) { IsFinished = true };
        public int CachedLines => 0;
        public ValueTask DisposeAsync() => release is null ? ValueTask.CompletedTask : new ValueTask(release());
    }

    private sealed class Shared : IOfflineProjectSession
    {
        public bool OwnerStopping { get; set; }
        public OfflineTranslationSnapshot Progress => !OwnerStopping ? new(false,false,3,1,2,false)
            : throw new InvalidOperationException("Access after the foreground stopped");
        public int CachedLines => 0;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task UserPausedForegroundExitAdvancesAndRetriesAfterOtherGames()
    {
        var session = new Shared();
        var results = new List<OfflineProjectResult>();
        var queue = new OfflineProjectQueue
        {
            PausedByUser = () => true,
            Poll = _ =>
            {
                Assert.False(session.OwnerStopping);
                session.OwnerStopping = true;
                return Task.CompletedTask;
            }
        };
        await queue.RunAsync([P("a"),P("b")], (p,_) => !session.OwnerStopping
            ? Task.FromResult<IOfflineProjectSession>(session) : Ready(),
            (_,_,_,_) => { },results.Add,default).WaitAsync(Timeout);
        Assert.Equal(new[] { ("a",false), ("b",false), ("a",true) },
            results.Select(r => (r.Project.Id,r.Retry)));
        Assert.Equal(OfflineProjectOutcome.Paused,results[0].Outcome);
        Assert.All(results.Skip(1),r => Assert.Equal(OfflineProjectOutcome.Completed,r.Outcome));
    }

    [Fact]
    public async Task PausedOwnerStillHonorsStop()
    {
        using var stop = new CancellationTokenSource();
        var results = new List<OfflineProjectResult>();
        var queue = new OfflineProjectQueue
        {
            PausedByUser = () => true,
            Poll = _ => { stop.Cancel(); return Task.CompletedTask; }
        };
        await queue.RunAsync([P("a"),P("b")], (_,_) => Task.FromResult<IOfflineProjectSession>(new Shared()),
            (_,_,_,_) => { },results.Add,stop.Token).WaitAsync(Timeout);
        Assert.Equal(OfflineProjectOutcome.Stopped,Assert.Single(results).Outcome);
    }

    [Fact]
    public async Task PromotionUsesLatestSavedProjectOptions()
    {
        var queue = new OfflineProjectQueue();
        var results = new List<OfflineProjectResult>();
        await queue.RunAsync([P("a"), P("b")], (_, _) => Ready(), (p,_,_,_) =>
        {
            if (p.Id == "a") Assert.True(queue.Prioritize(P("B") with { EnableDlss5 = true, TargetLanguage = "ja" }));
        },results.Add,default).WaitAsync(Timeout);
        Assert.Equal("b",results[1].Project.Id);
        Assert.Equal("ja",results[1].Project.TargetLanguage);
        Assert.True(results[1].Project.EnableDlss5);
    }

    private static Task<IOfflineProjectSession> Ready() => Task.FromResult<IOfflineProjectSession>(new Session());

    [Fact]
    public async Task LastClickWinsAndPendingIdsMoveInsteadOfCopying()
    {
        var queue = new OfflineProjectQueue();
        Assert.False(queue.Prioritize(P("before")));
        var opening = new TaskCompletionSource<IOfflineProjectSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new List<(string, bool, int, int)>();
        var run = queue.RunAsync([P("a"), P("b"), P("c"), P("C")],
            (project, _) => project.Id == "a" ? opening.Task : Ready(),
            (p, retry, n, total) => starts.Add((p.Id, retry, n, total)), _ => { }, default);
        try
        {
            Assert.False(queue.Prioritize(P("A")));
            Assert.True(queue.Prioritize(P("c")));
            Assert.True(queue.Prioritize(P("d")));
            Assert.True(queue.Prioritize(P("C")));
            Assert.True(queue.Prioritize(P("c")));
            Assert.Single(starts);
        }
        finally { opening.SetResult(new Session()); }
        await run.WaitAsync(Timeout);
        Assert.Equal(new[] { ("a", false, 1, 3), ("c", false, 2, 4), ("d", false, 3, 4), ("b", false, 4, 4) }, starts);
        Assert.False(queue.Prioritize(P("after")));
    }

    [Fact]
    public async Task SingleProjectCanGrowWhileSavingWithoutDuplicateConcurrentRequests()
    {
        var queue = new OfflineProjectQueue();
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new List<string>();
        var first = new Session(() => { saving.TrySetResult(); return saved.Task; });
        var run = queue.RunAsync([P("one")],
            (p, _) => p.Id == "one" ? Task.FromResult<IOfflineProjectSession>(first) : Ready(),
            (p, _, _, _) => starts.Add(p.Id), _ => { }, default);
        try
        {
            await saving.Task.WaitAsync(Timeout);
            Assert.False(queue.Prioritize(P("ONE")));
            var accepted = await Task.WhenAll(Enumerable.Range(0, 32)
                .Select(_ => Task.Run(() => queue.Prioritize(P("next")))));
            Assert.All(accepted, ok => Assert.True(ok));
            Assert.Equal("one", Assert.Single(starts));
            Assert.False(run.IsCompleted);
        }
        finally { saved.TrySetResult(); }
        await run.WaitAsync(Timeout);
        Assert.Equal(new[] { "one", "next" }, starts);
    }

    [Fact]
    public async Task PromotedStartupRetryNeverReceivesAThirdAutomaticAttempt()
    {
        var queue = new OfflineProjectQueue();
        var results = new List<OfflineProjectResult>();
        await queue.RunAsync([P("failed"), P("other"), P("last")],
            (p, _) => p.Id == "failed" ? throw new IOException("test") : Ready(),
            (p, _, _, _) =>
            {
                if (p.Id != "other") return;
                Assert.True(queue.Prioritize(P("failed")));
                Assert.True(queue.Prioritize(P("FAILED")));
            }, results.Add, default).WaitAsync(Timeout);
        Assert.Equal(new[] { ("failed", false), ("other", false), ("failed", true), ("last", false) },
            results.Select(r => (r.Project.Id, r.Retry)));
        Assert.Equal(OfflineProjectOutcome.Failed, results[2].Outcome);
    }

    [Fact]
    public async Task CompletedProjectCanBeExplicitlyRevisitedAndANewProjectAddedDuringRetries()
    {
        var queue = new OfflineProjectQueue();
        var starts = new List<(string, bool, int, int)>();
        var visits = 0;
        await queue.RunAsync([P("a"), P("b"), P("c")], (p, _) =>
        {
            if (p.Id == "a" && ++visits == 2 || p.Id == "d") throw new IOException("test");
            return Ready();
        }, (p, retry, n, total) =>
        {
            starts.Add((p.Id, retry, n, total));
            if (p.Id == "b")
            {
                Assert.True(queue.Prioritize(P("a")));
                Assert.True(queue.Prioritize(P("A")));
            }
            if (p.Id == "a" && retry) Assert.True(queue.Prioritize(P("d")));
        }, _ => { }, default).WaitAsync(Timeout);
        Assert.Equal(new[]
        {
            ("a", false, 1, 3), ("b", false, 2, 3), ("a", false, 3, 4), ("c", false, 4, 4),
            ("a", true, 1, 1), ("d", false, 5, 5), ("d", true, 2, 2)
        }, starts);
    }

    [Fact]
    public async Task LastCompletionMayAppendButStopClosesAdmissionAndNextRunStartsClean()
    {
        var queue = new OfflineProjectQueue();
        var results = new List<OfflineProjectResult>();
        using var stop = new CancellationTokenSource();
        await queue.RunAsync([P("first")], (_, _) => Ready(), (_, _, _, _) => { }, result =>
        {
            results.Add(result);
            if (result.Project.Id == "first") Assert.True(queue.Prioritize(P("next")));
            else
            {
                Assert.True(queue.Prioritize(P("unused")));
                stop.Cancel();
                Assert.False(queue.Prioritize(P("stopped")));
            }
        }, stop.Token).WaitAsync(Timeout);
        Assert.False(queue.Prioritize(P("after")));
        await queue.RunAsync([P("new")], (_, _) => Ready(), (_, _, _, _) => { }, results.Add, default)
            .WaitAsync(Timeout);
        Assert.Equal(new[] { "first", "next", "new" }, results.Select(r => r.Project.Id));
    }
}
