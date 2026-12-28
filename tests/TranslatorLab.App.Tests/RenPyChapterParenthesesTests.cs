namespace TranslatorLab.App.Tests;

public sealed class RenPyChapterParenthesesTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-parentheses-").FullName;
    private readonly AppSettings _settings = new() { SourceLanguage = "en", TargetLanguage = "zh-CN",
        PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt3", WorkerParallelism = 1 };
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _coordinator;

    public RenPyChapterParenthesesTests()
    {
        _cache = new TranslationCache(Path.Combine(_root, "translations.json"),
            new RenPyNativeTranslationStore(_root, "en", "zh-CN"));
        _coordinator = Create(_cache);
    }

    private TranslationCoordinator Create(TranslationCache cache) =>
        new(cache, new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(_root, "no-runtime"))), _settings);

    public async ValueTask DisposeAsync()
    {
        await _coordinator.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root, recursive:true);
    }

    private static CatalogEntry Row(int n, string text, string kind = "dialogue") =>
        new(kind, text, "label:start", "game/story.rpy", "line:" + n);

    private string? Read(string source, string kind = "dialogue") =>
        _cache.TryGet(_settings.SourceLanguage, _settings.TargetLanguage, kind, "", source, out var value) ? value : null;

    private Task Run(CatalogEntry[] rows, Func<OfflineChapterInput, string[]> answer, bool live = false)
    {
        _coordinator.AttachChapters(rows, _root, GameEngineKind.RenPy, rolling:
            (inputs, _, complete, _, _, _, _) =>
            {
                complete(0, answer(Assert.Single(inputs)), null);
                return Task.CompletedTask;
            });
        return _coordinator.RunCatalogGroupsAsync([0], [], live, (_, _) => { }, default);
    }

    [Theory]
    [InlineData("Wait here.", "(在这等。")]
    [InlineData("Wait (over here.)", "(在这等。")]
    [InlineData("(Wait here.) Please.", "(在这等。")]
    [InlineData("(Wait here.", "(在这等。")]
    [InlineData("((Wait here.))", "(在这等。")]
    [InlineData("(Wait (right here).)", "(在这等。")]
    [InlineData("(Wait here.)", "在这等。")]
    [InlineData("(Wait here.)", "(在这等。)")]
    [InlineData("(Wait here.)", "(在这等。）")]
    [InlineData("(Wait here.)", "(在（这里）等。")]
    [InlineData("(Wait here.)", "在（这里等。")]
    [InlineData("(Wait here.)", "在这等。)吧")]
    [InlineData("(Wait here.)", "(在这等。。")]
    [InlineData("(Wait here...)", "(在这等。")]
    [InlineData("(Wait here.)", "(在这等……")]
    [InlineData("(Wait here!)", "(在这等？")]
    [InlineData("(Wait here?!)", "(在这等！")]
    [InlineData("(Wait here)", "(在这里等")]
    [InlineData("(Wait here.)", "(等候。")]
    [InlineData("(Waiting.)", "(在这等。")]
    [InlineData("(They'll...)", "(在这等……")]
    [InlineData("(Wait here.)", "(在这等Alice。")]
    [InlineData("(Wait here.)", "(在这等\n一等。")]
    [InlineData("(Wait here.)", "(在这等[V001]吧。")]
    [InlineData("(Wait for [guest] here.)", "(在这等。")]
    [InlineData("(Wait {b}right{/b} here.)", "(在这等。")]
    [InlineData("(Wait here.)", "(在这{b}等{/b}吧。")]
    public void IncompleteEvidenceNeverChangesTheDraft(string source, string value) =>
        Assert.Equal(value, RenPyChapterParentheses.Review(source, value));

    [Theory]
    [InlineData(false, "auto", "zh-CN")]
    [InlineData(true, "en", "zh-TW")]
    public async Task NewLocalDialogueRestoresOnlyTheMissingSideInTheRemainingWidth(bool live, string from, string to)
    {
        _settings.SourceLanguage = from;
        _settings.TargetLanguage = to;
        string[] source = ["(We can wait...)", "(Look over here.)", "(Can we go?)", "(Please come in!)"];
        await Run(source.Select((s, i) => Row(i + 1, s)).ToArray(), input =>
        {
            Assert.Equal(source, input.Texts);
            return ["(可以再等等……", "看看那儿。)", "（能走了吧？", "快点进来！）"];
        }, live);
        Assert.Equal("(可以再等等……)", Read(source[0]));
        Assert.Equal("(看看那儿。)", Read(source[1]));
        Assert.Equal("（能走了吧？）", Read(source[2]));
        Assert.Equal("（快点进来！）", Read(source[3]));
    }

    [Fact]
    public async Task PreviouslyPublishedAndManualRowsAreNotRepairedWhenANeighborIsTranslated()
    {
        const string old = "(Wait for me.)", manual = "(Please be patient.)", fresh = "(We can stay.)";
        Assert.True(_cache.Publish("en", "zh-CN", "dialogue", "", old, "(等我一下。",
            TranslationResultQuality.MachineDraft, true).CandidateAccepted);
        _cache.Set("en", "zh-CN", "dialogue", manual, "耐心等等。）");
        await Run([Row(1, old), Row(2, manual), Row(3, fresh)], input =>
        {
            Assert.Equal(new[] { 0, 1 }, input.Known);
            return [old, manual, "（可以留下。"];
        });
        Assert.Equal("(等我一下。", Read(old));
        Assert.Equal("耐心等等。）", Read(manual));
        Assert.Equal("（可以留下。）", Read(fresh));
    }

    [Fact]
    public async Task StyledVariableAndMenuLinesStayUntouched()
    {
        const string styled = "{i}(We should leave.){/i}", variable = "(Please meet [guest] tomorrow.)";
        const string menu = "(Go back home.)";
        await Run([Row(1, styled), Row(2, variable), Row(3, menu, "menu")], input =>
        {
            Assert.Equal(new[] { "(We should leave.)", "(Please meet [V001] tomorrow.)", menu }, input.Texts);
            return ["(我们该走了。", "(明天去见[V001]。", "现在回家。)"];
        });
        Assert.Equal("{i}(我们该走了。{/i}", Read(styled));
        Assert.Equal("(明天去见[guest]。", Read(variable));
        Assert.Equal("现在回家。)", Read(menu, "menu"));
    }

    [Fact]
    public async Task EvenAPlainLookingRestoredNameKeepsItsPunctuation()
    {
        _cache.Set("en", "zh-CN", "name", "Alice", "爱丽丝");
        const string source = "(Please wait for Alice.)";
        await Run([new("name", "Alice", "character", "game/cast.rpy", "line:1"), Row(1, source)], input =>
        {
            Assert.Equal("(Please wait for [V001].)", Assert.Single(input.Texts));
            return ["(请等候[V001]。"];
        });
        Assert.Equal("(请等候爱丽丝。", Read(source));
    }

    [Theory]
    [InlineData("auto", "fr")]
    [InlineData("fr", "")]
    public async Task OtherSourceLanguagesDoNotOptIn(string from, string hint)
    {
        _settings.SourceLanguage = from;
        _coordinator.SetNativeSourceLanguageHint(hint);
        const string source = "(We should go.)";
        await Run([Row(1, source)], _ => ["(我们该走了。"]);
        Assert.Equal("(我们该走了。", Read(source));
    }

    [Fact]
    public async Task NonLocalSingleChapterKeepsItsOriginalPunctuation()
    {
        const string source = "(Time to leave.)";
        _coordinator.AttachChapters([Row(1, source)], _root, GameEngineKind.RenPy,
            (_, _, _, _, _) => Task.FromResult<IReadOnlyList<string>>(["(该走了。"]));
        Assert.True(await _coordinator.EnsureChapterAsync(0, default));
        Assert.Equal("(该走了。", Read(source));
    }

    [Fact]
    public async Task RpgMakerDialogueIsUnaffected()
    {
        var cache = new TranslationCache(Path.Combine(_root, "rpg.json"), repairRpgMakerText:true);
        await using var coordinator = Create(cache);
        var row = new CatalogEntry("dialogue", "(Time to leave.)", "event:show-text",
            "Map001.json", "$.events[1].pages[0].list[0].parameters[0]");
        coordinator.AttachChapters([row], _root, GameEngineKind.RpgMakerMz,
            submitGroup:(_, _, complete, _, _, _) =>
            {
                complete(0, ["(该走了。"], null);
                return Task.CompletedTask;
            });
        await coordinator.RunCatalogGroupsAsync([0], [], false, (_, _) => { }, default);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "", row.Text, out var value));
        Assert.Equal("(该走了。", value);
    }
}
