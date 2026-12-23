namespace TranslatorLab.App.Tests;

public sealed class RpgMakerChapterLiteralTests : IAsyncDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tlab-literals-").FullName;
    private readonly TranslationCache _cache;
    private readonly TranslationCoordinator _owner;

    public RpgMakerChapterLiteralTests()
    {
        _cache = new TranslationCache(Path.Combine(_root, "translations.json"), repairRpgMakerText: true);
        _owner = new TranslationCoordinator(_cache, new OfflineTranslationProvider(), new AppSettings
        {
            SourceLanguage = "en", TargetLanguage = "zh-CN",
            PrimaryTranslationEngine = "offline", OfflineTranslationModel = "hy-mt3"
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _owner.DisposeAsync();
        ChapterProgress.Clear(_root);
        Directory.Delete(_root, recursive: true);
    }

    private static CatalogEntry[] Rows(params string[] lines) =>
        lines.Select((text, i) => new CatalogEntry("dialogue", text, "event:show-text", "www/data/Map002.json",
            $"$.events[1].pages[0].list[{i}].parameters[0]")).ToArray();

    private string? Read(CatalogEntry row) =>
        _cache.TryGet("en", "zh-CN", "dialogue", "", row.Text, out var value) ? value : null;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SplitNarrationKeepsProseVisibleAndRestoresInChapterOrder(bool mz)
    {
        var rows = Rows(@"\.[Walk", @"toward \V[3].]", "{Go", "there}", @"\{Wait!\}", "[Time passes.]");
        _owner.AttachChapters(rows, _root, mz ? GameEngineKind.RpgMakerMz : GameEngineKind.RpgMakerMv,
            (input, _, _, _, _) =>
            {
                Assert.Equal(new[] { "[V001][V002]Walk", "toward [V003].[V004]", "[V005]Go", "there[V006]",
                    "[V007]Wait![V008]", "[V009]Time passes.[V010]" }, input);
                return Task.FromResult<IReadOnlyList<string>>(["[V001][V002]走", "向[V003]。[V004]",
                    "[V005]前往", "那里[V006]", "[V007]等等！[V008]", "[V009]时间过去了。[V010]"]);
            });
        Assert.True(await _owner.EnsureChapterAsync(0, default));
        Assert.Equal(new[] { @"\.[走", @"向\V[3]。]", "{前往", "那里}", @"\{等等！\}", "[时间过去了。]" },
            rows.Select(Read));
    }

    [Theory]
    [InlineData("[V001]回来")]
    [InlineData("[V001][V002][V002]回来")]
    [InlineData("[V002][V001]回来")]
    [InlineData("[V001][V999]回来")]
    [InlineData("[V001][V002]回来[")]
    [InlineData("}[V001][V002]回来")]
    [InlineData(@"[V001][V002]回来\V[4]")]
    public async Task InvalidControlsPreventPublicationOfAnyRow(string damaged)
    {
        var rows = Rows("Hello.", @"\.[Come back");
        _owner.AttachChapters(rows, _root, GameEngineKind.RpgMakerMv, (input, _, _, _, _) =>
        {
            Assert.Equal("[V001][V002]Come back", input[1]);
            return Task.FromResult<IReadOnlyList<string>>(["你好。", damaged]);
        });
        Assert.False(await _owner.EnsureChapterAsync(0, default));
        Assert.All(rows, row => Assert.Null(Read(row)));
    }
}
