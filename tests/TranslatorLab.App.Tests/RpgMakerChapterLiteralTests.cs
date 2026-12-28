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
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColouredStatusRetainsTheCaptionAndTheValueInTheSameMessage(bool mz)
    {
        var rows = Rows("Check the forecast.", @"[Harbor's weather: \C[27]Rain (light)\C[0]]");
        _owner.AttachChapters(rows,_root,mz ? GameEngineKind.RpgMakerMz : GameEngineKind.RpgMakerMv,
            (input,_,_,_,_) =>
            {
                Assert.Equal("[V001]Harbor's weather: [V002]Rain (light)[V003][V004]",input[1]);
                return Task.FromResult<IReadOnlyList<string>>(["查看预报。","[V001]港口天气：[V002]雨（小雨）[V003][V004]"]);
            });
        Assert.True(await _owner.EnsureChapterAsync(0,default));
        Assert.Equal(@"[港口天气：\C[27]雨（小雨）\C[0]]",Read(rows[1]));
        await _cache.SavePendingAsync(default);
        var reopened = new TranslationCache(Path.Combine(_root,"translations.json"),repairRpgMakerText:true);
        Assert.True(reopened.TryGet("en","zh-CN","dialogue","",rows[1].Text,out var saved));
        Assert.Equal(Read(rows[1]),saved);
    }

    [Theory]
    [InlineData(@"[Clock's mode: \C[2]Night\C[0]]")]
    [InlineData(@"[Harbor’s weather: \c[2]Rain (light)\c[0]]")]
    [InlineData(@"[Health: \C[1]Good\C[0]]")]
    public void UnchangedEnglishStatusIsNotAChineseDraft(string source)
    {
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN"));
        Assert.True(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh_TW", "dialogue", "en"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN", "dialogue", "de"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "ja", "dialogue", "en"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN", "name"));
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source.Replace(":", "状态："), "zh-CN"));
    }

    [Theory]
    [InlineData(@"[Mira: \C[1]Eve\C[0]]")]
    [InlineData(@"[Leo's PC: \C[1]XP\C[0]]")]
    [InlineData(@"[Health: \C[1]正常\C[0]]")]
    public void PreservesNamesAcronymsAndMixedStatusText(string source)
    {
        Assert.False(RpgMakerTextSyntax.HasUntranslatedVisibleBracket(source, source, "zh-CN"));
    }

    [Theory]
    [InlineData(@"[Clock's mode: \C[2]Night\C[0]]")]
    [InlineData(@"[Station’s status: \c[14]On duty\c[0]]")]
    [InlineData(@"[Weather report: \C[2]Rain (light)\C[0]]")]
    [InlineData(@"[港口天气：\C[2]雨（小雨）\C[0]]")]
    public void ColouredStatusExposesOnlyProse(string source)
    {
        var p = RenPyTextProtector.Protect(source,rpgMakerSyntax:true);
        Assert.Equal(4,p.Tokens.Count);
        Assert.Equal("[",p.Tokens.Values.First());
        Assert.Equal("]",p.Tokens.Values.Last());
        Assert.Equal(source,RenPyTextProtector.Restore(p.Text,p));
        var t = p.Tokens.Keys.ToArray();
        string Fill(string label,string value) => t[0]+label+t[1]+value+t[2]+t[3];
        Assert.NotNull(RenPyTextProtector.Restore(Fill("状态：","开启"),p));
        foreach(var invalid in new[]{Fill("","开启"),Fill("状态：",""),Fill("状态：","（关闭"),Fill("状态：","开]启"),
            Fill("状态：",@"\V[9]"),"新"+Fill("状态：","关闭"),Fill("状态：","关闭")+"]",
            t[0]+"状态："+t[2]+"开启"+t[1]+t[3]})
            Assert.Null(RenPyTextProtector.Restore(invalid,p));
    }

    [Theory]
    [InlineData(@"[key: \V[3]Now\C[0]]")]
    [InlineData(@"[key: \C[3]Now\C[7]]")]
    [InlineData(@"[key: \C[3]\V[1]\C[0]]")]
    [InlineData(@"[key: \C[3]img/test.png\C[0]]")]
    [InlineData(@"[key_name: \C[3]Now\C[0]]")]
    [InlineData(@"[key: \C[3]Now\C[0]] suffix")]
    public void ColouredStatusDoesNotOpenVariablesOrArbitraryMarkup(string source)
    {
        var p=RenPyTextProtector.Protect(source,rpgMakerSyntax:true);
        Assert.DoesNotContain("[",p.Tokens.Values);
        Assert.Equal(source,RenPyTextProtector.Restore(p.Text,p));
        Assert.DoesNotContain("[",RenPyTextProtector.Protect(source,renPySyntax:true).Tokens.Values);
    }

    [Theory]
    [InlineData("[V001]状态：[V002][V003][V004]")]
    [InlineData("[V001]状态：[V002]开[V004]")]
    [InlineData("[V001]状态：[V002]开[V003][V004]extra")]
    public async Task ColouredStatusRejectsIncompleteChapters(string damaged)
    {
        var rows=Rows("Start here.",@"[Room's lights: \C[2]On\C[0]]");
        _owner.AttachChapters(rows,_root,GameEngineKind.RpgMakerMv,
            (_,_,_,_,_)=>Task.FromResult<IReadOnlyList<string>>(["从这里开始。",damaged]));
        Assert.False(await _owner.EnsureChapterAsync(0,default));
        Assert.All(rows,row=>Assert.Null(Read(row)));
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
