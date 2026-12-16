using System.IO.Compression;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPyLegacyLaunchTests
{
    private const string LegacyMain = "def load_rpe(fn):\n    zfn.read('autorun.py')\nfor dir in renpy.config.searchpath:\n    if fn.endswith('.rpe'): load_rpe(fn)\n";

    [Fact]
    public void LegacyEngineUsesExtensionAndKeepsRenderingUnsupported()
    {
        WithGame(LegacyMain, game =>
        {
            Assert.Equal(RenPyBridgeLoadMode.LegacyExtension, game.RenPyBridgeMode);
            var rendering = GameDetector.GetRenPyRenderingCompatibility(game);
            Assert.False(rendering.CanAttempt);
            Assert.Equal("6.99.14", rendering.EngineVersion);
            Assert.Equal("renpy_version_unsupported", rendering.ReasonCode);
            var info = new GameLauncher().CreateStartInfo(game, 12345, new AppSettings { PrimaryTranslationEngine = "test" }, "cache.json",
                install: false, diagnosticBridgeDirectory: Path.Combine(game.RootDirectory, "external"));
            Assert.Equal(Path.Combine(game.RootDirectory, "external"), info.Environment[RenPyLegacyBridgeInstaller.EnvironmentKey]);
            Assert.Empty(Directory.GetFiles(game.DataDirectory));
            Assert.Equal(game.ExecutablePath, info.FileName);
        });
    }

    [Fact]
    public void SearchPathCapableEngineDoesNotInstallLegacyExtension()
    {
        WithGame(LegacyMain + "\n# RENPY_SEARCHPATH", game =>
        {
            Assert.Equal(RenPyBridgeLoadMode.SearchPath, game.RenPyBridgeMode);
            var info = new GameLauncher().CreateStartInfo(game, 12345, new AppSettings { PrimaryTranslationEngine = "test" }, "cache.json",
                install: false, diagnosticBridgeDirectory: Path.Combine(game.RootDirectory, "external"));
            Assert.False(info.Environment.ContainsKey(RenPyLegacyBridgeInstaller.EnvironmentKey));
            Assert.Empty(Directory.GetFiles(game.DataDirectory));
        });
    }

    [Fact]
    public void MissingBothEntryPointsIsStillRejected()
    {
        Assert.Contains("扩展加载入口", Assert.Throws<InvalidOperationException>(() =>
            WithGame("# unknown engine", _ => { })).Message);
    }

    [Fact]
    public void ExtensionInstallationIsIdempotentAndContainsOnlyItsBootstrap()
    {
        WithGame(LegacyMain, game =>
        {
            var original = Path.Combine(game.DataDirectory, "original.rpy");
            File.WriteAllText(original, "# original game");
            RenPyLegacyBridgeInstaller.Prepare(game.DataDirectory, true);
            var path = Path.Combine(game.DataDirectory, RenPyLegacyBridgeInstaller.FileName);
            var stamp = File.GetLastWriteTimeUtc(path);
            RenPyLegacyBridgeInstaller.Prepare(game.DataDirectory, true);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
            using var archive = ZipFile.OpenRead(path);
            Assert.Equal("autorun.py", Assert.Single(archive.Entries).FullName);
            Assert.Equal("# original game", File.ReadAllText(original));
            Assert.Equal(2, Directory.GetFiles(game.DataDirectory).Length);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForeignExtensionIsNeverOverwrittenEvenDuringDiagnostics(bool install)
    {
        WithGame(LegacyMain, game =>
        {
            var path = Path.Combine(game.DataDirectory, RenPyLegacyBridgeInstaller.FileName);
            File.WriteAllText(path, "foreign file");
            Assert.Throws<IOException>(() => RenPyLegacyBridgeInstaller.Prepare(game.DataDirectory, install));
            Assert.Equal("foreign file", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(game.DataDirectory));
        });
    }

    private static void WithGame(string main, Action<GameInfo> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "translator-legacy-launch-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "renpy"));
        Directory.CreateDirectory(Path.Combine(root, "game"));
        try
        {
            var exe = Path.Combine(root, "Legacy Game.exe");
            File.WriteAllText(exe, "fixture");
            File.WriteAllText(Path.ChangeExtension(exe, ".py"), "# bootstrap");
            File.WriteAllText(Path.Combine(root, "renpy", "__init__.py"), "version_tuple = (6, 99, 14, 3, vc_version)");
            File.WriteAllText(Path.Combine(root, "renpy", "main.py"), main);
            action(GameDetector.Detect(exe));
        }
        finally { Directory.Delete(root, true); }
    }
}
