using System.Text.Json;
using TranslatorLab.Adapters;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ParallelChapterTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-parallel-").FullName;
    private readonly AppSettings _settings = new() { WorkerParallelism = 1 };
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _coordinator;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    public ParallelChapterTests()
    {
        _cache = new TranslationCache(Path.Combine(_root, "translations.json"),
            new RenPyNativeTranslationStore(_root, "en", "zh-CN"));
        _coordinator = new TranslationCoordinator(_cache,
            new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(_root, "no-runtime"))), _settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root, recursive:true);
    }

    private static CatalogEntry[] Story(int count) => Enumerable.Range(0, count * 2)
        .Select(i => new CatalogEntry("dialogue", $"The story continues on page {i}.",
            $"label:scene_{i/2}", "game/story.rpy", $"line:{i+1}")).ToArray();
    private static string Translation(int i) => $"故事在第{i}页继续。";
    private static string[] Result(int chapter) => [Translation(2 * chapter), Translation(2 * chapter + 1)];
    private string? Read(CatalogEntry row) =>
        _cache.TryGet("en", "zh-CN", row.Kind, "", row.Text, out var text) ? text : null;
    private int? Percent => ChapterProgress.Read(_root, Environment.TickCount64)?.Percent;
    private Task Run(CatalogEntry[] rows, CancellationToken token = default, bool live = false) =>
        TranslationRuntime.PretranslateProjectAsync(rows, _coordinator, _cache, _settings, null, token, liveSession:live);
    private Task<string?> Visible(CatalogEntry row) =>
        _coordinator.RequestWithState(row.Kind, row.Text, nodeId:"runtime-template:" + row.Node, branchPath:row.Source,
            priority:TranslationCoordinator.RequestPriority.Live).Completion;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoreThanOneInitialEnvelopeCanBeActiveWithIndependentProgress(bool liveSession)
    {
        var rows = Story(272);
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            rolling: (initial, _, completed, token, live, progress, refill) =>
            {
                Assert.Equal(liveSession,live);
                Assert.Equal(32,initial.Count);
                for (int i=initial.Count;i<272;i++)
                    Assert.Equal(rows[2*i].Text,refill(i)!.Texts[0]);
                var before=_coordinator.OfflineGenerationVersion;
                progress!(271,1);
                Assert.True(_coordinator.OfflineGenerationVersion>before);
                Assert.Null(Read(rows[542]));
                for (int i=271;i>=0;i--) completed(i, Result(i), null);
                Assert.Null(refill(0));
                return Task.CompletedTask;
            });
        await Run(rows,live:liveSession);
        for (int i=0;i<rows.Length;i++) Assert.Equal(Translation(i),Read(rows[i]));
    }

    [Fact]
    public async Task RollingRefillsBeforeTheLongestChapterCompletesAndPreservesReusedSlots()
    {
        var rows = Story(75);
        int calls = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            rolling: async (inputs, _, completed, token, live, _, refill) =>
            {
                Assert.False(live);
                Assert.Equal(32, inputs.Count);
                Assert.Equal(1, ++calls);
                int previous = 1;
                for (int n = 32; n < 75; n++)
                {
                    completed(1, Result(previous), null);
                    Assert.Null(Read(rows[0]));
                    var next = refill(1);
                    Assert.NotNull(next);
                    Assert.Equal(rows[n * 2].Text, next.Texts[0]);
                    var waiter = _coordinator.EnsureChapterAsync(n, token, true);
                    Assert.False(waiter.IsCompleted);
                    previous = n;
                    if (n != 74) continue;
                    completed(1, Result(previous), null);
                    Assert.True(await waiter.WaitAsync(Timeout));
                }
                Assert.Null(refill(1));
                Assert.Null(Read(rows[0]));
                for (int i = 31; i >= 0; i--)
                    if (i != 1) completed(i, Result(i), null);
            });
        await Run(rows);
        await Run(rows);
        Assert.Equal(1, calls);
        for (int i = 0; i < rows.Length; i++) Assert.Equal(Translation(i), Read(rows[i]));
    }

    [Fact]
    public async Task PrefetchAlreadyWaitingForALaterChapterJoinsItsNewSlot()
    {
        var rows = Story(33);
        using var stop = new CancellationTokenSource(Timeout);
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            rolling: async (_, _, completed, token, _, _, refill) =>
            {
                var waiting = _coordinator.EnsureChapterAsync(32, stop.Token);
                Assert.False(waiting.IsCompleted);
                completed(2, Result(2), null);
                Assert.NotNull(refill(2));
                completed(2, Result(32), null);
                Assert.True(await waiting.WaitAsync(stop.Token));
                Assert.False(token.IsCancellationRequested);
                Assert.Null(Read(rows[0]));
                for (int i = 0; i < 32; i++)
                    if (i != 2) completed(i, Result(i), null);
            });
        await Run(rows, stop.Token);
    }

    [Fact]
    public async Task RollingLiveSlotHasItsOwnProgressAndVisibleWaiterAfterRefill()
    {
        var rows = Story(33);
        using var until = new CancellationTokenSource(Timeout);
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            rolling: async (inputs, _, completed, token, live, progress, refill) =>
            {
                Assert.True(live);
                Assert.Equal(32, inputs.Count);
                Assert.NotNull(progress);
                progress(2, 1);
                completed(2, Result(2), null);
                Assert.Equal(rows[64].Text, refill(2)!.Texts[0]);
                Assert.True(_coordinator.TryFocusActiveChapter(32, until.Token));
                Assert.Equal(0, Percent);
                progress(0, 1);
                Assert.Equal(0, Percent);
                progress(2, 1);
                Assert.Equal(50, Percent);
                var visible = Visible(rows[64]);
                completed(2, Result(32), null);
                Assert.Equal(Translation(64), await visible.WaitAsync(until.Token));
                Assert.Equal(100, Percent);
                Assert.False(token.IsCancellationRequested);
                Assert.Null(refill(2));
                for (int i = 0; i < 32; i++)
                    if (i != 2) completed(i, Result(i), null);
            });
        await Run(rows, until.Token, live:true);
        Assert.Equal(Translation(65), Read(rows[65]));
    }

    [Fact]
    public async Task RollingCancellationResumesOnlyUnfinishedJobsAndSkipsRejectedSlot()
    {
        var rows = Story(35);
        using var stop = new CancellationTokenSource();
        int calls = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            rolling: (inputs, _, completed, _, _, _, refill) =>
            {
                if (++calls == 1)
                {
                    completed(1, Result(1), null);
                    Assert.Equal(rows[64].Text, refill(1)!.Texts[0]);
                    completed(3, null, "CHAPTER_ALIGNMENT");
                    Assert.Equal(rows[66].Text, refill(3)!.Texts[0]);
                    stop.Cancel();
                    completed(1, Result(32), null);
                    return Task.CompletedTask;
                }
                var expected = Enumerable.Range(0, 35).Where(n => n != 1 && n != 3).ToArray();
                Assert.Equal(expected.Take(inputs.Count).Select(n => rows[n*2].Text), inputs.Select(x => x.Texts[0]));
                var next = inputs.Count;
                for (int i = 0; i < inputs.Count; i++)
                {
                    completed(i, Result(expected[i]), null);
                    while (next < expected.Length)
                    {
                        Assert.Equal(rows[expected[next]*2].Text, refill(i)!.Texts[0]);
                        completed(i, Result(expected[next++]), null);
                    }
                }
                return Task.CompletedTask;
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(rows, stop.Token));
        Assert.Null(Read(rows[64]));
        Assert.Equal(Translation(2), Read(rows[2]));
        await Run(rows);
        Assert.Equal(2, calls);
        for (int i = 0; i < rows.Length; i++) Assert.Equal(i/2 == 3 ? null : Translation(i), Read(rows[i]));
    }

    [Fact]
    public async Task ProjectGroupsThirtyTwoIntactChaptersAndRechecksTheCacheOnResume()
    {
        var rows = Story(33);
        _cache.Set("en", "zh-CN", "dialogue", rows[0].Text, "手动校订。");
        var submitted = new List<int>();
        int offset = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:(inputs, _, completed, _, live, progress) =>
            {
                Assert.False(live);
                Assert.Null(progress);
                submitted.Add(inputs.Count);
                for (int i = inputs.Count - 1; i >= 0; i--)
                {
                    int chapter = offset + i;
                    Assert.Null(inputs[i].Contexts);
                    Assert.Equal(rows.Skip(2 * chapter).Take(2).Select(e => e.Text), inputs[i].Texts);
                    completed(i, Result(chapter), null);
                    Assert.Equal(Translation(2 * chapter + 1), Read(rows[2 * chapter + 1]));
                }
                offset += inputs.Count;
                return Task.CompletedTask;
            });
        await Run(rows.Reverse().ToArray());
        await Run(rows);
        Assert.Equal(new[] { 32, 1 }, submitted);
        Assert.Equal("手动校订。", Read(rows[0]));
        for (int i = 1; i < rows.Length; i++) Assert.Equal(Translation(i), Read(rows[i]));
    }

    [Fact]
    public async Task VisibleLineCanJoinALaterChapterAndFinishBeforeTheHead()
    {
        var rows = Story(3);
        int calls = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:async (inputs, _, completed, token, live, progress) =>
            {
                calls++;
                Assert.True(live);
                Assert.Equal(3, inputs.Count);
                Assert.Equal(0, Percent);
                Assert.NotNull(progress);
                progress(0, 1);
                Assert.Equal(50, Percent);
                var waiter = _coordinator.EnsureChapterAsync(2, token, live:true);
                var screen = Visible(rows[5]);
                Assert.False(waiter.IsCompleted);
                completed(2, Result(2), null);
                Assert.True(await waiter.WaitAsync(Timeout));
                Assert.Equal(Translation(5), await screen.WaitAsync(Timeout));
                Assert.False(token.IsCancellationRequested);
                Assert.Null(Read(rows[0]));
                Assert.Equal(50, Percent);
                completed(0, Result(0), null);
                Assert.Equal(100, Percent);
                completed(1, Result(1), null);
            });
        await Run(rows, live:true);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SameGroupJumpReusesEachChaptersOwnProgressWithoutRestarting()
    {
        var rows = Story(6).Select((row, i) => row with { Context = $"label:scene_{i/4}" }).ToArray();
        var started = new TaskCompletionSource<(Action<int,int> Report,
            Action<int,IReadOnlyList<string>?,string?> Complete, CancellationToken Token)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:async (_, _, completed, token, _, progress) =>
            {
                Interlocked.Increment(ref calls);
                started.TrySetResult((progress!, completed, token));
                await release.Task.WaitAsync(token);
            });
        _coordinator.FollowChapter(0);
        try
        {
            var group = await started.Task.WaitAsync(Timeout);
            group.Report(0, 1);
            group.Report(1, 2);
            Assert.Equal(25, Percent);
            _coordinator.FollowChapter(1);
            Assert.Equal(50, Percent);
            group.Report(0, 3);
            Assert.Equal(50, Percent);
            _coordinator.FollowChapter(0);
            Assert.Equal(75, Percent);
            group.Complete(0, Enumerable.Range(0, 4).Select(Translation).ToArray(), null);
            Assert.Equal(100, Percent);
            group.Report(1, 3);
            Assert.Equal(100, Percent);
            _coordinator.FollowChapter(1);
            Assert.Equal(75, Percent);
            _coordinator.FollowChapter(0);
            Assert.Null(Percent);
            _coordinator.FollowChapter(2);
            Assert.Equal(0, Percent);
            group.Complete(1, Enumerable.Range(4, 4).Select(Translation).ToArray(), null);
            Assert.Equal(0, Percent);
            group.Complete(2, null, "CHAPTER_LIMIT");
            Assert.Null(Percent);
            Assert.False(group.Token.IsCancellationRequested);
            Assert.Equal(1, calls);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task OnlyTheOwningLiveCatalogScanCanSwitchTheHud()
    {
        var rows = Story(2);
        using var owner = new CancellationTokenSource();
        using var obsolete = new CancellationTokenSource();
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:(_, _, completed, token, _, progress) =>
            {
                Assert.NotNull(progress);
                progress(1, 1);
                Assert.False(_coordinator.TryFocusActiveChapter(1, obsolete.Token));
                Assert.Equal(0, Percent);
                Assert.True(_coordinator.TryFocusActiveChapter(1, owner.Token));
                Assert.Equal(50, Percent);
                completed(0, Result(0), null);
                Assert.Equal(50, Percent);
                completed(1, Result(1), null);
                Assert.Equal(100, Percent);
                Assert.False(token.IsCancellationRequested);
                return Task.CompletedTask;
            });
        await Run(rows, owner.Token, live:true);
        Assert.False(_coordinator.TryFocusActiveChapter(0, owner.Token));
    }

    [Fact]
    public async Task AttachedProjectAnchorDisambiguatesALiveLineWithoutAnExactScriptLocation()
    {
        var rows = Story(2);
        rows[2] = rows[2] with { Text = rows[0].Text };
        using var owner = new CancellationTokenSource(Timeout);
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:async (_, _, completed, token, _, _) =>
            {
                _coordinator.TrackProjectChapter(1);
                Assert.True(_coordinator.TryFocusActiveChapter(1, owner.Token));
                var screen = _coordinator.RequestAsync("dialogue", rows[2].Text,
                    priority:TranslationCoordinator.RequestPriority.Live);
                Assert.False(token.IsCancellationRequested);
                completed(1, Result(1), null);
                Assert.Equal(Translation(2), await screen.WaitAsync(owner.Token));
                completed(0, Result(0), null);
            });
        await Run(rows, owner.Token, live:true);
        Assert.Equal(Translation(2), Read(rows[0]));
    }

    [Fact]
    public async Task AdvancingWithinAnAlreadySubmittedGroupDoesNotInterruptLaterPrefetch()
    {
        var rows = Story(34);
        var next = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int offset = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:async (inputs, _, completed, token, _, _) =>
            {
                if (offset > 0)
                {
                    next.TrySetResult(token);
                    await release.Task.WaitAsync(token);
                }
                for (int i = 0; i < inputs.Count; i++) completed(i, Result(offset++), null);
            });
        _coordinator.FollowChapter(0);
        try
        {
            var token = await next.Task.WaitAsync(Timeout);
            Assert.Equal(Translation(2), Read(rows[2]));
            _coordinator.FollowChapter(1);
            Assert.False(token.IsCancellationRequested);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ARejectedGroupDoesNotDiscardJobsDeferredByTheWireBudget()
    {
        const int size = 170;
        var rows = Story(size).Select((row, i) => row with {
            Context = $"label:scene_{i/size}", Text = row.Text + new string('x', 800) }).ToArray();
        int calls = 0;
        var finished = new List<int>();
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:(inputs, _, completed, _, _, _) =>
            {
                Assert.Equal(rows[calls * size].Text, Assert.Single(inputs).Texts[0]);
                if (++calls == 1) throw OfflineTranslationProvider.Failure("Rejected", "INPUT_LIMIT");
                completed(0, Enumerable.Range(size, size).Select(Translation).ToArray(), null);
                return Task.CompletedTask;
            });
        await _coordinator.RunCatalogGroupsAsync([0,1], [], false, (chapter, _) => finished.Add(chapter), default);
        Assert.Equal(2, calls);
        Assert.Equal(new[] { 0, 1 }, finished);
        Assert.Null(Read(rows[0]));
        Assert.Equal(Translation(size), Read(rows[size]));
    }

    [Fact]
    public async Task IndependentFailureAndMissingMarkersNeverPublishPartialChapters()
    {
        var rows = Story(4);
        rows[3] = rows[3] with { Text = "Where did [player] go?" };
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:(inputs, _, completed, _, _, _) =>
            {
                Assert.Equal(4, inputs.Count);
                Assert.Equal("Where did [V001] go?", inputs[1].Texts[1]);
                completed(3, Result(3), null);
                completed(1, [Translation(2), "他去哪了？"], null);
                completed(0, Result(0), null);
                completed(2, null, "CHAPTER_ALIGNMENT");
                return Task.CompletedTask;
            });
        await Run(rows);
        for (int i = 0; i < rows.Length; i++)
            Assert.Equal(i is >= 2 and <= 5 ? null : Translation(i), Read(rows[i]));
    }

    [Fact]
    public async Task CancellationKeepsOnlyVerifiedSiblingsAndCanResumeWithoutRepeatingThem()
    {
        var rows = Story(2);
        using var stop = new CancellationTokenSource();
        int calls = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:(inputs, _, completed, token, _, _) =>
            {
                if (++calls == 1)
                {
                    completed(1, Result(1), null);
                    stop.Cancel();
                    Assert.True(token.IsCancellationRequested);
                    completed(0, Result(0), null); // A response already in flight.
                }
                else
                {
                    Assert.Equal(rows[0].Text, Assert.Single(inputs).Texts[0]);
                    completed(0, Result(0), null);
                }
                return Task.CompletedTask;
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(rows, stop.Token, live:true));
        Assert.Null(Percent);
        Assert.Null(Read(rows[0]));
        Assert.Equal(Translation(3), Read(rows[3]));
        await Run(rows);
        Assert.Equal(2, calls);
        Assert.Equal(Translation(0), Read(rows[0]));
    }

    [Fact]
    public async Task UnrelatedLiveMissInterruptsSpeculationAndRequeuesOnlyUnfinishedChapters()
    {
        var rows = Story(3);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var until = new CancellationTokenSource(Timeout);
        int groups = 0, foreground = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submit:(texts, _, _, _, _) =>
            {
                foreground++;
                Assert.Equal(rows.Skip(4).Select(e => e.Text), texts);
                return Task.FromResult<IReadOnlyList<string>>(Result(2));
            },
            submitGroup:async (inputs, _, completed, token, _, _) =>
            {
                if (++groups == 1)
                {
                    Assert.Equal(2, inputs.Count);
                    completed(1, Result(1), null);
                    started.SetResult();
                    try { await Task.Delay(System.Threading.Timeout.Infinite, token); }
                    finally { completed(0, ["过期的译文。", "旧的译文。"], null); }
                }
                else
                {
                    Assert.Equal(rows[0].Text, Assert.Single(inputs).Texts[0]);
                    completed(0, Result(0), null);
                }
            });
        var run = _coordinator.RunCatalogGroupsAsync([0,1], [], true, (_,_) => { }, until.Token);
        try
        {
            await started.Task.WaitAsync(until.Token);
            Assert.Equal(Translation(4), await Visible(rows[4]).WaitAsync(until.Token));
            await run.WaitAsync(until.Token);
        }
        finally { until.Cancel(); }
        Assert.Equal(1, foreground);
        Assert.Equal(2, groups);
        for (int i = 0; i < rows.Length; i++) Assert.Equal(Translation(i), Read(rows[i]));
    }

    [Fact]
    public async Task UnstructuredUiUsesIndependentContextBatchesAndRestoresControlsInOrder()
    {
        var rows = Enumerable.Range(0, 49)
            .Select(i => new CatalogEntry("ui", $"Button {i}", "screen:menu", "game/screens.rpy", $"line:{i+1}"))
            .ToArray();
        rows[0] = rows[0] with { Text = "Gate I.\nHelp" };
        rows[24] = rows[24] with { Text = "Hello [player]" };
        int calls = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:(inputs, _, completed, _, _, _) =>
            {
                calls++;
                Assert.Equal(3, inputs.Count);
                Assert.Equal(new[] { 25, 24, 1 }, inputs.Select(i => i.Texts.Count));
                for (int i = inputs.Count - 1; i >= 0; i--)
                {
                    var batch = inputs[i];
                    Assert.Equal(batch.Texts.Count, batch.Contexts!.Count);
                    Assert.All(batch.Contexts, c => Assert.Equal("ui", c.Kind));
                    Assert.DoesNotContain(batch.Texts, text => text.Contains("[player]"));
                    completed(i, batch.Texts.Select(t => t switch
                    {
                        "Gate QX71." => "QX71号门",
                        "Help" => "帮助",
                        "Hello" => "你好",
                        _ => t.Replace("Button", "按钮")
                    }).ToArray(), null);
                }
                return Task.CompletedTask;
            });
        await Run(rows);
        Assert.Equal(1, calls);
        Assert.Equal("I号门\n帮助", Read(rows[0]));
        Assert.Equal("你好 [player]", Read(rows[24]));
        for (int i = 1; i < rows.Length; i++)
            if (i != 24) Assert.Equal($"按钮 {i}", Read(rows[i]));
    }

    private sealed class ApiStub : IGroupedTextAdapter
    {
        public readonly List<string[]> Calls = [];
        public Task<string> TranslateAsync(string text, string from, string to, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected single line.");
        public Task<string> TranslateGroupAsync(string data, string from, string to, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(data);
            var lines = doc.RootElement.GetProperty("lines");
            int chapter = Calls.Count;
            Calls.Add(lines.EnumerateArray().Select(r => r.GetProperty("text").GetString()!).ToArray());
            return Task.FromResult(JsonSerializer.Serialize(Result(chapter).Select((text, i) => new { id=i+1, text })));
        }
    }

    [Fact]
    public async Task ApiProviderStillSendsOneWholeChapterAtATime()
    {
        var adapter = new ApiStub();
        await using var api = new TranslationCoordinator(_cache,
            new ResilientTranslationProvider(new ApiTranslationProvider(adapter)), _settings);
        var rows = Story(2);
        api.AttachChapters(rows, _root, GameEngineKind.RenPy);
        Assert.False(api.CanGroupLocalWork);
        await TranslationRuntime.PretranslateProjectAsync(rows, api, _cache, _settings, null, default);
        Assert.Equal(2, adapter.Calls.Count);
        Assert.Equal(rows.Take(2).Select(e => e.Text), adapter.Calls[0]);
        Assert.Equal(rows.Skip(2).Select(e => e.Text), adapter.Calls[1]);
        for (int i = 0; i < rows.Length; i++) Assert.Equal(Translation(i), Read(rows[i]));
    }
}
