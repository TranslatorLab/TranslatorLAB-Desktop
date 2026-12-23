using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ProjectRemovalTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "translator-removal-" + Guid.NewGuid().ToString("N"));

    public ProjectRemovalTests() => GameLibrary.IsolatedRoot.Value = Path.Combine(root, "Library");
    public void Dispose()
    {
        GameLibrary.IsolatedRoot.Value = null;
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    GameInfo Make(string name)
    {
        var folder = Path.Combine(root, name);
        var data = Directory.CreateDirectory(Path.Combine(folder, "game")).FullName;
        var exe = Path.Combine(folder, "Example.exe");
        File.WriteAllText(exe, "fixture");
        File.WriteAllText(Path.Combine(data, "script.rpy"), "label start:\n    \"Test\"\n");
        File.WriteAllText(Path.Combine(data, "options.rpy"), "define config.save_directory = 'shared-save'");
        return new(GameEngineKind.RenPy, exe, folder, data, "8.0");
    }

    static string Put(string dir, string name, string value = "keep")
    {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
        return path;
    }

    static GameLibrary Commit(GameInfo game)
    {
        var library = new GameLibrary(game, default);
        library.Commit();
        return library;
    }

    [Fact]
    public async Task ClearThenRemoveNeverReimportsEvenWithOriginalArchiveParentOrNewLanguage()
    {
        var first = Make("older");
        var parent = Commit(first);
        var history = new TranslationCache(Path.Combine(parent.Data, "translations.json"));
        history.Set("en", "zh-CN", "dialogue", "test", "Line", "旧译");
        await history.SavePendingAsync(default);
        var next = Make("newer");
        var legacy = new TranslationCache(Path.Combine(GameLibrary.Legacy(next), "translations.json"));
        legacy.Set("en", "ja", "dialogue", "test", "Line", "旧訳");
        await legacy.SavePendingAsync(default);
        Assert.True(LegacyArchive.Import(next, default) > 0);
        GameLibrary.Associate(next, first.ExecutablePath);
        var current = Commit(next);
        Assert.Equal(parent.Data, current.Prior);
        var cache = TranslationCache.OpenLibrary(current, "en", "zh-CN", default);
        Assert.Equal(1, cache.MemoryCount);
        Assert.True(cache.TryGet("en", "zh-CN", "dialogue", "test", "Line", out _));
        await cache.SavePendingAsync(default);
        var extra = TranslationCache.OpenLibrary(current, "en", "ja", default);
        Assert.Equal(1, extra.MemoryCount);
        var save = Put(current.Data, "runtime/game/saves/s1.save");
        var runtime = Put(current.Data, "runtime/Example.exe");
        var unrelated = Put(current.Data, "memory-custom.json");
        var custom = Put(current.Data, "language-repairs/custom.json.backup");
        var repair = Put(current.Data, "language-repairs/translations-" + new string('A', 64) + ".json.backup");
        var timeline = Put(current.Data, "translation-timeline.jsonl");
        using (var cancel = new GameLibrary.ProjectRemoval(next.ExecutablePath)) Assert.True(cancel.HasTranslations);
        Assert.True(File.Exists(cache.Path));
        Assert.False(GameLibrary.IsFreshInstallation(next.ExecutablePath));
        using (var clear = new GameLibrary.ProjectRemoval(next.ExecutablePath))
        {
            Assert.True(clear.HasTranslations);
            clear.Confirm();
            Assert.Throws<InvalidOperationException>(clear.Confirm);
        }
        Assert.False(File.Exists(cache.Path));
        Assert.False(File.Exists(repair));
        Assert.False(File.Exists(timeline));
        Assert.Empty(Directory.GetFiles(current.Data, "memory-*.json*").Except([unrelated]));
        foreach (var file in new[] { custom, save, runtime, unrelated })
            Assert.Equal("keep", File.ReadAllText(file));
        Assert.True(File.Exists(history.Path));
        Assert.True(File.Exists(legacy.Path));
        Assert.True(File.Exists(Path.Combine(GameLibrary.ArchivePath(next.ExecutablePath), "import.json")));
        using (var remove = new GameLibrary.ProjectRemoval(next.ExecutablePath))
        {
            Assert.False(remove.HasTranslations);
            remove.Confirm();
        }
        var again = Commit(next);
        Assert.Equal(current.Data, again.Data);
        foreach (var target in new[] { "zh-CN", "ja" })
        {
            var empty = TranslationCache.OpenLibrary(again, "en", target, default);
            Assert.Equal(0, empty.MemoryCount);
            Assert.False(empty.TryGet("en", target, "dialogue", "test", "Line", out _));
        }
        Assert.True(File.Exists(save));
    }

    [Fact]
    public void NeverStartedGameDoesNotInheritAfterRemovalAndReaddition()
    {
        var other = Make("other");
        Commit(other);
        var game = Make("new");
        Put(GameLibrary.Legacy(game), "translations.json", "{}");
        Assert.Equal(other.ExecutablePath, GameLibrary.Candidate(game, [other.ExecutablePath]));
        using (var plan = new GameLibrary.ProjectRemoval(game.ExecutablePath))
        {
            Assert.False(plan.HasTranslations);
            plan.Confirm();
        }
        Assert.Null(GameLibrary.Candidate(game, [other.ExecutablePath]));
        Assert.Throws<InvalidOperationException>(() => GameLibrary.Associate(game, other.ExecutablePath));
        Assert.Equal(0, LegacyArchive.Import(game, default));
        Assert.Empty(Commit(game).Sources());
        Assert.False(Directory.Exists(GameLibrary.ArchivePath(game.ExecutablePath)));
        Assert.False(GameLibrary.IsFreshInstallation(other.ExecutablePath));
    }

    [Fact]
    public void HistoricalBuildsAreScopedByInstallationEvenWithSharedLibraryId()
    {
        var one = Make("first");
        var a = Commit(one);
        var old = Put(a.Data, "translations.json");
        Put(one.DataDirectory, "script.rpy", "update");
        var b = Commit(one);
        Assert.NotEqual(a.Data, b.Data);
        var current = Put(b.Data, "memory-" + new string('a', 20) + ".json.sources.json");
        var two = Make("linked");
        GameLibrary.Associate(two, one.ExecutablePath);
        var child = Commit(two);
        var leave = Put(child.Data, "translations.json");
        using (TranslationRuntime.AcquireWriterLease(a.Data))
            Assert.Throws<InvalidOperationException>(() => new GameLibrary.ProjectRemoval(one.ExecutablePath));
        Assert.True(File.Exists(current));
        using (var plan = new GameLibrary.ProjectRemoval(one.ExecutablePath))
        {
            Assert.True(plan.HasTranslations);
            Assert.Throws<IOException>(() => GameLibrary.LockIndex(one.ExecutablePath));
            Assert.Throws<InvalidOperationException>(() => TranslationRuntime.AcquireWriterLease(b.Data));
            plan.Confirm();
        }
        Assert.False(File.Exists(old));
        Assert.False(File.Exists(current));
        Assert.Equal("keep", File.ReadAllText(leave));
    }

    [Fact]
    public void StaleDecisionAndBlockedFileDoNotRemoveTranslations()
    {
        var game = Make("busy");
        var data = Commit(game).Data;
        var file = Path.Combine(data, "translations.json");
        using (var stale = new GameLibrary.ProjectRemoval(game.ExecutablePath))
        {
            Assert.False(stale.HasTranslations);
            Put(data, "translations.json");
            Assert.Throws<IOException>(stale.Confirm);
        }
        var timeline = Put(data, "translation-timeline.jsonl");
        using (var plan = new GameLibrary.ProjectRemoval(game.ExecutablePath))
        using (File.Open(timeline, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(plan.Confirm);
        Assert.Equal("keep", File.ReadAllText(file));
        Assert.False(GameLibrary.IsFreshInstallation(game.ExecutablePath));
        Assert.Empty(Directory.GetFiles(data, "*.removing"));
    }

    [Fact]
    public void LiveGameIsProtectedAfterTranslationWriterHasStopped()
    {
        var game = Make("live") with { ExecutablePath = Environment.ProcessPath! };
        var library = Commit(game);
        var path = Put(library.Data, "translations.json");
        RuntimeSessionStore.Save(library.Data, RuntimeSessionStore.Create(game.ExecutablePath, Environment.ProcessId, 32100));
        Assert.Throws<InvalidOperationException>(() => new GameLibrary.ProjectRemoval(game.ExecutablePath));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void MismatchedVersionManifestAbortsBeforeAnyDeletion()
    {
        var game = Make("damaged");
        var library = Commit(game);
        var file = Put(library.Data, "translations.json");
        Put(library.Data, "installation.json", "{}");
        Assert.Throws<InvalidDataException>(() => new GameLibrary.ProjectRemoval(game.ExecutablePath));
        Assert.Equal("keep", File.ReadAllText(file));
    }
}
