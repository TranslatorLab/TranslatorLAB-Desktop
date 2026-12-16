using System.Security.Cryptography;
using System.Text;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class GameLibraryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "library-" + Guid.NewGuid().ToString("N"));
    public GameLibraryTests()
    {
        GameLibrary.IsolatedRoot.Value = Path.Combine(root, "Library");
    }
    public void Dispose()
    {
        GameLibrary.IsolatedRoot.Value = null;
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    GameInfo Make(string version, string name = "Novel", string id = "novel-101010")
    {
        var path = Path.Combine(root, version);
        var dir = Directory.CreateDirectory(Path.Combine(path, "game")).FullName;
        Directory.CreateDirectory(Path.Combine(path, "renpy"));
        File.WriteAllText(Path.Combine(path, name + ".exe"), "fake");
        File.WriteAllText(Path.Combine(path, name + ".py"), "# RENPY_SEARCHPATH");
        File.WriteAllText(Path.Combine(dir, "options.rpy"), "define config.save_directory = \"" + id + "\"");
        File.WriteAllText(Path.Combine(dir, "script.rpy"), "label start:\n    \"Hi\"\n    return\n");
        return GameDetector.Detect(Path.Combine(path, name + ".exe"));
    }

    static string Digest(GameInfo info) => string.Join("\n",
        Directory.GetFiles(info.RootDirectory, "*", SearchOption.AllDirectories).Order()
            .Select(f => f + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))));

    [Fact]
    public async Task ExactMigrationRejectsChangedLinesAndContextAndPersistsWithoutOriginal()
    {
        var game = Make("0.1");
        var legacy = Path.Combine(game.RootDirectory, "LiveTranslatorData");
        Directory.CreateDirectory(legacy);
        var old = new TranslationCache(Path.Combine(legacy, "translations.json"),
            new RenPyNativeTranslationStore(game.DataDirectory, "en", "zh-CN"));
        old.Publish("en", "zh-CN", "dialogue", "Alice", "Welcome", "欢迎", TranslationResultQuality.Curated, true);
        old.Set("en", "zh-CN", "dialogue", "Deleted", "删除的句子");
        await old.SavePendingAsync(default);
        var fingerprint = Digest(game);
        Assert.Equal(3, LegacyArchive.Import(game, default));
        Assert.Equal(0, LegacyArchive.Import(game, default));
        var a = new GameLibrary(game, default);
        var cache = TranslationCache.OpenLibrary(a, "en", "zh-CN", default);
        Assert.True(cache.TryGetEntry("en","zh-CN","dialogue","Alice","Welcome",out var translation));
        Assert.Equal(TranslationResultQuality.Curated, translation.Quality);
        await cache.SavePendingAsync(default);
        a.Commit();
        Assert.Equal(fingerprint, Digest(game));
        Assert.False(Directory.Exists(a.Launch.RootDirectory));
        Directory.Move(game.RootDirectory, game.RootDirectory + "-unavailable");
        var next = Make("0.2", "Renamed");
        Assert.Equal(game.ExecutablePath, GameLibrary.Candidate(next, new[] { game.ExecutablePath }));
        GameLibrary.Associate(next, game.ExecutablePath);
        var b = new GameLibrary(next, default);
        var current = TranslationCache.OpenLibrary(b, "en", "zh-CN", default);
        Assert.NotEqual(a.Data, b.Data);
        Assert.Equal(a.Data, b.Prior);
        Assert.False(current.TryGet("en","zh-CN","dialogue","Alice","Welcome back",out _));
        Assert.False(current.TryGet("en","zh-CN","dialogue","Bob","Welcome",out _));
        Assert.False(current.TryGet("en","ja","dialogue","Alice","Welcome",out _));
        Assert.Equal(1,current.RecallCatalog(new[] { new CatalogEntry("dialogue","Welcome","Alice","new.rpy","other-line") },"en","zh-CN",default));
        Assert.True(current.TryGet("en","zh-CN","dialogue",RenPyNativeLanguageContext.Scope("", "Alice"),"Welcome",out var line));
        Assert.Equal("欢迎",line);
        await current.SavePendingAsync(default);
        Assert.DoesNotContain("Deleted",File.ReadAllText(current.Path));
        b.Commit();
        Assert.Equal(b.Data,GameLibrary.Current(next.ExecutablePath));
        Assert.Equal(a.Data,GameLibrary.Current(game.ExecutablePath));
    }

    [Fact]
    public async Task RetiredDestinationLayerIsUnwrappedOnlyForTheMatchedSource()
    {
        var game = Make("original");
        var store = new RenPyNativeTranslationStore(game.DataDirectory, "auto", "zh-CN");
        var path = Path.Combine(GameLibrary.Legacy(game), "translations.json");
        var old = new TranslationCache(path, store);
        old.Set("auto","zh-CN","dialogue",RenPyNativeLanguageContext.Scope(store.LanguageName,"Alice"),"Welcome","欢迎");
        await old.SavePendingAsync(default);
        var library = new GameLibrary(game,default);
        var cache = TranslationCache.OpenLibrary(library,"auto","zh-CN",default);
        Assert.False(cache.TryGet("auto","zh-CN","dialogue",RenPyNativeLanguageContext.Scope("french","Alice"),"Welcome",out _));
        Assert.False(cache.TryGet("auto","zh-CN","dialogue",RenPyNativeLanguageContext.Scope("","Bob"),"Welcome",out _));
        Assert.True(cache.TryGet("auto","zh-CN","dialogue",RenPyNativeLanguageContext.Scope("","Alice"),"Welcome",out var translated));
        Assert.Equal("欢迎",translated);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ReplicaWritesOnlyToLibrary(int engine)
    {
        var game = Make("0.1") with { Engine = (GameEngineKind)engine };
        File.WriteAllText(Path.Combine(game.DataDirectory, "zz_live_translator_languages.rpy"), "broken");
        Directory.CreateDirectory(Path.Combine(game.DataDirectory,"LiveTranslatorData"));
        var saves = Directory.CreateDirectory(Path.Combine(game.DataDirectory,"saves"));
        File.WriteAllText(Path.Combine(saves.FullName,"one.save"),"user");
        string before = Digest(game);
        var a = new GameLibrary(game,default);
        GameReplica.Prepare(a,default,null);
        Assert.True(File.Exists(a.Launch.ExecutablePath));
        Assert.True(GameLibrary.Inside(GameLibrary.Root,a.Launch.ExecutablePath));
        if (engine == 0) Assert.False(File.Exists(Path.Combine(a.Launch.DataDirectory,"zz_live_translator_languages.rpy")));
        Assert.False(Directory.Exists(Path.Combine(a.Launch.DataDirectory,"LiveTranslatorData")));
        var save = Path.Combine(a.Launch.DataDirectory,"saves","one.save");
        File.WriteAllText(save,"copy");
        GameReplica.Prepare(a,default,null);
        Assert.Equal("copy",File.ReadAllText(save));
        Assert.Equal(before,Digest(game));
    }

    [Fact]
    public void SamePathVersionChangePreservesPreviousData()
    {
        var game = Make("0.1");
        var first = new GameLibrary(game,default);
        first.Commit();
        var file = Path.Combine(game.DataDirectory,"script.rpy");
        var time = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file,File.ReadAllText(file).Replace("Hi","Yo"));
        File.SetLastWriteTimeUtc(file,time);
        var second = new GameLibrary(game,default);
        Assert.NotEqual(first.Data,second.Data);
        Assert.Equal(first.Data,second.Prior);
        Assert.Equal(first.Data,GameLibrary.Current(game.ExecutablePath));
        second.Commit();
        Assert.Equal(second.Data,GameLibrary.Current(game.ExecutablePath));
        Assert.True(Directory.Exists(first.Data));
    }

    [Fact]
    public void NoAutomaticMergeForGenericGameExeOrOtherIdentity()
    {
        var game = Make("one","Game","first-1");
        var other = Make("two","Game","second-2");
        Assert.Null(GameLibrary.Candidate(other,new[] {game.ExecutablePath}));
        Assert.Throws<InvalidOperationException>(() => GameLibrary.Associate(other with { Engine=GameEngineKind.UnityMono },game.ExecutablePath));
        Assert.Null(GameLibrary.Current(other.ExecutablePath));
    }

    [Fact]
    public void RuntimeMissPathUsesLibraryAndStableLogicalSource()
    {
        var game = Make("0.1");
        var a = new GameLibrary(game,default);
        Directory.CreateDirectory(a.Data);
        File.WriteAllText(Path.Combine(a.Data,"runtime-misses.tsv"),"dialogue\t"+Convert.ToBase64String(Encoding.UTF8.GetBytes("Welcome back"))+"\n");
        var entry = Assert.Single(GameTextCatalogScanner.ReadRuntimeMisses(game.RootDirectory,default,a.Data));
        Assert.Equal("LiveTranslatorData/runtime-misses.tsv",entry.Source);
        Assert.Equal("Welcome back",entry.Text);
    }

    [Fact]
    public void LeaseCancellationAndRecursiveCopyProtection()
    {
        var game = Make("0.1");
        using var first = GameLibrary.LockIndex(game.ExecutablePath);
        Assert.Throws<IOException>(()=>GameLibrary.LockIndex(game.ExecutablePath));
        Assert.Throws<OperationCanceledException>(()=>new GameLibrary(game,new CancellationToken(true)));
        Assert.Throws<IOException>(()=>GameLibrary.Guard(game.RootDirectory));
        Assert.Throws<IOException>(()=>new GameLibrary(game with {RootDirectory=root},default));
        Assert.Null(GameLibrary.Current(game.ExecutablePath));
    }
}
