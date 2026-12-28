using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class OfflineChapterDiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("tl-offline-diagnostics-");
    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData("OFFLINE_OUTPUT_LIMIT","OUTPUT_LIMIT")]
    [InlineData("OFFLINE_CHAPTER_LIMIT","CHAPTER_LIMIT")]
    [InlineData("OFFLINE_PRIVATE_MESSAGE","CHAPTER_FAILED")]
    public void ProviderCodeIsNormalizedBeforeWhitelisting(string code, string expected)
    {
        Assert.Equal(expected,new OfflineChapterFailure(2, 40, code).Code);
    }

    [Theory]
    [InlineData("dialogue", "dialogue")]
    [InlineData("description", "description")]
    [InlineData("name", "name")]
    [InlineData("menu", "menu")]
    [InlineData("ui", "ui")]
    [InlineData("private plugin details", "other")]
    [InlineData(null, "other")]
    public void FailureCategoriesNeverExposeArbitraryKinds(string? raw, string expected) =>
        Assert.Equal(expected, OfflineFailureSummary.Category(raw));

    private static CatalogEntry Row(int line, int chapter, string text) =>
        new("dialogue", text, $"label:scene_{chapter}", "game/story.rpy", $"line:{line}")
        { StoryChapter = chapter };

    private async Task<OfflineFailureSummary?> Run(CatalogEntry[] rows, TranslationCoordinator.GroupSubmit? group,
        TranslationCoordinator.ChapterSubmit? submit = null, Action<TranslationCache>? seed = null)
    {
        var settings = new AppSettings { SourceLanguage = "en", TargetLanguage = "zh-CN", WorkerParallelism = 1 };
        var cache = new TranslationCache(Path.Combine(_folder.FullName, "translations.json"),
            new RenPyNativeTranslationStore(_folder.FullName, "en", "zh-CN"));
        seed?.Invoke(cache);
        // Only the supplied callbacks can submit a chapter. No installed runtime or game.
        await using var coordinator = new TranslationCoordinator(cache, new ResilientTranslationProvider(
            new OfflineTranslationProvider(Path.Combine(_folder.FullName, "no-runtime"))), settings);
        coordinator.AttachChapters(rows, _folder.FullName, GameEngineKind.RenPy, submit, group);
        OfflineFailureSummary? failure = null;
        await TranslationRuntime.PretranslateProjectAsync(rows, coordinator, cache, settings, null, default,
            reportFailure: summary => failure = summary);
        return failure;
    }

    [Theory]
    [InlineData("OUTPUT_LIMIT")]
    [InlineData("CHAPTER_LIMIT")]
    public async Task WorkerErrorUsesOriginalChapterNumberAndFullLengthButCountsOnlyMissingKeys(string code)
    {
        CatalogEntry[] rows = [Row(1, 1, "The first chapter is cached."),
            Row(2, 2, "The second chapter begins."), Row(3, 2, "A repeated line."), Row(4, 2, "A repeated line.")];
        var failure = await Run(rows, async (inputs, _, completed, token, _, _) =>
        {
            Assert.Equal(3, Assert.Single(inputs).Texts.Count);
            var frames = new Queue<string>([
                JsonSerializer.Serialize(new { id = "batch", type = "chapter", index = 0, error = code }),
                """{"id":"batch","type":"complete","cancelled":false}"""
            ]);
            await OfflineWorkerClient.ReadChaptersAsync("batch", [3],
                () => Task.FromResult(JsonDocument.Parse(frames.Dequeue())), completed, token);
        }, seed: cache =>
        {
            cache.Set("en", "zh-CN", "dialogue", rows[0].Text, "第一章已有缓存。");
            cache.Set("en", "zh-CN", "dialogue", rows[1].Text, "第二章开始了。");
        });
        Assert.NotNull(failure);
        Assert.Equal(1, failure.RemainingLines);
        var remaining = Assert.Single(failure.RemainingByKind!);
        Assert.Equal("dialogue", remaining.Key);
        Assert.Equal(1, remaining.Value);
        Assert.Equal(1, failure.FailedChapters);
        var issue = Assert.Single(failure.Chapters);
        Assert.Equal(2, issue.Chapter);
        Assert.Equal(3, issue.ChapterRows);
        Assert.Equal(code, issue.Code);
    }

    [Fact]
    public async Task SerialRejectionKeepsOnlyTypedCode()
    {
        var failure = await Run([Row(1, 1, "Synthetic source.")], null,
            (_, _, _, _, _) => throw new TranslationProviderException("private-detail", false, "OUTPUT_LIMIT"));
        Assert.NotNull(failure);
        Assert.Equal("OUTPUT_LIMIT", Assert.Single(failure.Chapters).Code);
        var json = JsonSerializer.Serialize(failure);
        Assert.DoesNotContain("private-detail", json);
        Assert.DoesNotContain("Synthetic", json);
    }

    [Fact]
    public async Task FinalVerificationRemovesFailuresResolvedByAnotherChapter()
    {
        var rows = new[] { Row(1, 1, "An overlapping line."), Row(2, 2, "An overlapping line."),
            Row(3, 2, "The final line.") };
        var result = await Run(rows, (items, _, complete, _, _, _) =>
        {
            Assert.Equal(2, items.Count);
            var failed = items[0].Texts.Count == 1 ? 0 : 1;
            complete(failed, null, "CHAPTER_LIMIT");
            complete(1 - failed, ["一行重复的文本。", "最后一句。"], null);
            return Task.CompletedTask;
        });
        Assert.Null(result);
    }

    [Fact]
    public async Task SummaryIsBoundedSortedAndNeverSerializesUnrecognizedProviderText()
    {
        var rows = Enumerable.Range(1, 5).Select(i => Row(i, i, $"Synthetic text number {i}.")).ToArray();
        var failure = await Run(rows, (items, _, complete, _, _, _) =>
        {
            for (var i = items.Count - 1; i >= 0; --i) complete(i, null, "private-detail");
            return Task.CompletedTask;
        });
        Assert.NotNull(failure);
        Assert.Equal(5, failure.FailedChapters);
        Assert.Equal(5, failure.RemainingByKind!["dialogue"]);
        Assert.Equal(failure.RemainingLines, failure.RemainingByKind.Values.Sum());
        Assert.Equal(new[] { 1, 2, 3 }, failure.Chapters.Select(x => x.Chapter));
        Assert.All(failure.Chapters, issue => Assert.Equal("CHAPTER_FAILED", issue.Code));
        Assert.DoesNotContain("private-detail", JsonSerializer.Serialize(failure));
    }

    private sealed class Session(OfflineTranslationSnapshot progress) : IOfflineProjectSession
    {
        public OfflineTranslationSnapshot Progress { get; private set; } = progress;
        public int CachedLines => 0;
        public void Detach() => Progress = Progress with { Failure = null };
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueRetainsEachTerminalDiagnosisBeforeDetachAndDoesNotLeakAcrossRetry(bool recovered)
    {
        var attempts = new List<OfflineProjectResult>();
        var success = new OfflineTranslationSnapshot(true, false, 1000, 1000, 0, false) { IsFinished = true };
        var queue = new OfflineProjectQueue();
        var call = 0;
        await queue.RunAsync([new GameProject { Id = "test" }], (_, _) =>
        {
            ++call;
            var issue = new OfflineChapterFailure(181, 374, call == 1 ? "OUTPUT_LIMIT" : "CHAPTER_LIMIT");
            var state = call == 2 && recovered ? success : success with
            {
                CompletedLines = 999, RemainingLines = 1, FailedLines = 1, HasError = true,
                Failure = new OfflineFailureSummary(1, 1, [issue])
            };
            return Task.FromResult<IOfflineProjectSession>(new Session(state));
        }, (_, _, _, _) => { }, attempts.Add, default);
        Assert.Equal(2, attempts.Count);
        Assert.Equal(OfflineProjectOutcome.Incomplete, attempts[0].Outcome);
        Assert.Equal(recovered ? OfflineProjectOutcome.Completed : OfflineProjectOutcome.Incomplete, attempts[1].Outcome);
        Assert.False(attempts[0].Retry);
        Assert.True(attempts[1].Retry);
        Assert.Equal("OUTPUT_LIMIT", Assert.Single(attempts[0].Failure!.Chapters).Code);
        if (recovered) Assert.Null(attempts[1].Failure);
        else
        {
            var second = Assert.Single(attempts[1].Failure!.Chapters);
            Assert.Equal(182, second.Chapter);
            Assert.Equal(374, second.ChapterRows);
            Assert.Equal("CHAPTER_LIMIT", second.Code);
        }
    }

    [Theory]
    [InlineData("zh-Hans", "输出", "容量")]
    [InlineData("zh-Hant", "輸出", "容量")]
    [InlineData("en", "output", "capacity")]
    public void DistinguishesLimitsInEachBundledLanguage(string language, string output, string capacity)
    {
        Assert.Contains(output, UiStrings.Translate(UiStrings.ChapterFailureReason("OUTPUT_LIMIT"), language));
        Assert.Contains(capacity, UiStrings.Translate(UiStrings.ChapterFailureReason("CHAPTER_LIMIT"), language));
        Assert.True(UiStrings.Contains("队列已重试一次"));
    }
}
