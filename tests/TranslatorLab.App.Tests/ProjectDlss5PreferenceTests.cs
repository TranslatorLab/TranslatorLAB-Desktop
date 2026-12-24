using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ProjectDlss5PreferenceTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("tl-project-dlss5-");
    private static readonly DateTimeOffset Opened = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private string Game(string folder) => Path.Combine(_folder.FullName, folder, "Game.exe");
    private GameProjectStore Open() => new(Path.Combine(_folder.FullName, "projects.json"));
    public void Dispose() => _folder.Delete(recursive: true);

    private static List<GameProject> Read(GameProjectStore store)
    {
        var result = store.Load();
        Assert.Null(result.Error);
        return result.Projects.ToList();
    }

    [Fact]
    public void ExistingV1RowAndNewGamesStartDisabledEvenBesideAnEnabledGame()
    {
        var store = Open();
        // Write the previous schema directly, independent of today's serializer.
        var legacy = new
        {
            id = Guid.NewGuid().ToString("N"), executablePath = Game("legacy"), displayName = "Game",
            sourceLanguage = "auto", targetLanguage = "zh-CN", lastOpened = Opened
        };
        var original = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, projects = new[] { legacy } });
        File.WriteAllBytes(store.StorePath, original);
        var projects = Read(store);
        Assert.False(Assert.Single(projects).EnableDlss5);
        Assert.Equal(original, File.ReadAllBytes(store.StorePath));
        projects[0] = projects[0] with { EnableDlss5 = true };
        Assert.False(store.GetOrAdd(projects, Game("new")).EnableDlss5);
        store.Save(projects);

        using var json = JsonDocument.Parse(File.ReadAllBytes(store.StorePath));
        var saved = json.RootElement.GetProperty("projects");
        Assert.True(saved[0].GetProperty("enableDlss5").GetBoolean());
        Assert.False(saved[1].TryGetProperty("enableDlss5", out _));
        var reopened = Read(Open());
        Assert.Equal(legacy.id, reopened[0].Id);
        Assert.True(reopened[0].EnableDlss5);
        Assert.False(reopened[1].EnableDlss5);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SameTitleProjectsKeepIndependentSettingsAcrossReorderAndReopen(bool first, bool second)
    {
        var store = Open();
        var projects = new List<GameProject>();
        var a = store.GetOrAdd(projects, Game("a"), "ja", "zh-CN", Opened);
        var b = store.GetOrAdd(projects, Game("b"), "en", "zh-TW", Opened.AddMinutes(1));
        projects[0] = a with { EnableDlss5 = first };
        projects[1] = b with { EnableDlss5 = second };
        store.Save(projects);

        store = Open();
        projects = Read(store);
        projects.Reverse();
        var later = Opened.AddDays(1);
        var reopened = store.GetOrAdd(projects, Path.Combine(_folder.FullName, "A", ".", "GAME.EXE"),
            "en", "ko", later);
        Assert.Equal(a with { LastOpened = later, EnableDlss5 = first }, reopened);
        Assert.Equal(2, projects.Count);
        Assert.Equal(b.Id, projects[0].Id);
        Assert.Equal(second, projects[0].EnableDlss5);
        projects[1] = reopened with { EnableDlss5 = !first };
        store.Save(projects);
        var saved = Read(Open());
        Assert.Equal(b with { EnableDlss5 = second }, saved[0]);
        Assert.Equal(reopened with { EnableDlss5 = !first }, saved[1]);
    }

    [Fact]
    public void RemovedInstallationDoesNotInheritItsFormerPreferenceOnReadd()
    {
        var store = Open();
        var projects = new List<GameProject>();
        var removed = store.GetOrAdd(projects, Game("a"));
        var retained = store.GetOrAdd(projects, Game("b"));
        projects[0] = removed with { EnableDlss5 = true };
        projects[1] = retained with { EnableDlss5 = true };
        store.Save(projects);
        projects.RemoveAt(0);
        store.Save(projects);

        store = Open();
        projects = Read(store);
        Assert.Equal(retained.Id, Assert.Single(projects).Id);
        var replacement = store.GetOrAdd(projects, removed.ExecutablePath);
        Assert.NotEqual(removed.Id, replacement.Id);
        Assert.False(replacement.EnableDlss5);
        store.Save(projects);
        var saved = Read(Open());
        Assert.Equal(retained with { EnableDlss5 = true }, saved[0]);
        Assert.Equal(replacement, saved[1]);
    }

    [Fact]
    public void WriterLockPreservesLastSavedChoiceAndAllowsRetry()
    {
        var store = Open();
        var projects = new List<GameProject>();
        var game = store.GetOrAdd(projects, Game("a"));
        store.Save([game with { EnableDlss5 = true }]);
        var original = File.ReadAllBytes(store.StorePath);
        using (var held = File.Open(store.StorePath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => store.Save([game]));
        Assert.Equal(original, File.ReadAllBytes(store.StorePath));
        Assert.True(Assert.Single(Read(Open())).EnableDlss5);
        store.Save([game]);
        Assert.False(Assert.Single(Read(Open())).EnableDlss5);
    }

    [Fact]
    public void StaleSessionCannotUndoAnotherProjectsNewPreference()
    {
        var store = Open();
        var projects = new List<GameProject>();
        var a = store.GetOrAdd(projects, Game("a"));
        var b = store.GetOrAdd(projects, Game("b"));
        store.Save(projects);
        var stale = Open();
        var copy = Read(stale);
        store.Save([a, b with { EnableDlss5 = true }]);
        copy[0] = a with { EnableDlss5 = true };
        Assert.Throws<IOException>(() => stale.Save(copy));
        var saved = Read(Open());
        Assert.False(saved[0].EnableDlss5);
        Assert.True(saved[1].EnableDlss5);
    }
}
