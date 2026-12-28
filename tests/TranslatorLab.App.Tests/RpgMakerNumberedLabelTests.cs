namespace TranslatorLab.App.Tests;

public sealed class RpgMakerNumberedLabelTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-numbered-").FullName;
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _owner;

    public RpgMakerNumberedLabelTests()
    {
        _cache = new TranslationCache(Path.Combine(_root, "translations.json"), repairRpgMakerText: true);
        _owner = new TranslationCoordinator(_cache, new OfflineTranslationProvider(Path.Combine(_root, "no-runtime")),
            new AppSettings { SourceLanguage = "auto", TargetLanguage = "zh-CN", PrimaryTranslationEngine = "offline",
                OfflineTranslationModel = "hy-mt3", SequentialTranslation = true, WorkerParallelism = 1 });
    }

    public async ValueTask DisposeAsync()
    {
        await _owner.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root, recursive: true);
    }

    private async Task Check(string[] originals, string[] prompts, string[] answers, string[]? expected,
        GameEngineKind engine = GameEngineKind.RpgMakerMv)
    {
        var rows = originals.Select((text, i) => new CatalogEntry("dialogue", text, "event:show-text",
            "www/data/Map002.json", $"$.events[1].pages[0].list[{i}].parameters[0]")).ToArray();
        int calls = 0;
        _owner.AttachChapters(rows, _root, engine, submitGroup:(inputs, _, finish, _, _, _) =>
        {
            calls++;
            var request = Assert.Single(inputs);
            Assert.Equal(prompts, request.Texts);
            finish(0, answers, null);
            return Task.CompletedTask;
        });
        await _owner.RunCatalogGroupsAsync([0], [], false, (_, _) => { }, default);
        Assert.Equal(1, calls);
        for (int i = 0; i < rows.Length; i++)
        {
            bool found = _cache.TryGet("auto", "zh-CN", "dialogue", "", originals[i], out var text);
            Assert.Equal(expected != null, found);
            if (expected != null) Assert.Equal(expected[i], text);
        }
    }

    [Theory]
    [InlineData((int)GameEngineKind.RpgMakerMv)]
    [InlineData((int)GameEngineKind.RpgMakerMz)]
    public Task NumberAndStyleStayWithEachOccurrence(int engine) => Check(
        [@"\C[18]♥label1♥\C[0]", @"\C[12]♥label2♥\C[0]",
            "[WX B-Story ③-2]", "[Extra B Story-EX]"],
        ["label", "label", "Story", "Extra B Story"],
        ["标记", "标记", "剧情", "追加B剧情"],
        [@"\C[18]♥标记1♥\C[0]", @"\C[12]♥标记2♥\C[0]",
            "[WX B-剧情 ③-2]", "[追加B剧情-EX]"], (GameEngineKind)engine);

    [Fact]
    public Task PlainSeriesKeepsEachCounter() => Check(
        ["Quest Log 8", "Quest Log 9"], ["Quest Log", "Quest Log"], ["任务日志", "任务日志"],
        ["任务日志 8", "任务日志 9"]);

    [Fact]
    public Task MixedDialogueDoesNotSplitNamesEvenWhenTheCountersChange() => Check(
        ["Mira Wells 1", "Mira Wells 2", "Hello!"], ["Mira Wells 1", "Mira Wells 2", "Hello!"],
        ["米拉 1", "米拉 2", "你好！"], ["米拉 1", "米拉 2", "你好！"]);

    [Fact]
    public Task EmbeddedNamesKeepAcronymsInOrderedSlots() => Check(
        ["Unlock [XP B Story 2-3]?", "Open [XP Special B Story-EX]?", @"Found \V[3]!"],
        ["Unlock [V001]Story[V002]?", "Open [V003]Special[V004]Story[V005]?", "Found [V006]!"],
        ["解锁[V001]剧情[V002]吗？", "打开[V003]特别[V004]剧情[V005]？", "找到[V006]！"],
        ["解锁[XP B 剧情 2-3]吗？", "打开[XP 特别 B 剧情-EX]？", @"找到\V[3]！"]);

    [Theory]
    [InlineData("Story")]
    [InlineData("剧情2")]
    [InlineData("剧情♥")]
    [InlineData("剧情[V001]")]
    [InlineData("剧情 Story")]
    public Task InvalidLabelRejectsWholeChapter(string value) => Check(
        ["Hello.", "[WX B-Story ③-2]"], ["Hello.", "Story"], ["你好。", value], null);

    [Theory]
    [InlineData("解锁[V001]Story[V002]吗？")]
    [InlineData("解锁[V001][V002]吗？")]
    [InlineData("解锁[V002]剧情[V001]吗？")]
    [InlineData("解锁[V001]剧情2[V002]吗？")]
    [InlineData("Unlock [V001]剧情[V002]?")]
    public Task MissingOrDamagedTitleIsNeverAnAcceptableQuestion(string value) => Check(
        ["Unlock [XP B Story 2-3]?"], ["Unlock [V001]Story[V002]?"], [value], null);

    [Fact]
    public Task OrdinaryRpgControlsAreNotCaptionDelimiters() => Check(
        [@"Show \V[3] now?", @"\SE[Music 1]", @"\N[2] wins!"],
        ["Show [V001] now?", "[V002]", "[V003] wins!"],
        ["现在显示[V001]？", "[V002]", "[V003]胜出！"],
        [@"现在显示\V[3]？", @"\SE[Music 1]", @"\N[2]胜出！"]);

    [Fact]
    public Task ProperNamesVariablesAndUnrelatedNumbersStayInTheOriginalFlow() => Check(
        ["Mira 2", "Quest Log 8", "Earn 100", @"\V[2] coins!", "Move [actor.name]"],
        ["Mira 2", "Quest Log 8", "Earn 100", "[V001] coins!", "Move [V002]"],
        ["米拉 2", "任务日志 8", "赚取100", "[V001] 枚金币！", "移动[V002]"],
        ["米拉 2", "任务日志 8", "赚取100", @"\V[2] 枚金币！", "移动[actor.name]"]);
}

