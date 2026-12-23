using System.Collections.Concurrent;

namespace TranslatorLab.App.Tests;

public sealed class ChapterSubmissionTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-chapters-").FullName;
    private readonly AppSettings _settings = new() { SourceLanguage = "en", TargetLanguage = "zh-CN",
        PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt3", WorkerParallelism = 1 };
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _coordinator;

    public ChapterSubmissionTests()
    {
        _cache = new TranslationCache(Path.Combine(_root, "translations.json"),
            new RenPyNativeTranslationStore(_root, "en", "zh-CN"));
        _coordinator = new TranslationCoordinator(_cache, new ResilientTranslationProvider(new OfflineTranslationProvider()), _settings);
    }

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root, recursive: true);
    }

    private static CatalogEntry Row(int line, string text, string label = "start") =>
        new("dialogue", text, "label:" + label, "game/day.rpy", "line:" + line);
    private string? Read(string text) =>
        _cache.TryGet("en", "zh-CN", "dialogue", "", text, out var value) ? value : null;
    private int? Percent => ChapterProgress.Read(_root, Environment.TickCount64)?.Percent;
    private static IReadOnlyList<string> Translate(IReadOnlyList<string> lines) =>
        lines.Select((_,i) => "译文第" + (i+1) + "句。").ToArray();

    [Fact]
    public async Task OfflineMaintainsOrderRepeatsAndCachedContextWithoutSendingAnySubsets()
    {
        var rows = Enumerable.Range(1, 311).Select(i => Row(i, i is 5 or 210 ? "Yes, I will." : $"The character says {i}."))
            .Append(Row(400,"The next morning.","morning")).Reverse().ToArray();
        var calls = new List<string[]>();
        _cache.Set("en", "zh-CN", "dialogue", "The character says 1.", "手动校订");
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy, (input, terms, settings, progress, token) =>
        {
            Assert.Equal(0, Percent);
            calls.Add(input.ToArray());
            progress(input.Count/2);
            if (input.Count > 1) Assert.InRange(Percent!.Value, 49, 50);
            return Task.FromResult(Translate(input));
        });
        await TranslationRuntime.PretranslateProjectAsync(rows, _coordinator, _cache, _settings, null, default);
        Assert.Equal(2, calls.Count);
        Assert.Equal(311, calls[0].Length);
        Assert.Equal("The character says 1.", calls[0][0]);
        Assert.Equal(calls[0][4], calls[0][209]);
        Assert.Equal("The next morning.", Assert.Single(calls[1]));
        Assert.Equal("手动校订", Read("The character says 1."));
        Assert.Equal("译文第311句。", Read("The character says 311."));
        await TranslationRuntime.PretranslateProjectAsync(rows, _coordinator, _cache, _settings, null, default);
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task LiveMissAndOfflineWaitForOneWholeChapterAndRestoreControls()
    {
        var rows = new[] { Row(10,"The door is open."), Row(20,"{color=#aaa}Hello [player]!{/color}\nWait.") };
        int calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy, async (input, terms, settings, progress, token) =>
        {
            Interlocked.Increment(ref calls);
            Assert.Equal(2, input.Count);
            Assert.Equal("[V001]Hello [V002]![V003][V004]Wait.", input[1]);
            started.SetResult();
            await release.Task.WaitAsync(token);
            return ["门开着。", "[V001]你好 [V002]！[V003][V004]等等。"];
        });
        var live = _coordinator.RequestWithState("dialogue", rows[1].Text, nodeId:"runtime-template:line:20",
            branchPath:rows[1].Source, priority:TranslationCoordinator.RequestPriority.Live).Completion;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var offline = _coordinator.EnsureChapterAsync(0,default);
        release.SetResult();
        Assert.Equal("{color=#aaa}你好 [player]！{/color}\n等等。",await live.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.True(await offline);
        Assert.Equal("门开着。", Read(rows[0].Text));
        Assert.Equal(1,calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("damage")]
    [InlineData("extra")]
    public async Task MalformedChapterNeverPublishesAPrefixOrRetriesSingleLines(string reason)
    {
        var rows = new[] { Row(1,"A good day."), Row(2,"[friend] is here.") };
        int calls = 0;
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy, (input, terms, settings, progress, token) =>
        {
            calls++;
            Assert.Equal(2, input.Count);
            progress(1);
            return Task.FromResult<IReadOnlyList<string>>(reason switch
            {
                "missing" => ["好天气。"],
                "damage" => ["好天气。","[V002]来了。"],
                _ => ["好天气。","[V001]来了。","多余。"]
            });
        });
        Assert.False(await _coordinator.EnsureChapterAsync(0,default));
        Assert.False(await _coordinator.EnsureChapterAsync(0,default));
        Assert.Null(Percent);
        Assert.Null(Read(rows[0].Text));
        Assert.Null(Read(rows[1].Text));
        Assert.Equal(1,calls);
    }

    [Fact]
    public async Task LiveWalkSkipsCompleteChaptersThenResetsTheRingForEachNewChapter()
    {
        var rows = new[] { Row(1,"Already done."), Row(2,"Part two.","two"), Row(3,"Part three.","three") };
        _cache.Set("en","zh-CN","dialogue",rows[0].Text,"已经完成。");
        var calls = new ConcurrentQueue<(string Text,int? Percent)>();
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy, (input, terms, settings, progress, token) =>
        {
            calls.Enqueue((input.Single(), Percent));
            return Task.FromResult(Translate(input));
        });
        _coordinator.FollowChapter(0);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Read(rows[2].Text) is null) await Task.Delay(10, limit.Token);
        Assert.Equal(new[] { ("Part two.", (int?)0), ("Part three.", (int?)0) }, calls.ToArray());
        Assert.Equal(100,Percent);
    }

    [Fact]
    public async Task FocusSwitchCancelsPreviousChapterWithoutPublishingItsResult()
    {
        var rows = new[] { Row(1,"The first scene."), Row(2,"A different scene.","other") };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,async (input,terms,settings,progress,token) =>
        {
            if (input[0] == rows[0].Text)
            {
                entered.SetResult();
                using var registration = token.Register(() => cancelled.TrySetResult());
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(4));
            }
            return Translate(input);
        });
        _coordinator.FollowChapter(0);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        _coordinator.FollowChapter(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (Read(rows[1].Text) is null) await Task.Delay(10, timeout.Token);
        Assert.True(cancelled.Task.IsCompletedSuccessfully);
        Assert.Null(Read(rows[0].Text));
    }
}