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

    [Fact]
    public async Task ControlOnlyValuesDoNotBlockTheUiAndLiteralStyleSuffixIsRetained()
    {
        CatalogEntry[] rows =
        [
            new("ui","{b}[score]{/b} / [max_score]","screen","game/screens.rpy","line:1"),
            new("ui","{size=20}{color=#abc}Score [score] today/color}{/size}","screen","game/screens.rpy","line:2")
        ];
        int calls=0;
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(inputs,_,complete,_,_,_) =>
        {
            ++calls;
            var input=Assert.Single(Assert.Single(inputs).Texts);
            Assert.DoesNotContain("color",input);
            complete(0,[input.Replace("Score","得分").Replace("today","今天")],null);
            return Task.CompletedTask;
        });
        await Run(rows);
        Assert.Equal(1,calls);
        Assert.Null(Read(rows[0]));
        Assert.Equal("{size=20}{color=#abc}得分 [score] 今天/color}{/size}",Read(rows[1]));
        Assert.Equal(1,_coordinator.TranslationGroups.Interface.Completed);
        Assert.Equal(0,_coordinator.TranslationGroups.Interface.Failed);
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedAndNativeRowsRemainInContextWithoutBecomingTranslationCandidates(bool liveSession)
    {
        var rows = Story(2).Select(row => row with { Context = "label:scene" }).ToArray();
        rows[0] = rows[0] with { Text = "Look at [player]." };
        rows[1] = rows[1] with { Text = "这句原本就是中文。" };
        rows[2] = rows[2] with { Text = "Look at [player]." };
        rows[3] = rows[3] with { Text = "Listen to [friend]." };
        _cache.Set("en", "zh-CN", "dialogue", rows[0].Text, "看看[player]。");
        int calls = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            rolling: (initial, _, complete, _, live, _, refill) =>
            {
                Assert.Equal(liveSession, live);
                Assert.Equal(1, ++calls);
                var chapter = Assert.Single(initial);
                Assert.Equal(new[] { 0, 1, 2 }, chapter.Known);
                Assert.Equal(new[] { "Look at [V001].", rows[1].Text, "Look at [V002].", "Listen to [V003]." },
                    chapter.Texts);
                // Neither the new worker's source echo nor a legacy worker's
                // bad translation of a cached row may replace the existing value.
                complete(0, [chapter.Texts[0], chapter.Texts[1], "错位[V009]", "听听[V003]怎么说。"], null);
                Assert.Null(refill(0));
                return Task.CompletedTask;
            });
        await Run(rows, live:liveSession);
        await Run(rows, live:liveSession);
        Assert.Equal(1, calls);
        Assert.Equal("看看[player]。", Read(rows[0]));
        Assert.Null(Read(rows[1]));
        Assert.Equal("听听[friend]怎么说。", Read(rows[3]));
    }

    [Fact]
    public async Task InvalidatedContextRejectsTheWholeChapterBeforePublishingNewRows()
    {
        var rows = Story(1);
        _cache.Set("en", "zh-CN", "dialogue", rows[1].Text, Translation(1));
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup: (inputs, _, complete, _, _, _) =>
            {
                var chapter = Assert.Single(inputs);
                Assert.Equal(new[] { 1 }, chapter.Known);
                Assert.True(_cache.Remove("en", "zh-CN", "dialogue", "", rows[1].Text));
                complete(0, [Translation(0), chapter.Texts[1]], null);
                return Task.CompletedTask;
            });
        await Run(rows, live:true);
        Assert.Null(Read(rows[0]));
        Assert.Null(Read(rows[1]));
        Assert.Null(Percent);
    }

    [Fact]
    public async Task RollingRefillUsesNewCacheHitsThatArrivedAfterScheduling()
    {
        var rows = Story(33);
        rows[64] = rows[64] with { Text = rows[0].Text };
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            rolling: (initial, _, complete, _, _, _, refill) =>
            {
                Assert.Equal(32, initial.Count);
                Assert.Null(initial[0].Known);
                complete(0, Result(0), null);
                var extra = refill(0)!;
                Assert.Equal(new[] { 0 }, extra.Known);
                Assert.Equal(rows[0].Text, extra.Texts[0]);
                complete(0, [extra.Texts[0], Translation(65)], null);
                Assert.Null(refill(0));
                for (int i = 1; i < initial.Count; i++) complete(i, Result(i), null);
                return Task.CompletedTask;
            });
        await Run(rows);
        Assert.Equal(Translation(0), Read(rows[64]));
        Assert.Equal(Translation(65), Read(rows[65]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncachedLengthDoesNotChangeChapterOrLineOrder(bool liveSession)
    {
        int[] lengths = [0, 0, 2400, 2400, 800, 0, 2400, 0];
        var rows = Story(lengths.Length);
        for (int n = 0; n < lengths.Length; n++)
            rows[n*2] = rows[n*2] with { Text = rows[n*2].Text + new string('x', lengths[n]) };
        _cache.Set("en", "zh-CN", "dialogue", rows[4].Text, "这行已有校订。");
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            rolling: (initial, _, complete, _, live, _, _) =>
            {
                Assert.Equal(liveSession, live);
                var order = initial.Select(input => Array.FindIndex(rows, e => e.Text == input.Texts[0]) / 2).ToArray();
                Assert.Equal(Enumerable.Range(0, lengths.Length), order);
                Assert.Equal(new[] { 0 }, initial[2].Known);
                for (int i = 0; i < order.Length; i++)
                {
                    int n = order[i];
                    Assert.Equal(rows[2*n+1].Text, initial[i].Texts[1]);
                    complete(i, Result(n), null);
                }
                return Task.CompletedTask;
            });
        await Run(rows, live:liveSession);
        Assert.Equal("这行已有校订。", Read(rows[4]));
        for (int i = 1; i < rows.Length; i += 2) Assert.Equal(Translation(i), Read(rows[i]));
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollingSubmissionFollowsSourceOrderEvenWhenShortSlotsFinishFirst(bool liveSession)
    {
        int[] sizes = [200, 2, 20, 100];
        var chapters = Enumerable.Range(0, 128).Select(n => Enumerable.Range(0, sizes[n % 4])
            .Select(i => new CatalogEntry("dialogue", $"The story continues on page {n} line {i}.",
                $"label:scene_{n}", "game/story.rpy", $"line:{n*200+i+1}")).ToArray()).ToArray();
        var rows = chapters.SelectMany(c => c).ToArray();
        var finished = new HashSet<int>();
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            rolling: (initial, _, complete, _, live, _, refill) =>
            {
                Assert.Equal(liveSession, live);
                Assert.Equal(32, initial.Count);
                for (int n = 0; n < initial.Count; n++)
                    Assert.Equal(chapters[n].Select(row => row.Text), initial[n].Texts);
                // Keep the first (long) chapter in flight while one short
                // slot is reused repeatedly for the next intact chapter.
                for (int n = initial.Count; n < chapters.Length; n++)
                {
                    complete(1, null, "test rejection");
                    var next = refill(1);
                    Assert.NotNull(next);
                    Assert.Equal(chapters[n].Select(row => row.Text), next.Texts);
                }
                complete(1, null, "test rejection");
                Assert.Null(refill(1));
                for (int slot = 0; slot < initial.Count; slot++)
                    if (slot != 1) complete(slot, null, "test rejection");
                return Task.CompletedTask;
            });
        await _coordinator.RunCatalogGroupsAsync(Enumerable.Range(0, 128), [], liveSession,
            (n, _) => Assert.True(finished.Add(n)), default);
        Assert.Equal(128, finished.Count);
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
                // The HUD starts fading on commit. Check it before yielding to the visible waiter.
                Assert.Equal(100, Percent);
                Assert.Equal(Translation(64), await visible.WaitAsync(until.Token));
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
        await Run(Enumerable.Reverse(rows).ToArray());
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
    public async Task LiveJumpToUnsentChapterBeyondTheWireBudgetStillPreempts()
    {
        var rows = Story(4);
        // Only one of these two chapters can fit alongside the live head.
        rows[4] = rows[4] with { Text = rows[4].Text + new string('a', 110_000) };
        rows[6] = rows[6] with { Text = rows[6].Text + new string('b', 160_000) };
        var first = new TaskCompletionSource<(string[] Texts, CancellationToken Token)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:async (inputs, _, _, token, _, _) =>
            {
                if (!first.TrySetResult((inputs.Select(i => i.Texts[0]).ToArray(), token)))
                    next.TrySetResult(inputs[0].Texts[0]);
                await Task.Delay(System.Threading.Timeout.Infinite, token);
            });
        try
        {
            _coordinator.FollowChapter(0);
            var initial = await first.Task.WaitAsync(Timeout);
            Assert.Equal(new[] { rows[0].Text, rows[2].Text, rows[4].Text }, initial.Texts);
            _coordinator.FollowChapter(3);
            Assert.Equal(rows[6].Text, await next.Task.WaitAsync(Timeout));
            Assert.True(initial.Token.IsCancellationRequested);
            Assert.Null(Read(rows[4]));
        }
        finally { _coordinator.FollowChapter(-1); }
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogSubmitsOneRoleAtATimeThenNaturallyOrderedChaptersWithTheirChoices(bool liveSession)
    {
        _settings.SequentialTranslation=false;
        CatalogEntry[] rows =
        [
            new("dialogue", "Last chapter.", "label:ending", "game/ep10.rpy", "line:1"),
            new("script", "Collect the parcel.", "tip", "game/hints.rpy", "line:9"),
            new("dialogue", "See you later.", "label:station", "game/ep2.rpy", "line:10"),
            new("name", "Alice", "character", "game/cast.rpy", "line:7"),
            new("ui", "Settings", "screen:main", "game/screens.rpy", "line:1"),
            new("menu", "Wait here", "label:station", "game/ep2.rpy", "line:5"),
            new("menu", "Start game", "screen:main", "game/screens.rpy", "line:2"),
            new("dialogue", "The train leaves soon.", "label:station", "game/ep2.rpy", "line:2"),
            new("menu", "Quit game", "screen:main", "game/screens.rpy", "line:3"),
        ];
        var phases = new List<OfflineChapterInput[]>();
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy,
            submitGroup:(inputs, _, completed, _, live, _) =>
            {
                Assert.Equal(liveSession, live);
                phases.Add(inputs.ToArray());
                for (var slot = inputs.Count - 1; slot >= 0; slot--)
                    completed(slot, inputs[slot].Texts.Select(_ => "测试").ToArray(), null);
                return Task.CompletedTask;
            });
        await Run(rows, live:liveSession);

        Assert.Equal(5, phases.Count);
        var kinds = new[] { "menu", "ui", "name", "other" };
        for (int i = 0; i < kinds.Length; i++)
        {
            var batch = Assert.Single(phases[i]);
            Assert.Equal(batch.Texts.Count, batch.Contexts!.Count);
            Assert.All(batch.Contexts, context => Assert.Equal(kinds[i], context.Kind));
        }
        Assert.Equal(new[] { "Start game", "Quit game" }, phases[0][0].Texts);
        Assert.Equal(2, phases[4].Length);
        Assert.All(phases[4], chapter => Assert.Null(chapter.Contexts));
        Assert.Equal(new[] { "The train leaves soon.", "Wait here", "See you later." }, phases[4][0].Texts);
        Assert.Equal("Last chapter.", Assert.Single(phases[4][1].Texts));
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
                Assert.Equal(new[] { 24, 24, 1 }, inputs.Select(i => i.Texts.Count));
                for (int i = inputs.Count - 1; i >= 0; i--)
                {
                    var batch = inputs[i];
                    Assert.Equal(batch.Texts.Count, batch.Contexts!.Count);
                    Assert.All(batch.Contexts, c => Assert.Equal("ui", c.Kind));
                    Assert.DoesNotContain(batch.Texts, text => text.Contains("[player]"));
                    completed(i, batch.Texts.Select(t => t switch
                    {
                        "Gate QX71.[V001]Help" => "QX71号门[V001]帮助",
                        "Hello [V001]" => "你好 [V001]",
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

    [Fact]
    public async Task UiVariablesNeverSplitSharedPrefixesOrPossessivesIntoSeparateRows()
    {
        var rows = Enumerable.Range(0,24).Select(i => new CatalogEntry("ui",
            i<2 ? $"Label {i}" : $"At night, open [player{i}]'s locker {i}.",
            "compiled-marked","game/screens.rpyc",$"pickle@0x{i:X}")).ToArray();
        int calls=0;
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,
            submitGroup:(inputs,_,completed,_,_,_)=>
            {
                calls++;
                var batch=Assert.Single(inputs);
                Assert.Equal(24,batch.Texts.Count);
                Assert.Equal(24,batch.Contexts!.Count);
                Assert.DoesNotContain("player",OfflineWorkerClient.EncodeChapters("x",inputs,_settings,false));
                var reply=batch.Texts.Select((text,i)=>
                {
                    if (i<2) return $"标签 {i}";
                    var id=FormattableString.Invariant($"[V{i-1:D3}]");
                    Assert.Equal($"At night, open {id}'s locker {i}.",text);
                    return $"晚上打开{id}的储物柜 {i}。";
                }).ToArray();
                completed(0,reply,null);
                return Task.CompletedTask;
            });
        await Run(rows);
        Assert.Equal(1,calls);
        Assert.Equal(24,_cache.Count);
        for (int i=2;i<24;i++) Assert.Equal($"晚上打开[player{i}]的储物柜 {i}。",Read(rows[i]));
    }

    [Fact]
    public async Task GroupedUiKeepsNewlinesLocationCodesAndLongTextTogether()
    {
        string longer=string.Join(" ",Enumerable.Repeat("Every key has a different color.",17));
        var source=new[] {"Gate I\nHelp [name]", "At {i}dawn{/i}, call [guide].", longer,
            "[who]", "{u}", "{i}{/i}", "[missing", new string('x',1001), "Back"};
        var rows=source.Select((s,i)=>new CatalogEntry("ui",s,"compiled-marked","game/screens.rpyc",$"pickle@0x{i:X}")).ToArray();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,
            submitGroup:(inputs,_,complete,_,_,_)=>
            {
                var batch=Assert.Single(inputs);
                Assert.Equal(new[]{"Gate QX71[V001]Help [V002]","At [V003]dawn[V004], call [V005].",longer,"Back"},batch.Texts);
                complete(0,["QX71号门[V001]帮助 [V002]","在[V003]黎明[V004]呼叫[V005]。","每把钥匙颜色不同。","返回"],null);
                return Task.CompletedTask;
            });
        await Run(rows);
        Assert.Equal("I号门\n帮助 [name]",Read(rows[0]));
        Assert.Equal("在{i}黎明{/i}呼叫[guide]。",Read(rows[1]));
        Assert.Equal("每把钥匙颜色不同。",Read(rows[2]));
        for(int i=3;i<8;i++) Assert.Null(Read(rows[i]));
        Assert.Equal("返回",Read(rows[8]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamagedUiMasksAreNeverReassignedToAnotherItem(bool sequential)
    {
        _settings.SequentialTranslation=sequential;
        int calls=0;
        var bad = new[] { "缺失", "重复[V002][V002]", "错误[V004]", "损坏[V004]{nw}",
            "原始[V005][player]", "损坏[V006] __RPT_9999__", "损坏[V007]【Ｖ００７】",
            "损坏[V008] V008", "换行[V009]\n额外", "文字[V010]QX71", "[V011]", "", "交换[V014][V013]" };
        var rows=bad.Select((_,i)=>new CatalogEntry("ui", $"Read [section{i}]"+(i==12 ? " with [friend]" : ""),
            "compiled-marked","game/screens.rpyc",$"pickle@0x{i:X}"))
            .Append(new CatalogEntry("ui","Check Gate B","compiled-marked","game/screens.rpyc","pickle@0xD"))
            .Append(new CatalogEntry("ui","Keep [title]","compiled-marked","game/screens.rpyc","pickle@0xE")).ToArray();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,
            submitGroup:(inputs,_,complete,_,_,_)=>
            {
                if (++calls>1)
                {
                    Assert.True(sequential);
                    Assert.Equal(rows.Length-1,inputs.Sum(i=>i.Texts.Count));
                    for (int i=0;i<inputs.Count;i++)
                    {
                        Assert.DoesNotContain(inputs[i].Texts,t=>t.StartsWith("Keep "));
                        complete(i,inputs[i].Texts.Select(_=>"破损[V999]").ToArray(),null);
                    }
                    return Task.CompletedTask;
                }
                var batch=Assert.Single(inputs);
                Assert.Equal(rows.Length,batch.Texts.Count);
                Assert.Equal("Check Gate QX71",batch.Texts[^2]);
                Assert.Equal("Keep [V015]",batch.Texts[^1]);
                complete(0,[..bad,"检查大门","保留[V015]"],null);
                return Task.CompletedTask;
            });
        await Run(rows);
        Assert.Equal(sequential ? 2 : 1,calls);
        Assert.Equal(1,_cache.Count);
        Assert.Equal("保留[title]",Read(rows[^1]));
    }

    [Fact]
    public async Task PureControlUiNeverStartsGeneration()
    {
        var rows = new[] {"[Skip()]", "{i}{/i}", "[x] [y]", "{w=0.2}"}
            .Select((s,i)=>new CatalogEntry("ui",s,"compiled-marked","game/screens.rpyc",$"pickle@0x{i:X}")).ToArray();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,
            submitGroup:(_,_,_,_,_,_)=>throw new InvalidOperationException("Pure control job reached generation."));
        await Run(rows);
        Assert.Equal(0,_cache.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyWholeBalancedUiStylesCanBypassGeneration(bool sequential)
    {
        _settings.SequentialTranslation=sequential;
        int calls=0;
        var originals = new[] {
            "{size=-5}{color=#DBCD21}Select [friend] now{/color}{/size}",
            "{b}Gate I{/b}", "{u}Left{/u} and {u}right{/u}",
            "{size=24}Check {i}both{/i} sides{/size}", "{color=[theme]}Exit{/color}",
            "{a=journal}Journal{/a}", "{color=#fff}Wait{w}{/color}",
            "{i}{b}Mismatched{/i}{/b}", "{b}[player]{/b}", "{i}Reject extras{/i}" };
        var rows=originals.Select((s,i)=>new CatalogEntry("ui",s,"compiled-marked","game/screens.rpyc",$"pickle@0x{i:X}")).ToArray();
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,
            submitGroup:(inputs,_,complete,_,_,_)=>
            {
                var batch=Assert.Single(inputs);
                if (++calls>1)
                {
                    Assert.True(sequential);
                    Assert.Equal(2,batch.Texts.Count);
                    Assert.Contains("Mismatched",batch.Texts[0]);
                    Assert.Equal("Reject extras",batch.Texts[1]);
                    complete(0,["", "[V999]多余的标记"],null);
                    return Task.CompletedTask;
                }
                Assert.Equal(new[] {
                    "Select [V003] now", "Gate QX71", "[V008]Left[V009] and [V010]right[V011]",
                    "Check [V013]both[V014] sides", "[V016]Exit[V017]", "[V018]Journal[V019]",
                    "[V020]Wait[V021][V022]", "[V023][V024]Mismatched[V025][V026]", "Reject extras" },batch.Texts);
                complete(0,["立即选择[V003]", "QX71号门", "[V008]左[V009]和[V010]右[V011]",
                    "检查[V013]两[V014]侧", "[V016]退出[V017]", "[V018]日志[V019]",
                    "[V020]等待[V021][V022]", "", "[V030]多余的标记[V031]"],null);
                return Task.CompletedTask;
            });
        await Run(rows);
        Assert.Equal(sequential ? 2 : 1,calls);
        Assert.Equal("{size=-5}{color=#DBCD21}立即选择[friend]{/color}{/size}",Read(rows[0]));
        Assert.Equal("{b}I号门{/b}",Read(rows[1]));
        Assert.Equal("{u}左{/u}和{u}右{/u}",Read(rows[2]));
        Assert.Equal("{size=24}检查{i}两{/i}侧{/size}",Read(rows[3]));
        Assert.Equal("{color=[theme]}退出{/color}",Read(rows[4]));
        Assert.Equal("{a=journal}日志{/a}",Read(rows[5]));
        Assert.Equal("{color=#fff}等待{w}{/color}",Read(rows[6]));
        Assert.Null(Read(rows[7]));
        Assert.Null(Read(rows[8]));
        Assert.Null(Read(rows[9]));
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
