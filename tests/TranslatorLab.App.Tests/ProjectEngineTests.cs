using System.Text.Json;
using TranslatorLab.App;
using static TranslatorLab.App.ProjectEngineClassifier;

namespace TranslatorLab.App.Tests;

public sealed class ProjectEngineTests : IDisposable
{
    private readonly string? _previous = GameLibrary.IsolatedRoot.Value;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("project-engine-");

    public ProjectEngineTests() => GameLibrary.IsolatedRoot.Value = _root.CreateSubdirectory("library").FullName;

    public void Dispose()
    {
        GameLibrary.IsolatedRoot.Value = _previous;
        _root.Delete(true);
    }

    private string PathOf(string name) => Path.GetFullPath(Path.Combine(_root.FullName, name));
    private string Touch(string name, string text = "")
    {
        var path = PathOf(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Theory]
    [InlineData("RenPy", "RenPy")]
    [InlineData("RpgMakerMv", "RpgMaker")]
    [InlineData("RpgMakerMz", "RpgMaker")]
    [InlineData("UnityMono", "Unity")]
    [InlineData("UnityIl2Cpp", "Unity")]
    [InlineData("Godot", "Godot")]
    [InlineData("700", "Unknown")]
    public void MapsAdapterKindsToFamilies(string kind, string family) =>
        Assert.Equal(family, FromKind(Enum.Parse<GameEngineKind>(kind)).ToString());

    [Theory]
    [InlineData("Story.exe")]
    [InlineData("Story-32.exe")]
    public void RequiresTheMatchingRenPyLauncher(string name)
    {
        _root.CreateSubdirectory("game");
        _root.CreateSubdirectory("renpy");
        Touch("Other.py");
        var exe = Touch(name);
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
        Touch("Story.py", "raise Exception()");
        Assert.Equal(ProjectEngine.RenPy, Detect(exe));
    }

    [Theory]
    [InlineData("Story_Data/Managed/UnityEngine.CoreModule.dll")]
    [InlineData("GameAssembly.dll")]
    [InlineData("Story_Data/il2cpp_data/Metadata/global-metadata.dat")]
    public void UnityRequiresMatchingDataAndNeverSelectsCrashHelpers(string evidence)
    {
        Touch("UnityPlayer.dll");
        var exe = Touch("Story.exe");
        Touch(evidence);
        _root.CreateSubdirectory("Story_Data");
        Assert.Equal(ProjectEngine.Unity, Detect(exe));
        Assert.Equal(ProjectEngine.Unknown, Detect(Touch("Other.exe")));
        Assert.Equal(ProjectEngine.Unknown, Detect(Touch("UnityCrashHandler64.exe")));
    }

    [Theory]
    [InlineData("www/", "rpg")]
    [InlineData("", "rmmz")]
    public void RpgMakerTakesPrecedenceOverHtmlHost(string folder, string prefix)
    {
        var exe = Touch("Game.exe");
        Touch("nw.dll");
        Touch(folder + "package.json", """{"main":"index.html"}""");
        Touch(folder + "index.html");
        _root.CreateSubdirectory(folder + "data");
        Touch(folder + "js/" + prefix + "_core.js");
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
        Touch(folder + "js/" + prefix + "_objects.js");
        Assert.Equal(ProjectEngine.RpgMaker, Detect(exe));
    }

    [Theory]
    [InlineData("", "index.html")]
    [InlineData("", "./www/index.html")]
    [InlineData("www/", "index.html")]
    public void HtmlRequiresLocalWebRuntimeAndExplicitEntry(string packageRoot, string main)
    {
        var exe = Touch("Book.exe");
        Touch("index.html");
        Touch("www/index.html");
        Touch(packageRoot + "package.json", JsonSerializer.Serialize(new { main }));
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
        Touch("nw.dll");
        Assert.Equal(ProjectEngine.Html, Detect(exe));
    }

    [Theory]
    [InlineData("../index.html")]
    [InlineData("https://example.invalid/index.html")]
    [InlineData("not-there.html")]
    [InlineData("www/../index.html")]
    public void HtmlIgnoresUnrelatedPagesAndExternalReferences(string main)
    {
        var exe = Touch("Book.exe");
        Touch("index.html");
        Touch("nw.dll");
        Touch("package.json", JsonSerializer.Serialize(new { main }));
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
    }

    [Theory]
    [InlineData("Book.pck")]
    [InlineData("Book.exe.pck")]
    [InlineData("Book.exe")]
    public void GodotChecksTheHeaderAndEmbeddedOffset(string file)
    {
        var exe = Touch("Book.exe");
        Touch(file, "arbitrary data that ends with GDPC");
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
        using (var writer = new BinaryWriter(File.Create(PathOf(file))))
        {
            if (file == "Book.exe") writer.Write(new byte[256]);
            writer.Write("GDPC"u8);
            writer.Write(3);
            writer.Write(4);
            writer.Write(new byte[8]);
            if (file == "Book.exe")
            {
                writer.Write(20L);
                writer.Write("GDPC"u8);
            }
        }
        Assert.Equal(ProjectEngine.Godot, Detect(exe));
    }

    [Theory]
    [InlineData("Quest.pak")]
    [InlineData("Quest.utoc")]
    public void UnrealRecognizesBothTheLauncherAndThePackagedPlayer(string package)
    {
        var stub = Touch("Quest.exe");
        var player = Touch("Quest/Binaries/Win64/Quest-Win64-Shipping.exe");
        Touch("Quest/Content/Paks/" + package);
        Assert.Equal(ProjectEngine.Unknown, Detect(stub));
        _root.CreateSubdirectory("Engine");
        Assert.Equal(ProjectEngine.Unreal, Detect(stub));
        Assert.Equal(ProjectEngine.Unreal, Detect(player));
        Assert.Equal(ProjectEngine.Unknown, Detect(Touch("Quest/Binaries/Win64/Helper.exe")));
    }

    [Fact]
    public void MissingProjectUsesOnlyAnExactLibraryBinding()
    {
        var exe = PathOf("absent/Game.exe");
        string key = GameLibrary.Hash(exe.ToUpperInvariant());
        var file = Path.Combine(GameLibrary.Root, "Index", key + ".json");
        void Bind(string path, string engine) =>
            GameLibrary.Atomic(file, new LibraryBinding(path, key, engine, null, null, null));

        Bind(PathOf("other/Game.exe"), "RenPy");
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
        Bind(exe.ToUpperInvariant(), "RpgMakerMz");
        var bytes = File.ReadAllBytes(file);
        Assert.Equal(ProjectEngine.RpgMaker, Detect(exe));
        Assert.Equal(bytes, File.ReadAllBytes(file));
        Bind(exe, "Unknown");
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
        File.WriteAllText(file, "{");
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
        File.WriteAllText(file, " " + new string(' ', 65536));
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
    }

    [Fact]
    public void MismatchedLegacyImportCannotLabelAnUnrelatedGame()
    {
        var exe = PathOf("gone/Game.exe");
        var file = Path.Combine(GameLibrary.ArchivePath(exe), "import.json");
        void Import(string path) => GameLibrary.Atomic(file,
            new LegacyArchive.Record(path, GameEngineKind.UnityMono, new(), null));
        Import(PathOf("other/Game.exe"));
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
        Import(exe);
        Assert.Equal(ProjectEngine.Unity, Detect(exe));
        Touch("gone/Game.exe");
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
    }

    [Fact]
    public void GenericNamesAndUnsupportedPathsStayUnknown()
    {
        var exe = Touch("RPGM/Game.exe");
        Assert.Equal(ProjectEngine.Unknown, Detect(exe));
        Assert.Equal(ProjectEngine.Unknown, Detect(@"\\?\" + exe));
        Assert.Equal(ProjectEngine.Unknown, Detect("RPGM/Game.exe"));
        Assert.Equal(ProjectEngine.Unknown, Detect(string.Empty));
        Assert.Equal(ProjectEngine.Unknown, Detect(PathOf("Story.exe:another.exe")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(GameLibrary.Root));
    }
}
