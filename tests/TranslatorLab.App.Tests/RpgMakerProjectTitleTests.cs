using System.Text;
using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerProjectTitleTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rpg-maker-title-");
    public void Dispose() => _root.Delete(recursive: true);

    private (string Exe, string Web) Create(string folder, string file = "Game.exe", bool nested = true, bool mz = false)
    {
        var root = _root.CreateSubdirectory(folder);
        var exe = Path.Combine(root.FullName, file);
        File.WriteAllBytes(exe, []);
        var web = nested ? root.CreateSubdirectory("www") : root;
        web.CreateSubdirectory("data");
        var js = web.CreateSubdirectory("js");
        File.WriteAllText(Path.Combine(js.FullName, mz ? "rmmz_core.js" : "rpg_core.js"), "");
        File.WriteAllText(Path.Combine(web.FullName, "index.html"), "<title>Index fallback</title>");
        File.WriteAllText(Path.Combine(root.FullName, "package.json"),
            """{"name":"internal-package-id","window":{"title":"Window fallback"}}""");
        return (exe, web.FullName);
    }

    [Theory]
    [InlineData("Game.exe", true, false)]
    [InlineData("GAME.EXE", false, true)]
    [InlineData("nw.exe", true, true)]
    public void EngineTitleWinsAcrossLayouts(string file, bool nested, bool mz)
    {
        var (exe, web) = Create("Castle", file, nested, mz);
        var system = Path.Combine(web, "data", "System.json");
        const string title = "夜の城 — The Queen's Gate";
        File.WriteAllText(system, JsonSerializer.Serialize(new { gameTitle = title }), Encoding.UTF8);
        var original = File.ReadAllBytes(system);

        Assert.Equal(title, GameProjectTitle.FromFiles(exe));
        Assert.Equal(original, File.ReadAllBytes(system));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"gameTitle":"Game"}""")]
    [InlineData("""{"gameTitle":42}""")]
    [InlineData("""{"gameTitle":""}""")]
    public void UnusableDatabaseUsesDecodedPageTitle(string system)
    {
        var (exe, web) = Create("Garden");
        File.WriteAllText(Path.Combine(web, "data", "System.json"), system);
        File.WriteAllText(Path.Combine(web, "index.html"),
            """
            <html><head>
            <!-- <title>Sample</title> -->
            <script>document.title = "<title>Script text</title>"</script>
            <TITLE>  Rose &amp;
                Lily&#39;s Garden  </TITLE></head></html>
            """);
        Assert.Equal("Rose & Lily's Garden", GameProjectTitle.FromFiles(exe));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WindowTitleCanComeFromEitherPackageLocation(bool atRoot)
    {
        var (exe, web) = Create("Village");
        var path = Path.Combine(Path.GetDirectoryName(exe)!, "package.json");
        if (!atRoot) File.Move(path, Path.Combine(web, "package.json"));
        File.WriteAllText(Path.Combine(web, "index.html"), "<title>Game</title>");
        Assert.Equal("Window fallback", GameProjectTitle.FromFiles(exe));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LauncherRemnantsCannotMaskTheNestedGameTitle(bool staleDatabase)
    {
        var (exe, web) = Create("Repacked");
        var root = Path.GetDirectoryName(exe)!;
        Directory.CreateDirectory(Path.Combine(root, "js"));
        File.WriteAllText(Path.Combine(root, "js", "rpg_core.js"), "");
        File.WriteAllText(Path.Combine(root, "index.html"), "<title>Old launcher</title>");
        if (staleDatabase)
        {
            Directory.CreateDirectory(Path.Combine(root, "data"));
            File.WriteAllText(Path.Combine(root, "data", "System.json"), """{"gameTitle":"Previous game"}""");
            File.WriteAllText(Path.Combine(root, "package.json"), """{"main":"./www/index.html"}""");
        }
        File.WriteAllText(Path.Combine(web, "data", "System.json"), """{"gameTitle":"Castle"}""");
        Assert.Equal("Castle", GameProjectTitle.FromFiles(exe));
    }

    [Fact]
    public void NonRpgWebAppsAndPackageIdentifiersAreNotGameTitles()
    {
        var (exe, web) = Create("Example");
        File.Delete(Path.Combine(web, "js", "rpg_core.js"));
        Assert.Null(GameProjectTitle.FromFiles(exe));

        var (game, data) = Create("Other");
        File.WriteAllText(Path.Combine(data, "index.html"), "<title></title>");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(game)!, "package.json"),
            """{"name":"internal-package-id","main":"www/index.html"}""");
        Assert.Null(GameProjectTitle.FromFiles(game));
    }

    [Fact]
    public void NamedAndMissingExecutablesDoNotBorrowTitlesFromNeighboringFiles()
    {
        var (named, _) = Create("Named", "Forest.exe");
        Assert.Null(GameProjectTitle.FromFiles(named));
        var (missing, _) = Create("Removed");
        File.Delete(missing);
        Assert.Null(GameProjectTitle.FromFiles(missing));
    }

    [Fact]
    public void OversizedDatabaseFallsBackToLocalPage()
    {
        var (exe, web) = Create("Long");
        var system = Path.Combine(web, "data", "System.json");
        File.WriteAllText(system, """{"gameTitle":"Too large"}""" + new string(' ', 4 * 1024 * 1024));
        Assert.Equal("Index fallback", GameProjectTitle.FromFiles(exe));
    }

    [Fact]
    public void FolderFallbackIsTransientAndPromotionSurvivesReopening()
    {
        var path = Path.Combine(_root.FullName, "projects.json");
        var store = new GameProjectStore(path);
        var projects = new List<GameProject>();
        var (exe, _) = Create("Green Valley");
        var (other, _) = Create("Red Valley");
        var snapshot = store.GetOrAdd(projects, exe, "auto", "zh-CN");
        var second = store.GetOrAdd(projects, other);
        Assert.Equal("Green Valley", snapshot.Title);
        Assert.Equal("Red Valley", second.Title);
        Assert.Equal("Game", snapshot.DisplayName);
        store.Save(projects);
        using (var document = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            var item = document.RootElement.GetProperty("projects")[0];
            Assert.Equal("Game", item.GetProperty("displayName").GetString());
            Assert.False(item.TryGetProperty("title", out _));
        }

        var restarted = new GameProjectStore(path);
        projects = restarted.Load().Projects.ToList();
        var latest = projects[0] with
        {
            LastOpened = snapshot.LastOpened.AddDays(1),
            SourceLanguage = "ja", TargetLanguage = "zh-TW", EnableDlss5 = true
        };
        var title = GameProjectTitle.FromWindow("   Green Valley Chronicles   ");
        Assert.Equal("Green Valley Chronicles", title);
        Assert.True(GameProjectTitle.TryApply(latest, snapshot, title, out var updated));
        Assert.Equal(latest with { DisplayName = "Green Valley Chronicles" }, updated);
        projects[0] = updated;
        restarted.Save(projects);

        var reopened = new GameProjectStore(path);
        var loaded = reopened.Load().Projects.ToList();
        Assert.Equal(updated, loaded[0]);
        Assert.Equal(second, loaded[1]);
        var again = reopened.GetOrAdd(loaded, exe);
        Assert.Equal(updated.Id, again.Id);
        Assert.Equal(updated.DisplayName, again.Title);
        Assert.Equal(2, loaded.Count);
    }

    [Fact]
    public void DelayedResultsRespectIdentityAndCustomNames()
    {
        var (exe, _) = Create("Forest");
        var (other, _) = Create("Mountains");
        var snapshot = new GameProject { Id = Guid.NewGuid().ToString("N"), ExecutablePath = exe, DisplayName = "Game" };
        const string title = "Forest at Dusk";
        Assert.False(GameProjectTitle.TryApply(snapshot with { ExecutablePath = other }, snapshot, title, out _));
        Assert.False(GameProjectTitle.TryApply(snapshot with { Id = Guid.NewGuid().ToString("N") }, snapshot, title, out _));
        var renamed = snapshot with { DisplayName = "My project" };
        Assert.False(GameProjectTitle.TryApply(renamed, snapshot, title, out _));
        Assert.False(GameProjectTitle.TryApply(renamed, renamed, title, out _));
        Assert.Equal("My project", renamed.Title);
        Assert.False(GameProjectTitle.TryApply(snapshot, snapshot, null, out _));
        Assert.False(GameProjectTitle.TryApply(snapshot, snapshot, "Game", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Game")]
    [InlineData("GAME.EXE")]
    [InlineData("nw")]
    [InlineData("NW.js")]
    [InlineData("Loading...")]
    [InlineData("about:blank")]
    [InlineData("DevTools - Garden")]
    [InlineData("Garden (Not Responding)")]
    [InlineData("Garden (未响应)")]
    [InlineData("https://example.invalid/")]
    [InlineData("Garden\u202e.exe")]
    [InlineData("Garden\ufffd")]
    [InlineData("Spoof\0Title")]
    public void IgnoreInvalidWindowTitles(string? title) => Assert.Null(GameProjectTitle.FromWindow(title));

    [Fact]
    public void DoNotStoreOversizedWindowTitle() =>
        Assert.Null(GameProjectTitle.FromWindow(new string('X', 257)));
}
