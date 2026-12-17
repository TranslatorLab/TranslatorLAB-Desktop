using System.Text;
using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class GameProjectStoreTests
{
    private static readonly DateTimeOffset Opened = new(2026, 9, 6, 8, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void DefaultPathUsesNonSecretSettingsDirectoryWithoutLoadingSettings()
    {
        var store = new GameProjectStore();
        Assert.Equal(Path.GetDirectoryName(new AppSettingsStore().SettingsPath), Path.GetDirectoryName(store.StorePath));
        Assert.Equal(TestUserDataProfile.DataFile("projects"),store.StorePath);
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("settings")]
    public void FreshInstallUsesBrandAndExistingFilesRemainReadable(string kind)
    {
        using var tmp=new StoreFixture();
        var old=Path.Combine(tmp.Directory,$"EN-CN-Live-Translator.{kind}.json");
        var current=Path.Combine(tmp.Directory,$"TranslatorLAB.{kind}.json");
        Assert.Equal(current,TestUserDataProfile.DataFile(kind,tmp.Directory));
        File.WriteAllText(old,"existing");
        Assert.Equal(old,TestUserDataProfile.DataFile(kind,tmp.Directory));
        File.WriteAllText(current,"current");
        Assert.Equal(current,TestUserDataProfile.DataFile(kind,tmp.Directory));
        Assert.Equal("existing",File.ReadAllText(old));
    }

    [Fact]
    public void MissingFileLoadsEmptyWithoutCreatingFilesOrDirectories()
    {
        using var fixture = new StoreFixture();
        var path = Path.Combine(fixture.Directory, "not-created", "projects.json");
        var result = new GameProjectStore(path).Load();

        Assert.Null(result.Error);
        Assert.Empty(result.Projects);
        Assert.False(System.IO.Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Fact]
    public void GetOrAddDeduplicatesWindowsCaseSeparatorsAndDotSegments()
    {
        using var fixture = new StoreFixture();
        var projects = new List<GameProject>();
        var first = fixture.Store.GetOrAdd(projects, @"E:\Games\Sub\..\Example.exe", "ja", "zh-CN", Opened);
        var second = fixture.Store.GetOrAdd(projects, "e:/games/EXAMPLE.EXE", "en", "ko", Opened.AddHours(1));
        var third = fixture.Store.GetOrAdd(projects, @"\\?\E:\Games\Example.exe", lastOpened: Opened.AddHours(2));

        Assert.Single(projects);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Id, third.Id);
        Assert.Equal(@"E:\Games\Example.exe", first.ExecutablePath);
        Assert.Equal("Example", second.DisplayName);
        Assert.Equal("ja", second.SourceLanguage);
        Assert.Equal("zh-CN", second.TargetLanguage);
        Assert.Equal(Opened.AddHours(2).ToUniversalTime(), third.LastOpened);
        Assert.False(File.Exists(fixture.Store.StorePath));
    }

    [Fact]
    public void GetOrAddRetainsMissingExecutablesAndDoesNotProbeNetworkShares()
    {
        using var fixture = new StoreFixture();
        var projects = new List<GameProject>();
        var first = fixture.Store.GetOrAdd(projects, @"\\unavailable.invalid\games\Example.exe", lastOpened: Opened);
        var second = fixture.Store.GetOrAdd(projects, @"\\?\UNC\UNAVAILABLE.invalid\games\EXAMPLE.exe", lastOpened: Opened);

        Assert.Equal(first.Id, second.Id);
        Assert.Single(projects);
        fixture.Store.Save(projects);
        Assert.Single(new GameProjectStore(fixture.Store.StorePath).Load().Projects);
    }

    [Fact]
    public void DistinctExecutablePathsGetDistinctStableIds()
    {
        using var fixture = new StoreFixture();
        var projects = new List<GameProject>();
        var first = fixture.Store.GetOrAdd(projects, @"E:\Games\First\Game.exe", lastOpened: Opened);
        var second = fixture.Store.GetOrAdd(projects, @"E:\Games\Second\Game.exe", lastOpened: Opened);
        fixture.Store.Save(projects);

        var reloaded = new GameProjectStore(fixture.Store.StorePath).Load();
        Assert.Null(reloaded.Error);
        Assert.Equal(2, reloaded.Projects.Count);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.Id, reloaded.Projects[0].Id);
        Assert.Equal(second.Id, reloaded.Projects[1].Id);
    }

    [Fact]
    public void RoundTripPreservesPerProjectLanguagesNamesAndUtcTimeWithOnlyWhitelistedFields()
    {
        using var fixture = new StoreFixture();
        var projects = new List<GameProject>();
        fixture.Store.GetOrAdd(projects, @"E:\Games\Example.exe", "auto", "zh-CN", Opened);
        projects[0] = projects[0] with { DisplayName = "我的游戏项目" };
        fixture.Store.Save(projects);

        var loaded = Assert.Single(new GameProjectStore(fixture.Store.StorePath).Load().Projects);
        Assert.Equal("我的游戏项目", loaded.DisplayName);
        Assert.Equal("auto", loaded.SourceLanguage);
        Assert.Equal("zh-CN", loaded.TargetLanguage);
        Assert.Equal(TimeSpan.Zero, loaded.LastOpened.Offset);
        Assert.Equal(Opened.ToUniversalTime(), loaded.LastOpened);
        using var json = JsonDocument.Parse(File.ReadAllBytes(fixture.Store.StorePath));
        Assert.Equal(new[] { "version", "projects" }, json.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(new[] { "id", "executablePath", "displayName", "sourceLanguage", "targetLanguage", "lastOpened" },
            json.RootElement.GetProperty("projects")[0].EnumerateObject().Select(property => property.Name));
    }

    [Fact]
    public void FullLibraryRejectsNewEntryWithoutEvictionButAllowsExistingEntry()
    {
        using var fixture = new StoreFixture();
        var projects = new List<GameProject>();
        for (var index = 0; index < GameProjectStore.MaximumProjects; index++)
        {
            fixture.Store.GetOrAdd(projects, $@"E:\Games\Game{index}.exe", lastOpened: Opened);
        }

        var originalIds = projects.Select(project => project.Id).ToArray();
        Assert.Throws<InvalidOperationException>(() => fixture.Store.GetOrAdd(projects, @"E:\Games\Extra.exe"));
        Assert.Equal(originalIds, projects.Select(project => project.Id));
        Assert.Equal(originalIds[0], fixture.Store.GetOrAdd(projects, @"e:\games\GAME0.exe").Id);
        fixture.Store.Save(projects);
        var loaded = fixture.Store.Load();
        Assert.Null(loaded.Error);
        Assert.Equal(GameProjectStore.MaximumProjects, loaded.Projects.Count);
        Assert.Equal(originalIds, loaded.Projects.Select(project => project.Id));
    }

    [Theory]
    [InlineData(51)]
    [InlineData(1_000)]
    public void ExistingFiftyProjectLibraryCanGrowAndReloadWithoutLosingMetadata(int projectCount)
    {
        using var fixture = new StoreFixture();
        var projects = new List<GameProject>();
        for (var index = 0; index < 50; index++)
        {
            fixture.Store.GetOrAdd(projects, $@"E:\Games\Game{index}.exe", "auto", "zh-CN", Opened.AddMinutes(index));
            projects[index] = projects[index] with { DisplayName = $"原有游戏 {index}" };
        }

        fixture.Store.Save(projects);
        var originalProjects = projects.ToArray();
        var reopenedStore = new GameProjectStore(fixture.Store.StorePath);
        var initial = reopenedStore.Load();
        Assert.Null(initial.Error);
        projects = initial.Projects.ToList();
        for (var index = 50; index < projectCount; index++)
        {
            reopenedStore.GetOrAdd(projects, $@"E:\Games\Game{index}.exe", "en", "zh-CN", Opened.AddMinutes(index));
        }

        reopenedStore.Save(projects);
        var reloaded = new GameProjectStore(fixture.Store.StorePath).Load();
        Assert.Null(reloaded.Error);
        Assert.Equal(projectCount, reloaded.Projects.Count);
        Assert.Equal(originalProjects, reloaded.Projects.Take(50));
        Assert.Equal(projects, reloaded.Projects);
    }

    [Fact]
    public void ThousandProjectsWithLongChineseNamesCanRoundTripBeyondFormerFileSizeLimit()
    {
        using var fixture = new StoreFixture();
        var project = fixture.Store.GetOrAdd(new List<GameProject>(), @"E:\游戏\示例.exe", lastOpened: Opened);
        var projects = Enumerable.Range(0, 1_000).Select(index => project with
        {
            Id = Guid.NewGuid().ToString("N"),
            ExecutablePath = $@"E:\游戏\第{index}个游戏.exe",
            DisplayName = new string('游', 240) + index,
        }).ToArray();

        fixture.Store.Save(projects);
        Assert.True(new FileInfo(fixture.Store.StorePath).Length > 1_048_576);
        var loaded = new GameProjectStore(fixture.Store.StorePath).Load();
        Assert.Null(loaded.Error);
        Assert.Equal(projects, loaded.Projects);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative.exe")]
    [InlineData(@"E:relative.exe")]
    [InlineData(@"E:\Games\folder")]
    [InlineData(@"E:\Games\file.json")]
    [InlineData(@"E:\Games\game.exe:stream.exe")]
    [InlineData(@"\\.\C:\Games\game.exe")]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume1\game.exe")]
    [InlineData(@"E:\Games\invalid?\game.exe")]
    [InlineData("https://example.invalid/game.exe")]
    public void InvalidExecutablePathsAreRejectedWithoutChangingMemoryOrDisk(string path)
    {
        using var fixture = new StoreFixture();
        var projects = new List<GameProject>();
        Assert.ThrowsAny<ArgumentException>(() => fixture.Store.GetOrAdd(projects, path));
        Assert.Empty(projects);
        Assert.False(File.Exists(fixture.Store.StorePath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"version\":2,\"projects\":[]}")]
    [InlineData("{\"projects\":[]}")]
    [InlineData("{\"version\":1,\"projects\":null}")]
    [InlineData("{\"version\":1,\"projects\":[],\"apiKey\":\"do-not-preserve-as-project-data\"}")]
    [InlineData("{\"version\":1,\"version\":1,\"projects\":[]}")]
    public void CorruptOrUnknownDocumentReturnsErrorAndRefusesToOverwrite(string contents)
    {
        using var fixture = new StoreFixture();
        File.WriteAllText(fixture.Store.StorePath, contents, new UTF8Encoding(false));
        var originalBytes = File.ReadAllBytes(fixture.Store.StorePath);

        var result = fixture.Store.Load();
        Assert.NotNull(result.Error);
        Assert.Empty(result.Projects);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Save(Array.Empty<GameProject>()));
        Assert.Equal(originalBytes, File.ReadAllBytes(fixture.Store.StorePath));
        Assert.False(File.Exists(fixture.Store.StorePath + ".lock"));
    }

    [Fact]
    public void SaveWithoutPriorLoadStillRefusesCorruptExistingFile()
    {
        using var fixture = new StoreFixture();
        File.WriteAllText(fixture.Store.StorePath, "corrupt");
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Save(Array.Empty<GameProject>()));
        Assert.Equal("corrupt", File.ReadAllText(fixture.Store.StorePath));
    }

    [Fact]
    public void OversizedDocumentIsPreservedAndReturnsError()
    {
        using var fixture = new StoreFixture();
        var original = new byte[16 * 1024 * 1024 + 1];
        File.WriteAllBytes(fixture.Store.StorePath, original);
        Assert.Contains("16 MiB", fixture.Store.Load().Error);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Save(Array.Empty<GameProject>()));
        Assert.Equal(original, File.ReadAllBytes(fixture.Store.StorePath));
    }

    [Fact]
    public void ExplicitReloadAfterRepairAllowsSavingAgain()
    {
        using var fixture = new StoreFixture();
        File.WriteAllText(fixture.Store.StorePath, "broken");
        Assert.NotNull(fixture.Store.Load().Error);
        File.WriteAllText(fixture.Store.StorePath, "{\"version\":1,\"projects\":[]}");
        Assert.Null(fixture.Store.Load().Error);
        var projects = new List<GameProject>();
        fixture.Store.GetOrAdd(projects, @"E:\Games\Repaired.exe", lastOpened: Opened);
        fixture.Store.Save(projects);
        Assert.Single(fixture.Store.Load().Projects);
    }

    [Fact]
    public void ExternalModificationAfterLoadCannotBeOverwritten()
    {
        using var fixture = new StoreFixture();
        fixture.Store.Save(Array.Empty<GameProject>());
        var other = new GameProjectStore(fixture.Store.StorePath);
        Assert.Null(other.Load().Error);
        var projects = new List<GameProject>();
        fixture.Store.GetOrAdd(projects, @"E:\Games\New.exe", lastOpened: Opened);
        fixture.Store.Save(projects);
        var latest = File.ReadAllBytes(fixture.Store.StorePath);

        Assert.Throws<IOException>(() => other.Save(Array.Empty<GameProject>()));
        Assert.Equal(latest, File.ReadAllBytes(fixture.Store.StorePath));
    }

    [Fact]
    public void FileCreatedAfterMissingLoadCannotBeOverwritten()
    {
        using var fixture = new StoreFixture();
        Assert.Empty(fixture.Store.Load().Projects);
        var other = new GameProjectStore(fixture.Store.StorePath);
        var projects = new List<GameProject>();
        other.GetOrAdd(projects, @"E:\Games\Other.exe", lastOpened: Opened);
        other.Save(projects);
        var latest = File.ReadAllBytes(fixture.Store.StorePath);

        Assert.Throws<IOException>(() => fixture.Store.Save(Array.Empty<GameProject>()));
        Assert.Equal(latest, File.ReadAllBytes(fixture.Store.StorePath));
    }

    [Fact]
    public void FailedAtomicReplacementLeavesOriginalIntactAndCleansOwnTemporaryFile()
    {
        using var fixture = new StoreFixture();
        fixture.Store.Save(Array.Empty<GameProject>());
        var original = File.ReadAllBytes(fixture.Store.StorePath);
        var projects = new List<GameProject>();
        fixture.Store.GetOrAdd(projects, @"E:\Games\New.exe", lastOpened: Opened);
        using (var heldFile = new FileStream(fixture.Store.StorePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => fixture.Store.Save(projects));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            Assert.Equal(original, File.ReadAllBytes(fixture.Store.StorePath));
            Assert.Empty(System.IO.Directory.GetFiles(fixture.Directory, "*.tmp"));
        }

        fixture.Store.Save(projects);
        Assert.Single(fixture.Store.Load().Projects);
        Assert.Empty(System.IO.Directory.GetFiles(fixture.Directory, "*.tmp"));
    }

    [Fact]
    public void AnotherWriterLockCausesFailureWithoutChangingProjectFile()
    {
        using var fixture = new StoreFixture();
        fixture.Store.Save(Array.Empty<GameProject>());
        var original = File.ReadAllBytes(fixture.Store.StorePath);
        using var heldLock = new FileStream(fixture.Store.StorePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => fixture.Store.Save(Array.Empty<GameProject>()));
        Assert.Equal(original, File.ReadAllBytes(fixture.Store.StorePath));
    }

    [Fact]
    public void DuplicateIdsAndNormalizedPathsCannotReplaceValidStore()
    {
        using var fixture = new StoreFixture();
        var projects = new List<GameProject>();
        var first = fixture.Store.GetOrAdd(projects, @"E:\Games\One.exe", lastOpened: Opened);
        fixture.Store.Save(projects);
        var original = File.ReadAllBytes(fixture.Store.StorePath);

        Assert.Throws<InvalidDataException>(() => fixture.Store.Save(new[] { first, first with { ExecutablePath = @"E:\Games\Two.exe" } }));
        Assert.Throws<InvalidDataException>(() => fixture.Store.Save(new[] { first, first with { Id = Guid.NewGuid().ToString("N"), ExecutablePath = @"e:\games\ONE.exe" } }));
        Assert.Equal(original, File.ReadAllBytes(fixture.Store.StorePath));
    }

    [Theory]
    [InlineData("en", "auto")]
    [InlineData("", "zh-CN")]
    [InlineData("en", "zh_CN")]
    [InlineData("en?key=secret", "zh-CN")]
    public void InvalidLanguageMetadataDoesNotCreateProject(string source, string target)
    {
        using var fixture = new StoreFixture();
        var projects = new List<GameProject>();
        Assert.Throws<InvalidDataException>(() => fixture.Store.GetOrAdd(projects, @"E:\Games\Example.exe", source, target, Opened));
        Assert.Empty(projects);
    }

    [Fact]
    public void InvalidStoredProjectDoesNotSilentlyDisappearOnLoad()
    {
        using var fixture = new StoreFixture();
        File.WriteAllText(fixture.Store.StorePath, "{\"version\":1,\"projects\":[{\"id\":\"invalid\"}]}");
        Assert.NotNull(fixture.Store.Load().Error);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Save(Array.Empty<GameProject>()));
        Assert.Contains("invalid", File.ReadAllText(fixture.Store.StorePath), StringComparison.Ordinal);
    }

    private sealed class StoreFixture : IDisposable
    {
        internal string Directory { get; } = Path.Combine(Path.GetTempPath(), "game-project-store-tests-" + Guid.NewGuid().ToString("N"));
        internal GameProjectStore Store { get; }

        internal StoreFixture()
        {
            System.IO.Directory.CreateDirectory(Directory);
            Store = new GameProjectStore(Path.Combine(Directory, "projects.json"));
        }

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
