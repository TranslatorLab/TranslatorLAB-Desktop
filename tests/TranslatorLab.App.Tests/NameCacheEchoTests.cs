using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class NameCacheEchoTests : IDisposable
{
    private const TranslationResultQuality Draft = TranslationResultQuality.MachineDraft;
    private readonly string _root = Directory.CreateTempSubdirectory("name-cache-").FullName;
    private readonly string? _previousLibrary = GameLibrary.IsolatedRoot.Value;
    private string FileName => Path.Combine(_root, "translations.json");

    public NameCacheEchoTests() => GameLibrary.IsolatedRoot.Value = Path.Combine(_root, "Library");

    public void Dispose()
    {
        GameLibrary.IsolatedRoot.Value = _previousLibrary;
        Directory.Delete(_root, recursive: true);
    }

    private static byte[] Write(string path, params (string Key, string Text, int? Quality)[] rows)
    {
        var entries = rows.ToDictionary(r => r.Key, r => r.Text);
        var qualities = rows.Where(r => r.Quality.HasValue).ToDictionary(r => r.Key, r => r.Quality);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 17, entries, qualities });
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return bytes;
    }

    [Fact]
    public void StandardButtonsRepairOnlyUnreviewedEnglishInterfaceEchoes()
    {
        string layer=RenPyNativeLanguageContext.Scope("english","");
        string Key(string text,string kind="ui")=>TranslationCache.Key("auto","zh-CN",kind,layer,text);
        Write(FileName,(Key("LOAD"),"Load",0),(Key("YES"),"YES",0),(Key("NO"),"NO",200),
            (Key("Skip","name"),"斯基普",0),(Key("Save"),"保留",0),(Key("K_UP"),"K_UP",0));
        var cache=new TranslationCache(FileName);
        Assert.Equal(2,cache.RejectedDraftErrorCount);
        Assert.Equal(4,cache.Count);
        Assert.Equal("存档",EnglishMenuLabel.Resolve(layer,"SAVE","zh-CN"));
        Assert.Equal("讀檔",EnglishMenuLabel.Resolve(layer,"Load","zh-TW"));
        Assert.Null(EnglishMenuLabel.Resolve(layer,"Save me","zh-CN"));
        Assert.Null(EnglishMenuLabel.Resolve(layer,"[Save]","zh-CN"));
        Assert.Null(EnglishMenuLabel.Resolve(layer,"Save","ja"));
        Assert.Null(EnglishMenuLabel.Resolve(RenPyNativeLanguageContext.Scope("french",""),"Save","zh-CN"));
    }

    [Fact]
    public void RequeueNativeUiProseButKeepManualLabelsLinksAndShortcuts()
    {
        string Key(string label)=>TranslationCache.Key("auto","zh-CN","ui",RenPyNativeLanguageContext.Scope("english",""),label);
        Write(FileName,(Key("The road home"),"Road to home",0),(Key("The end"),"THE END",0),
            (Key("The last train"),"The last train",200),(Key("A"),"A",0),
            (Key("See https://example.org for details"),"example.org",0));
        var cache=new TranslationCache(FileName);
        Assert.Equal(2,cache.RejectedDraftErrorCount);
        Assert.Equal(3,cache.Count);
    }

    [Theory]
    [InlineData("en", "zh-CN", "Alice")]
    [InlineData("auto", "zh-CN", "Alice → 爱丽丝")]
    [InlineData("auto", "zh-TW", "Alice")]
    [InlineData("en", "zh-TW", "Alice")]
    public async Task RepairsBeforeProgressAndBridgeThenAllowsEqualQualityReplacement(
        string source, string target, string echo)
    {
        var layer = RenPyNativeLanguageContext.Scope("english", "");
        var key = TranslationCache.Key(source, target, "name", layer, "Alice");
        var bytes = Write(FileName, (key, echo, 0));
        var cache = new TranslationCache(FileName);
        Assert.Equal(1, cache.RejectedDraftErrorCount);
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(_root, "language-repairs")));
        Assert.Equal(bytes, File.ReadAllBytes(backup));
        Assert.Equal(bytes, File.ReadAllBytes(FileName));
        using var observation = cache.SubscribeDisplayableTranslations(source, target, _ => { });
        Assert.DoesNotContain(key, observation.InitiallyDisplayableKeys);
        Assert.False(cache.TryGetEntry(source, target, "name", layer, "Alice", out _));
        Assert.False(cache.TryGet(source, target, "name", layer, "ALICE", out _));
        Assert.Null(cache.UniformName(source, target, layer, "Alice"));
        Assert.False(cache.CanPublishChapterLine(source, target, "name", layer, "Alice", echo));
        Assert.False(cache.Publish(source, target, "name", layer, "Alice", echo, Draft, true).CandidateAccepted);
        await cache.SavePendingAsync(default);
        using var bridge = JsonDocument.Parse(File.ReadAllBytes(FileName));
        Assert.False(bridge.RootElement.GetProperty("entries").TryGetProperty(key, out _));
        Assert.True(bridge.RootElement.GetProperty("revision").GetInt64() > 17);

        const string accepted = "艾莉";
        Assert.True(cache.Publish(source, target, "name", layer, "Alice", accepted, Draft, false).StateChanged);
        Assert.Equal(accepted, cache.UniformName(source, target, layer, "Alice")?.Text);
        Assert.True(cache.TryGet(source, target, "name", layer, "ALICE", out var alias));
        Assert.Equal(accepted, alias);
        await cache.SavePendingAsync(default);
        var reopened = new TranslationCache(FileName);
        Assert.Equal(0, reopened.RejectedDraftErrorCount);
        Assert.True(reopened.TryGet(source, target, "name", layer, "Alice", out var restored));
        Assert.Equal(accepted, restored);
    }

    [Fact]
    public void PreservesManualFinalUnclassifiedPlaceholderAndUnrelatedKeys()
    {
        static string Name(string text) => TranslationCache.Key("en", "zh-CN", "name", text);
        Write(FileName, (Name("Alice"), "Alice", 200), (Name("Betty"), "Betty", 100),
            (Name("Chris"), "Chris", null), (Name("[player]"), "[player]", 0),
            (Name("{color=#123456}[hero]{/color}"), "{color=#123456}[hero]{/color}", 0),
            (TranslationCache.Key("en", "zh-CN", "ui", "Alice"), "Alice", 0),
            (TranslationCache.Key("en", "fr", "name", "David"), "David", 0),
            (TranslationCache.Key("ja", "zh-CN", "name", "David"), "David", 0));
        var cache = new TranslationCache(FileName);
        Assert.Equal(0, cache.RejectedDraftErrorCount);
        Assert.Equal(8, cache.Count);
        Assert.True(cache.TryGetEntry("en", "zh-CN", "name", "Alice", out var manual));
        Assert.Equal(TranslationResultQuality.Curated, manual.Quality);
        Assert.False(cache.Publish("en", "zh-CN", "name", "", "Alice", "艾莉", Draft, true).CandidateAccepted);
        Assert.True(cache.Publish("auto", "zh-CN", "name", "", "Emily", "Emily",
            TranslationResultQuality.Curated, true).CandidateAccepted);
        Assert.True(cache.Publish("auto", "ja", "name", "", "Emily", "Emily", Draft, true).CandidateAccepted);
    }

    [Fact]
    public void ContextMigrationKeepsGoodDraftOverGlobalEchoWithoutOverridingManualText()
    {
        Write(FileName,
            ("en\u001ezh-CN\u001ename\u001eAlice", "Alice", 0),
            ("en\u001ezh-CN\u001ename\u001escene\u001eAlice", "艾莉", 0),
            ("en\u001ezh-CN\u001ename\u001eBetty", "Betty", 200),
            ("en\u001ezh-CN\u001ename\u001escene\u001eBetty", "贝蒂", 0));
        var cache = new TranslationCache(FileName);
        Assert.True(cache.TryGet("en", "zh-CN", "name", "Alice", out var alice));
        Assert.Equal("艾莉", alice);
        Assert.True(cache.TryGet("en", "zh-CN", "name", "Betty", out var betty));
        Assert.Equal("Betty", betty);
    }

    [Fact]
    public void HistoricalLibraryCannotReintroduceEchoAfterRepair()
    {
        var root = Path.Combine(_root, "sample");
        var data = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var exe = Path.Combine(root, "test.exe");
        File.WriteAllText(exe, "fixture");
        var library = new GameLibrary(new GameInfo(GameEngineKind.RenPy, exe, root, data, "8"), default);
        var path = Path.Combine(library.Data, "memory-" + GameLibrary.Hash("auto\u001ezh-CN\u001e") + ".json");
        var layer = RenPyNativeLanguageContext.Scope("", "");
        string Name(string text) => TranslationCache.Key("auto", "zh-CN", "name", layer, text);
        var bytes = Write(path, (Name("Alice"), "Alice", 0), (Name("Bob"), "鲍勃", 0),
            (Name("Hannah"), "Hannah", 0),
            (TranslationCache.Key("auto", "zh-CN", "name", "Hannah"), "汉娜", 0),
            (Name("Brenda"), "Brenda", 200));
        var cache = TranslationCache.OpenLibrary(library, "auto", "zh-CN", default);
        Assert.False(cache.TryGet("auto", "zh-CN", "name", layer, "Alice", out _));
        Assert.True(cache.TryGet("auto", "zh-CN", "name", layer, "Bob", out var translated));
        Assert.Equal("鲍勃", translated);
        Assert.True(cache.TryGetEntry("auto", "zh-CN", "name", layer, "Brenda", out var manual));
        Assert.Equal(TranslationResultQuality.Curated, manual.Quality);
        Assert.True(cache.TryGet("auto", "zh-CN", "name", layer, "Hannah", out var earlier));
        Assert.Equal("汉娜", earlier);
        Assert.False(cache.TryGet("auto", "zh-CN", "name",
            RenPyNativeLanguageContext.Scope("english", ""), "Hannah", out _));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }
}
