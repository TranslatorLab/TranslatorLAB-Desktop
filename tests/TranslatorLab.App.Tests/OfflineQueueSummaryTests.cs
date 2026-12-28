namespace TranslatorLab.App.Tests;

public sealed class OfflineQueueSummaryTests
{
    private static GameProject Game(string id, string name = "Game") =>
        new() { Id = id, DisplayName = name, ExecutablePath = @"C:\private\test.exe" };

    private sealed class Pass(int done) : IOfflineProjectSession
    {
        public int CachedLines => 0;
        public OfflineTranslationSnapshot Progress => new(true, false, 10, done, 10 - done, false)
        {
            IsFinished = true, HasError = done < 10, FailedLines = 10 - done,
            Failure = done < 10 ? new(10 - done, 0, []) : null
        };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task QueueUsesLastResultAndItsOwnCountersIncludingPreflightFailures()
    {
        var games = new[] { Game("a"), Game("b"), Game("c"), Game("d"), Game("e", "Unique") };
        var summary = new OfflineQueueSummary<OfflineProjectResult>();
        summary.Reset(games);
        var queue = new OfflineProjectQueue { OnProgress = summary.Progress };
        bool retry = false;
        await queue.RunAsync(games, (game, _) => Task.FromResult<IOfflineProjectSession>(game.Id switch
        {
            "a" when !retry => new Pass(9),
            "b" when !retry => new Pass(8),
            "b" => throw new MissingOfflineGameException(),
            "c" => throw new UnityCrashHandlerException(),
            "d" => throw new OfflineLiveOnlyException("unavailable"),
            _ => new Pass(10)
        }), (game, again, _, _) =>
        {
            retry = again;
            summary.Begin(game);
        }, result => summary.End(result.Project.Id, result), default);

        var rows = summary.Snapshot(games);
        Assert.Equal(games.Select(game => game.Id), rows.Select(row => row.Id));
        Assert.Equal(new[] { 2, 2, 2, 2, 1 }, rows.Select(row => row.Attempts));
        Assert.Equal(5, summary.Results.Length);
        Assert.Equal(2, summary.Results.Count(item => item.Outcome == OfflineProjectOutcome.Completed));
        Assert.Equal((10, 10), (rows[0].Completed, rows[0].Total));
        Assert.Null(rows[0].Result!.Failure);
        Assert.Equal((0, 0), (rows[1].Completed, rows[1].Total));
        Assert.Equal(OfflineFaultStage.MissingGame, rows[1].Result!.FaultStage);
        Assert.Equal(OfflineFaultStage.UnityCrashHandler, rows[2].Result!.FaultStage);
        Assert.Equal(OfflineFaultStage.LiveOnly, rows[3].Result!.FaultStage);
        Assert.Equal("Unique", rows[4].DisplayName);
        Assert.Equal(5, rows.Select(row => row.DisplayName).Distinct().Count());
    }

    [Fact]
    public void PendingPromotionsAndDuplicateLabelsStayDistinctWithoutPathsOrStaleCounters()
    {
        var first = Game("12345678aaaa00000000000000000000");
        var other = Game("12345678bbbb00000000000000000000", "game");
        var promoted = Game("ff", "Next");
        var summary = new OfflineQueueSummary<OfflineProjectResult>();
        summary.Reset([first, other]);
        summary.Begin(first);
        summary.Progress(new(true, false, 100, 11, 89, false));
        var rows = summary.Snapshot([other, first, promoted]);
        Assert.Equal(3, rows.Length);
        Assert.Equal("Game [12345678aaaa]", rows[0].DisplayName);
        Assert.Equal("game [12345678bbbb]", rows[1].DisplayName);
        Assert.Equal(1, rows[0].Attempts);
        Assert.Equal((11, 100), (rows[0].Completed, rows[0].Total));
        Assert.All(rows.Skip(1), item => { Assert.Null(item.Result); Assert.Equal(0, item.Attempts); });
        Assert.DoesNotContain("private", string.Join(" ", rows.Select(row => row.DisplayName)));
        summary.End(first.Id, new(first, false, OfflineProjectOutcome.Stopped));
        Assert.Equal(OfflineProjectOutcome.Stopped, Assert.Single(summary.Results).Outcome);
        Assert.Null(rows[0].Result);
        summary.Reset([promoted]);
        var next = Assert.Single(summary.Snapshot([]));
        Assert.Equal(0, next.Attempts);
        Assert.Empty(summary.Results);
    }

    [Fact]
    public void FullLibraryCountsSixtyTwoMissingFilesOnlyOnceEach()
    {
        var games = Enumerable.Range(0, 185).Select(i => Game($"{i:x8}112233445566778899aabbcc")).ToArray();
        var summary = new OfflineQueueSummary<OfflineProjectResult>();
        summary.Reset(games);
        foreach (var game in games)
        {
            summary.Begin(game);
            summary.End(game.Id, new(game, false, OfflineProjectOutcome.Failed));
        }
        foreach (var (game, index) in games.Select((game, i) => (game, i)))
        {
            summary.Begin(game);
            summary.End(game.Id, index < 62
                ? new(game, true, OfflineProjectOutcome.Failed) { FaultStage = OfflineFaultStage.MissingGame }
                : new(game, true, OfflineProjectOutcome.Cached));
        }
        var rows = summary.Snapshot(games);
        Assert.Equal(185, rows.Length);
        Assert.Equal(185, rows.Select(row => row.DisplayName).Distinct().Count());
        Assert.Equal(62, summary.Results.Count(item => item.FaultStage == OfflineFaultStage.MissingGame));
        Assert.All(rows, row => Assert.Equal(2, row.Attempts));
    }

    [Fact]
    public void DetailLabelsUseAllBuiltInLanguages()
    {
        foreach (var key in new[] { "等待队列重试", "待处理", "未处理", "尝试 {0} 次", "已翻译 {0:N0}/{1:N0} 行" })
        {
            Assert.True(UiStrings.Contains(key));
            Assert.NotEqual(key, UiStrings.Translate(key, "en"));
            Assert.NotEqual(key, UiStrings.Translate(key, "zh-Hant"));
        }
    }
}
