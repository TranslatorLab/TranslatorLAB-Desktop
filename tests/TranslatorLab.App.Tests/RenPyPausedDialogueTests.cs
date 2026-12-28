using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyPausedDialogueTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("paused-dialogue-").FullName;
    private const string Before = "We should bring the parcel across the river before meeting";
    private const string After = "then wait by the old station until the clouds clear.";
    private const string Source = Before + " [actor]... " + After;
    private const string Broken = "今晚我们应该尽快过河……先把剩下的行李搬到安全的地方。然后去找[actor]……我们在车站等。";
    private const string Normal = "我们应该先把包裹送到河对岸去再见[actor]……然后在老车站等天放晴。";
    private string PathToCache => Path.Combine(_root, "translations.json");
    private RenPyNativeTranslationStore Store(string from = "auto", string to = "zh-CN") =>
        new(Path.Combine(_root, "game"), from, to);
    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("auto", "zh-CN", Source, Broken)]
    [InlineData("en", "zh-CN", "Workers carry our parcel over this river [actor]... Workers cross the river before this dawn", Broken)]
    [InlineData("en", "zh-TW", Source, "今晚我們應該盡快過河……先把剩下的行李搬到安全的地方……然後去找[actor]……在車站等。")]
    [InlineData("en", "zh-CN", Before + " [x]... " + After, "今晚我们应该尽快过河...先把剩下的行李搬到安全的地方?!然后去找[x]……在车站等。")]
    [InlineData("auto", "zh-TW", Source, "春夏秋冬山川湖海日月。春夏秋冬山川湖海日月！[actor]……在车站等。")]
    public void RejectsOnlyTheNewMachineDraftAndAllowsHumanCorrection(
        string from, string to, string source, string value)
    {
        var cache = new TranslationCache(PathToCache, Store(from, to));
        var layer = RenPyNativeLanguageContext.Scope("", "");
        Assert.False(cache.CanPublishChapterLine(from, to, "dialogue", layer, source, value));
        Assert.False(cache.Publish(from, to, "dialogue", layer, source, value,
            TranslationResultQuality.MachineDraft, true).CandidateAccepted);
        Assert.False(cache.TryGet(from, to, "dialogue", layer, source, out _));
        Assert.True(cache.Publish(from, to, "dialogue", layer, source, value,
            TranslationResultQuality.Curated, true).CandidateAccepted);
        Assert.True(cache.TryGet(from, to, "dialogue", layer, source, out var retained));
        Assert.Equal(value, retained);
    }

    [Theory]
    [InlineData(Source, Normal)]
    [InlineData(Source, "今晚我们应该尽快过河……先把剩下的行李搬到安全的地方然后去找[actor]……在车站等。")]
    [InlineData(Source, "今晚我们应该尽快过河……！...？！先把剩下的行李搬到安全的地方然后去找[actor]……在车站等。")]
    [InlineData(Source, "今晚我们应该尽快过河…… ……先把剩下的行李搬到安全的地方然后去找[actor]……在车站等。")]
    [InlineData(Source, "春夏秋冬山川湖海日月。春夏秋冬山川湖海日！[actor]……在车站等。")]
    [InlineData(Source, "出发去找[actor]……先过河。把剩下的行李搬到安全的地方。然后在车站等。")]
    [InlineData(Before + ". [actor]... " + After, Broken)]
    [InlineData(Before + "… [actor]... " + After, Broken)]
    [InlineData(Before + " [actor] " + After, Broken)]
    [InlineData(Before + " [actor].... " + After, Broken)]
    [InlineData(Before + " [actor]... then go home.", Broken)]
    [InlineData("Please go with [actor]... " + After, Broken)]
    [InlineData("Workers move our parcel over this river [actor]... " + After, Broken)]
    [InlineData(Before + " [actor]... then wait by the station until tomorrow", Broken)]
    [InlineData("Workers bring the parcel across the river [actor]... " + After, Broken)]
    [InlineData(Before + " [actor]... Workers bring the parcel across the river", Broken)]
    [InlineData(Before + " [actor]... tomorrow tomorrow tomorrow tomorrow tomorrow tomorrow tomorrow", Broken)]
    [InlineData("Before tomorrow before tomorrow before tomorrow before tomorrow [actor]... " + After, Broken)]
    [InlineData("(" + Source + ")", "(" + Broken + ")")]
    [InlineData(Source, "(" + Broken + ")")]
    [InlineData("{i}" + Source + "{/i}", "{i}" + Broken + "{/i}")]
    [InlineData(Before + " [actor.name]... " + After, "今晚我们应该尽快过河……先把剩下的行李搬到安全的地方。然后去找[actor.name]……在车站等。")]
    [InlineData(Source + " [guest]", Broken + " [guest]")]
    public void KeepsLegitimatePausesAndAmbiguousStructures(string source, string value)
    {
        var cache = new TranslationCache(PathToCache, Store());
        Assert.True(cache.CanPublishChapterLine("auto", "zh-CN", "dialogue", "", source, value));
        Assert.True(cache.Publish("auto", "zh-CN", "dialogue", "", source, value,
            TranslationResultQuality.MachineDraft, true).CandidateAccepted);
    }

    [Theory]
    [InlineData("fr", "zh-CN", "dialogue")]
    [InlineData("auto", "ja", "dialogue")]
    [InlineData("en", "zh-CN", "menu")]
    [InlineData("en", "zh-CN", "ui")]
    public void OtherLanguagePairsAndKindsAreUnaffected(string from, string to, string kind)
    {
        var cache = new TranslationCache(PathToCache, Store(from, to));
        Assert.True(cache.CanPublishChapterLine(from, to, kind, "", Source, Broken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonRenPyPublicationAndReloadRemainUnchanged(bool rpg)
    {
        var cache = new TranslationCache(PathToCache, repairRpgMakerText:rpg);
        Assert.True(cache.CanPublishChapterLine("auto", "zh-CN", "dialogue", "", Source, Broken));
        Assert.True(cache.Publish("auto", "zh-CN", "dialogue", "", Source, Broken,
            TranslationResultQuality.MachineDraft, true).CandidateAccepted);
        await cache.SavePendingAsync(default);
        var reopened = new TranslationCache(PathToCache, repairRpgMakerText:rpg);
        Assert.Equal(0, reopened.RejectedDraftErrorCount);
        Assert.True(reopened.TryGet("auto", "zh-CN", "dialogue", Source, out var value));
        Assert.Equal(Broken, value);
    }

    [Fact]
    public async Task BacksUpOldDraftsBeforeRepairAndKeepsHumanAndUnclassifiedValues()
    {
        var layer = RenPyNativeLanguageContext.Scope("", "");
        string[] contexts = ["", layer, "manual", "final", "unknown", "normal"];
        string Key(int i) => TranslationCache.Key("auto", "zh-CN", "dialogue", contexts[i], Source);
        var entries = Enumerable.Range(0, contexts.Length).ToDictionary(Key, i => i == 5 ? Normal : Broken);
        var qualities = new Dictionary<string, int> { [Key(0)] = 0, [Key(1)] = 0, [Key(2)] = 200, [Key(3)] = 100, [Key(5)] = 0 };
        var original = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 7, entries, qualities });
        File.WriteAllBytes(PathToCache, original);
        var cache = new TranslationCache(PathToCache, Store());
        Assert.Equal(2, cache.RejectedDraftErrorCount);
        Assert.Equal(original, File.ReadAllBytes(PathToCache));
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(_root, "language-repairs")))));
        await cache.SavePendingAsync(default);
        var reopened = new TranslationCache(PathToCache, Store());
        Assert.Equal(0, reopened.RejectedDraftErrorCount);
        for (int i = 0; i < contexts.Length; i++)
        {
            Assert.Equal(i >= 2, reopened.TryGet("auto", "zh-CN", "dialogue", contexts[i], Source, out var text));
            if (i >= 2) Assert.Equal(i == 5 ? Normal : Broken, text);
        }
    }

    [Fact]
    public async Task NativeBackupPrecedesRemovalAndRetainsTheCuratedLine()
    {
        var store = Store();
        var key = TranslationCache.Key("auto", "zh-CN", "dialogue", Source);
        const string edited = "Before we leave, " + Source;
        var manual = TranslationCache.Key("auto", "zh-CN", "dialogue", edited);
        await store.SaveAsync(new Dictionary<string, string> { [key] = Broken, [manual] = Broken },
            new Dictionary<string, TranslationResultQuality> { [key] = TranslationResultQuality.MachineDraft,
                [manual] = TranslationResultQuality.Curated }, new Dictionary<string, string>(), 5, default);
        var file = Path.Combine(store.ManagedDirectory, "strings.rpy");
        var original = File.ReadAllBytes(file);
        var cache = new TranslationCache(PathToCache, Store());
        Assert.Equal(1, cache.RejectedDraftErrorCount);
        Assert.Equal(original, File.ReadAllBytes(file));
        var backups = Path.Combine(_root, "game", "LiveTranslatorData", "language-repairs");
        Assert.Equal(original, File.ReadAllBytes(Assert.Single(Directory.GetFiles(backups))));
        await cache.SavePendingAsync(default);
        var reopened = Store().Load()!;
        Assert.DoesNotContain(key, reopened.Entries.Keys);
        Assert.Equal(Broken, reopened.Entries[manual]);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(100, true)]
    [InlineData(200, true)]
    public void ExistingMemoryIsReadOnlyAndCannotReintroduceADamagedDraft(int quality, bool keep)
    {
        var previous = GameLibrary.IsolatedRoot.Value;
        try
        {
            GameLibrary.IsolatedRoot.Value = Path.Combine(_root, "Library");
            var data = Directory.CreateDirectory(Path.Combine(_root, "sample", "game")).FullName;
            var exe = Path.Combine(_root, "sample", "test.exe");
            File.WriteAllText(exe, "fixture");
            var game = new GameInfo(GameEngineKind.RenPy, exe, Path.GetDirectoryName(exe)!, data, "8");
            var library = new GameLibrary(game, default);
            var path = Path.Combine(library.Data, "memory-" + GameLibrary.Hash("auto\u001ezh-CN\u001e") + ".json");
            var layer = RenPyNativeLanguageContext.Scope("", "");
            var key = TranslationCache.Key("auto", "zh-CN", "dialogue", layer, Source);
            var entries = new Dictionary<string, string> { [key] = Broken };
            var qualities = new Dictionary<string, int> { [key] = quality };
            var raw = JsonSerializer.SerializeToUtf8Bytes(new { version = 5, revision = 7, entries, qualities });
            Directory.CreateDirectory(library.Data);
            File.WriteAllBytes(path, raw);
            var cache = TranslationCache.OpenLibrary(library, "auto", "zh-CN", default);
            Assert.Equal(keep, cache.TryGet("auto", "zh-CN", "dialogue", layer, Source, out var value));
            if (keep) Assert.Equal(Broken, value);
            Assert.Equal(raw, File.ReadAllBytes(path));
        }
        finally { GameLibrary.IsolatedRoot.Value = previous; }
    }
}
