using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class EscapedMenuTests
{
    [Fact]
    public void LiteralDelimitersNeverConsumeInterpolationOrStyleClosers()
    {
        var text = RenPyTextProtector.Protect("Open [[{b}tools{/b} [items[i]]] for [[[player]]", renPySyntax: true);
        Assert.Equal(new[] { "[[", "{b}", "{/b}", "[items[i]]", "]", "[[", "[player]", "]" },
            text.Tokens.Values);
        var translated = text.Text.Replace("Open", "打开").Replace("tools", "道具").Replace("for", "给");
        Assert.Equal("打开 [[{b}道具{/b} [items[i]]] 给 [[[player]]", RenPyTextProtector.Restore(translated, text));
        var closer = text.Tokens.Keys.ElementAt(4);
        Assert.Null(RenPyTextProtector.Restore(translated.Replace(closer, ""), text));
        Assert.Null(RenPyTextProtector.Restore(translated + closer, text));
        Assert.Null(RenPyTextProtector.Restore(translated + "[injected]", text));
        Assert.Contains("]", RenPyTextProtector.Protect("Choose ] now", renPySyntax: true).Text);
        Assert.Contains("]", RenPyTextProtector.Protect("Choose [[now]").Text);
    }

    [Fact]
    public async Task EscapedMenuLabelsKeepTheirPositionsInOneFullBatch()
    {
        const string source = "Replay [[DREAM] and [[WHAT THEY SEE] together.";
        var dir = Directory.CreateTempSubdirectory("escaped-ui-");
        try
        {
            var rows = Enumerable.Range(0, 24).Select(i => new CatalogEntry("ui", i == 9 ? source : $"Switch {i}",
                "compiled-marked", "game/screens.rpyc", $"line:{100+i}")).ToArray();
            var settings = new AppSettings { SourceLanguage="en", TargetLanguage="zh-CN", WorkerParallelism=1 };
            var cache = new TranslationCache(Path.Combine(dir.FullName,"cache.json"),
                new RenPyNativeTranslationStore(dir.FullName,"en","zh-CN"));
            await using var coordinator = new TranslationCoordinator(cache,
                new ResilientTranslationProvider(new OfflineTranslationProvider(Path.Combine(dir.FullName,"no-runtime"))), settings);
            int calls = 0;
            coordinator.AttachChapters(rows,dir.FullName,GameEngineKind.RenPy,submitGroup:(inputs,_,finish,_,_,_)=>
            {
                calls++;
                var batch = Assert.Single(inputs);
                Assert.Equal(24,batch.Texts.Count);
                Assert.Contains("Replay [V001]DREAM[V002] and [V003]WHAT THEY SEE[V004] together.",batch.Texts);
                finish(0,batch.Texts.Select(t=>t.StartsWith("Replay",StringComparison.Ordinal)
                    ? "一起回看[V001]梦境[V002]和[V003]他们的视角[V004]。"
                    : t.Replace("Switch","开关")).ToArray(),null);
                return Task.CompletedTask;
            });
            await TranslationRuntime.PretranslateProjectAsync(rows,coordinator,cache,settings,null,default);
            Assert.Equal(1,calls);
            Assert.Equal(24,cache.Count);
            Assert.True(cache.TryGet("en","zh-CN","ui","",source,out var result));
            Assert.Equal("一起回看[[梦境]和[[他们的视角]。",result);
        }
        finally { ChapterProgress.Clear(dir.FullName); dir.Delete(true); }
    }
}
