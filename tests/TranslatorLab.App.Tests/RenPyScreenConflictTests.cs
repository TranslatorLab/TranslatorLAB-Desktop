using System.Text;
using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RenPyScreenConflictTests : IDisposable
{
    private readonly string _game = Path.Combine(Path.GetTempPath(), "screen-conflicts-" + Guid.NewGuid().ToString("N"));
    private RenPyNativeTranslationStore Store() => new(_game, "auto", "zh-CN", sourceLayerResolved: true);
    private static string Key(string kind, string text, string context = "", string language = "") =>
        TranslationCache.Key("auto", "zh-CN", kind, RenPyNativeLanguageContext.Scope(language, context), text);

    private static async Task<RenPyStandaloneSnapshot> Export(RenPyNativeTranslationStore store,
        Dictionary<string, string> entries, Dictionary<string, TranslationResultQuality>? qualities = null,
        Dictionary<string, string>? shared = null)
    {
        await store.SaveAsync(entries, qualities ?? new(), shared ?? new(), 1, default);
        return await store.GetStandaloneSnapshotAsync();
    }

    [Fact]
    public async Task ConflictingUiWinnerIsOnlyAvailableToTheScreenAndContainsNoCacheMetadata()
    {
        var store = Store();
        var result = await Export(store, new()
        {
            [Key("ui", "Go!", "first context")] = "出发！",
            [Key("ui", "Go!", "second context")] = "出发！",
            [Key("dialogue", "Go!")] = "走吧！",
            [Key("dialogue", "Next")] = "下一个",
            [Key("ui", "Go!", language: "french")] = "另一层",
            [TranslationCache.Key("auto", "ja", "ui", "Go!")] = "別の言語",
        });
        Assert.Equal(1, result.Diagnostics.ConflictingSourceCount);
        Assert.Equal(1, result.Diagnostics.RenderedStringCount);
        var global = Encoding.UTF8.GetString(Assert.Single(result.Files).Contents);
        Assert.DoesNotContain("Go!", global);
        Assert.Contains("new \"下一个\"", global);
        Assert.Equal($"init 916 python in _lt_native_languages:\n    _tl_screen_choices[\"{store.LanguageName}\"] = {{\n" +
            "        \"Go!\": \"出发！\",\n    }\n", result.ScreenChoicesScript);
        Assert.Equal(result.ScreenChoicesScript, (await Store().GetStandaloneSnapshotAsync()).ScreenChoicesScript);
    }

    [Fact]
    public async Task HigherPriorityAndExplicitGlobalCorrectionsTakePrecedence()
    {
        var store = Store();
        var result = await Export(store, new()
        {
            [Key("ui", "Turn")] = "转动",
            [Key("dialogue", "Turn")] = "转身",
            [Key("ui", "Stay")] = "留下",
            [Key("dialogue", "Stay")] = "别动"
        }, new()
        {
            [Key("dialogue", "Turn")] = TranslationResultQuality.Curated,
            [Key("ui", "Stay")] = TranslationResultQuality.MachineDraft
        });
        Assert.Null(result.ScreenChoicesScript);
        var global = Encoding.UTF8.GetString(Assert.Single(result.Files).Contents);
        Assert.Contains("new \"转身\"", global);
        Assert.Contains("new \"别动\"", global);

        var second = await Export(store, new() { [Key("ui", "Wait")] = "等待", [Key("dialogue", "Wait")] = "等一下" });
        Assert.NotNull(second.ScreenChoicesScript);
        await File.AppendAllTextAsync(Path.Combine(store.ManagedDirectory, "strings.rpy"),
            $"\ntranslate {store.LanguageName} strings:\n    old \"Wait\"\n    new \"稍等\"\n");
        var corrected = await Store().GetStandaloneSnapshotAsync();
        Assert.Null(corrected.ScreenChoicesScript);
        Assert.Contains("new \"稍等\"", Encoding.UTF8.GetString(Assert.Single(corrected.Files).Contents));
    }

    [Fact]
    public async Task NoGuessForAmbiguousUnchangedOrNonDialogueWinners()
    {
        var result = await Export(Store(), new()
        {
            [Key("ui", "End", "first")] = "结束",
            [Key("ui", "End", "second")] = "终止",
            [Key("dialogue", "End")] = "到此为止",
            [Key("ui", "Again")] = "Again",
            [Key("dialogue", "Again")] = "再来",
            [Key("ui", "Fly")] = "飞行",
            [Key("menu", "Fly")] = "起飞",
            [Key("ui", "Rose")] = "玫瑰",
            [Key("dialogue", "Rose")] = "花",
            [Key("name", "Rose")] = "罗丝",
            [Key("ui", "Ready")] = "就绪",
            [Key("dialogue", "Ready")] = "就绪",
            [Key("dialogue", "Back")] = "后退"
        }, shared: new() { [Key(TranslationCache.NativeUiCacheKind, "Back")] = "返回" });
        Assert.Null(result.ScreenChoicesScript);
        Assert.Equal(4, result.Diagnostics.ConflictingSourceCount);
    }

    [Theory]
    [InlineData("Value [score]", "得分")]
    [InlineData("Value [score]", "得分 [other]")]
    [InlineData("Value", "得分 [expression]")]
    [InlineData("Value", "{b}得分{/b}")]
    [InlineData("Value", "得分\u0001")]
    public async Task InvalidUiControlsNeverReachTheScript(string source, string ui)
    {
        var result = await Export(Store(), new() { [Key("ui", source)] = ui, [Key("dialogue", source)] = source });
        Assert.Null(result.ScreenChoicesScript);
        Assert.Equal(1, result.Diagnostics.SkippedEntryCount);
    }

    [Fact]
    public async Task BothLiteralsRoundTripWithoutCreatingNewPythonLines()
    {
        const string source = "Cost [x] \"quote\" \\folder\nnext";
        const string ui = "花费 [x] \"\n    call_me() #\\u1234 🎁";
        var result = await Export(Store(), new() { [Key("ui", source)] = ui, [Key("dialogue", source)] = "价格 [x]" });
        var lines = Assert.IsType<string>(result.ScreenChoicesScript).Split('\n');
        Assert.Equal(5, lines.Length);
        var pair = JsonSerializer.Deserialize<Dictionary<string, string>>("{" + lines[2].TrimEnd(',') + "}")!;
        Assert.Equal(ui, pair[source]);
        Assert.Equal("    }", lines[3]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_game)) Directory.Delete(_game, recursive: true);
    }
}
