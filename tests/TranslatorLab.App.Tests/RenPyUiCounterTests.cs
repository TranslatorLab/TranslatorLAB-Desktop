using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPyUiCounterTests
{
    [Theory]
    [InlineData("Mining skill: {} / 10", "采矿技能：{} / 10")]
    [InlineData("Stage {} / {}", "关卡 {} / {}")]
    [InlineData("Receive +${}", "获得 +${}")]
    [InlineData("Pay ${}", "支付 ${}")]
    [InlineData("Place #{}", "名次 #{}")]
    [InlineData("Fish: {} · Birds: {}", "鱼：{} · 鸟：{}")]
    [InlineData("Fish {} · Birds {} · Cost ${}", "鱼 {} · 鸟 {} · 花费 ${}")]
    [InlineData("Trips: {} (including today)", "行程：{}（含今天）")]
    [InlineData("Travel (Day {}, morning)", "出发（日期 {}，上午）")]
    [InlineData("{}  {} + {}  Total points {}", "{}  {} + {}  总分 {}")]
    public void OnlyWordsCanChange(string source, string translation)
    {
        Assert.True(RenPyTextProtector.HasSameRenPyControls(source, source));
        Assert.True(RenPyTextProtector.HasSameRenPyControls(source, translation));
        Assert.True(CreatorReview.Safe(source, translation));
        var localized = RenPyTextProtector.Protect(translation, renPySyntax: true);
        Assert.Equal(translation, RenPyTextProtector.Restore(localized.Text, localized));
        var draft = RenPyTextProtector.Protect(source, renPySyntax: true);
        Assert.Equal(source, RenPyTextProtector.Restore(draft.Text, draft));
        Assert.NotEmpty(draft.Tokens);
        Assert.DoesNotContain("{}", draft.Text);
        Assert.Equal(draft.Tokens.Values, localized.Tokens.Values);
        Assert.Equal(translation, RenPyTextProtector.Restore(localized.Text, draft));
        Assert.Null(RenPyTextProtector.Restore(draft.Text.Replace("__RPT_0000__", ""), draft));
        Assert.False(RenPyTextProtector.HasSameRenPyControls(source, translation.Replace("{}", "{:02d}")));
        Assert.False(RenPyTextProtector.HasSameRenPyControls(source, translation + "{}"));
        Assert.False(RenPyTextProtector.HasSameRenPyControls(source, translation + "[name]"));
    }

    [Theory]
    [InlineData("Level: {} / 15", "等级：{} / 51")]
    [InlineData("Pay ${}", "付款 {}")]
    [InlineData("Pay +${}", "付款 ${}+")]
    [InlineData("Rank #{}", "排名 #{ }")]
    [InlineData("Rank #{}", "排名 # {}")]
    [InlineData("Level: {} / 15", "等级：{} / 1 5")]
    [InlineData("Rank #{}", "#{}")]
    [InlineData("Wins {} · Cost ${}", "获胜 {} · ${}")]
    [InlineData("Wins {} · Cost ${}", "获胜 {} 花费 ${}")]
    [InlineData("Wins {} · Cost ${}", "获胜 {} · 花费 ${} {nw}")]
    [InlineData("Code_{}", "编号_{}")]
    [InlineData("Open {}", "打开 {}")]
    [InlineData("Label: {}", "标签：{}")]
    [InlineData("v-{}-{:02d}", "版本-{}-{:02d}")]
    [InlineData("{}", "{}")]
    [InlineData("{} / {}", "{} / {}")]
    [InlineData("Day {0} / {}", "日期 {0} / {}")]
    [InlineData("Load: {} / 12\n", "载入：{} / 12\n")]
    public void RejectMalformedOrAmbiguousFields(string source, string translation)
        => Assert.False(RenPyTextProtector.HasSameRenPyControls(source, translation));


    [Fact]
    public async Task GroupedColumnsKeepCurrencyAndOrderNextToOrdinaryRows()
    {
        var dir = Directory.CreateTempSubdirectory("counter-ui-");
        try
        {
            var rows = new[] { "Fish {} · Tips ${}", "Paint the wall", "Travel (Day {}, morning)",
                               "Plants: {} (including today)", "Sunlight: {} / 12" }
                .Select((s, i) => new CatalogEntry("ui", s, "compiled-literal:sample.rpyc:",
                    "game/sample.rpyc", $"pickle@0x{i + 1:X}/literal:1")).ToArray();
            var settings = new AppSettings { WorkerParallelism = 1, SequentialTranslation = false };
            var path = Path.Combine(dir.FullName, "cache.json");
            var store = new RenPyNativeTranslationStore(dir.FullName, "en", "zh-CN");
            var cache = new TranslationCache(path, store);
            await using var coordinator = new TranslationCoordinator(cache, new ResilientTranslationProvider(
                new OfflineTranslationProvider(Path.Combine(dir.FullName, "no-runtime"))), settings);
            var parts = new Dictionary<string,string>
            {
                ["Fish"]="鱼", ["Tips"]="提示", ["Paint the wall"]="粉刷墙面",
                ["Travel"]="出发", ["Day"]="白天", ["morning"]="上午",
                ["Plants"]="植物", ["including today"]="含今日{nw}", ["Sunlight"]="日照"
            };
            var submitted = new List<string>();
            coordinator.AttachChapters(rows, dir.FullName, GameEngineKind.RenPy, submitGroup: (inputs, _, finish, _, _, _) =>
            {
                var batch = Assert.Single(inputs);
                submitted.AddRange(batch.Texts);
                finish(0, batch.Texts.Select(s=>parts[s]).ToArray(), null);
                return Task.CompletedTask;
            });
            await TranslationRuntime.PretranslateProjectAsync(rows, coordinator, cache, settings, null, default);
            Assert.Equal(parts.Keys, submitted);
            await cache.SavePendingAsync(default);
            cache = new TranslationCache(path, store);
            var layer = coordinator.NativeIdentityContext("dialogue");
            string? Read(int i) => cache.TryGet("en", "zh-CN", "ui", layer, rows[i].Text, out var value) ? value : null;
            Assert.Equal("鱼 {} · 小费 ${}", Read(0));
            Assert.Equal("粉刷墙面", Read(1));
            Assert.Equal("出发 (日期 {}, 上午)", Read(2));
            Assert.Null(Read(3));
            Assert.Equal("日照: {} / 12", Read(4));
        }
        finally { ChapterProgress.Clear(dir.FullName); dir.Delete(true); }
    }

    [Fact]
    public void RequireOriginalColumnOrder()
    {
        const string source = "Coins {} · Price ${}";
        var draft = RenPyTextProtector.Protect(source, renPySyntax: true);
        Assert.Equal("金币 {} · 价格 ${}", RenPyTextProtector.Restore("金币 __RPT_0000__ · 价格 __RPT_0001__", draft));
        Assert.Null(RenPyTextProtector.Restore("价格 __RPT_0001__ · 金币 __RPT_0000__", draft));
    }
}
