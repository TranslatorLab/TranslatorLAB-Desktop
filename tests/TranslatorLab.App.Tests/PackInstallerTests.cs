using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using TranslatorLab.App;
using TranslatorLab.LanguagePackSetup;

namespace TranslatorLab.App.Tests;

// Exercise the installer against the exporter’s actual ZIP. The fixture's
// .exe and .py are data markers, never launched or imported by these tests.
public sealed class PackInstallerTests
{
    private const string Exe = "游戏 Sample.exe";
    private const string Language = "live_translator_schinese";
    private const string Metadata = "TranslatorLAB-pack.txt";
    private const string Hashes = "SHA256SUMS.txt";
    private const string Shortcut = "game/zz_translatorlab_switch.rpy";
    private const string Interpolation = "game/zz_translatorlab_interpolation.rpy";
    private const string Preferences = "game/zz_translatorlab_preferences.rpy";
    private const string Strings = "game/tl/" + Language + "/live_translator/strings.rpy";
    private const string Font = "game/fonts/live_translator/NotoSansCJKsc-Regular.otf";

    [Theory]
    [InlineData(true, "exe")]
    [InlineData(false, "root")]
    [InlineData(false, "game")]
    public async Task ExportInstallAndRepeatPreserveGameAndOnlyCopyPayload(bool creator, string selected)
    {
        using var f = new Fixture();
        await f.ExportAsync(creator);
        var info = PackInstaller.Read(f.Package);
        Assert.Equal(Language, info.Language);
        Assert.Equal("zh-CN", info.Target);
        Assert.Equal(2, info.Count);
        Assert.Equal(creator ? "" : Exe, info.GameExe);
        Assert.True(File.Exists(f.Source("Install.exe")));
        Assert.True(File.Exists(f.Source("Installer-source/PackInstaller.cs")));
        Assert.DoesNotContain(f.Root, File.ReadAllText(f.Source(Metadata)), StringComparison.OrdinalIgnoreCase);
        if (!creator) Assert.Contains("exeSha256=" + Digest(f.Destination(Exe)), File.ReadAllText(f.Source(Metadata)));
        var original = f.Snapshot();
        var selection = selected switch { "exe" => f.Destination(Exe), "game" => f.Destination("game"), _ => f.Game };
        Assert.Equal(f.Game, PackInstaller.ResolveGame(selection));
        var payload = Directory.GetFiles(f.Source("game"), "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(f.Package, path)).ToArray();
        Assert.Equal(payload.Length, PackInstaller.Install(f.Package, selection));
        var installed = f.Snapshot();
        Assert.Equal(original.Count + payload.Length, installed.Count);
        foreach (var pair in original) Assert.Equal(pair.Value, installed[pair.Key]);
        foreach (var relative in payload) Assert.Equal(Digest(f.Source(relative)), installed[relative]);
        Assert.Contains("你好", File.ReadAllText(f.Destination(Strings)));
        Assert.Equal(RenPyNativePackageService.StandaloneSwitch, File.ReadAllText(f.Destination(Shortcut)));
        Assert.Equal(Digest(f.Source(Preferences)), Digest(f.Destination(Preferences)));
        Assert.Equal(Digest(f.Source(Interpolation)), Digest(f.Destination(Interpolation)));
        Assert.False(File.Exists(f.Destination("Install.exe")));
        Assert.False(Directory.Exists(f.Destination("Installer-source")));
        var timestamp = new DateTime(2015, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(f.Destination(Strings), timestamp);
        f.Write(Strings + "c", "engine-generated file");
        Assert.Equal(0, PackInstaller.Install(f.Package, f.Game));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(f.Destination(Strings)));
        Assert.Equal("engine-generated file", File.ReadAllText(f.Destination(Strings + "c")));
    }

    [Fact]
    public async Task UpgradingLegacyPackOnlyAddsPreferencesAndKeepsCompiledScripts()
    {
        using var f = new Fixture();
        await f.ExportAsync();
        var script = File.ReadAllBytes(f.Source(Preferences));
        var sums = File.ReadAllBytes(f.Source(Hashes));
        var legacy = File.ReadAllLines(f.Source(Hashes))
            .Where(line => !line.EndsWith("  " + Preferences, StringComparison.Ordinal)).ToArray();
        File.Delete(f.Source(Preferences));
        File.WriteAllLines(f.Source(Hashes), legacy);
        Assert.True(PackInstaller.Install(f.Package, f.Game) > 0);
        Assert.False(File.Exists(f.Destination(Preferences)));
        f.Write(Shortcut + "c", "compiled switch");
        f.Write(Strings + "c", "compiled translations");
        var before = f.Snapshot();

        File.WriteAllBytes(f.Source(Preferences), script);
        File.WriteAllBytes(f.Source(Hashes), sums);
        Assert.Equal(1, PackInstaller.Install(f.Package, f.Game));
        Assert.Equal(script, File.ReadAllBytes(f.Destination(Preferences)));
        var installed = f.Snapshot();
        Assert.True(installed.Remove(Path.GetRelativePath(f.Game, f.Destination(Preferences))));
        Assert.Equal(before, installed);
        Assert.Equal(0, PackInstaller.Install(f.Package, f.Game));
    }

    [Fact]
    public async Task AddsOnlyMissingScreenFilesToOlderInstallation()
    {
        using var f = new Fixture();
        await f.ExportAsync(false);
        const string supplement = "game/tl/" + Language + "/live_translator/zz_translatorlab_supplement.rpy";
        var script = File.ReadAllBytes(f.Source(Interpolation));
        var hashes = File.ReadAllLines(f.Source(Hashes));
        File.Delete(f.Source(Interpolation));
        File.WriteAllLines(f.Source(Hashes), hashes.Where(row => !row.EndsWith("  " + Interpolation, StringComparison.Ordinal)));
        Assert.True(PackInstaller.Install(f.Package, f.Game) > 0);
        f.Write(Strings + "c", "existing compiled file");
        var before = f.Snapshot();
        File.WriteAllBytes(f.Source(Interpolation), script);
        File.WriteAllText(f.Source(supplement), "# test");
        File.WriteAllLines(f.Source(Hashes), hashes.Append(Digest(f.Source(supplement)) + "  " + supplement));
        Assert.Equal(2, PackInstaller.Install(f.Package, f.Game));
        Assert.Equal(0, PackInstaller.Install(f.Package, f.Game));
        var after = f.Snapshot();
        foreach (string path in new[] { Interpolation, supplement })
        {
            Assert.Equal(Digest(f.Source(path)), Digest(f.Destination(path)));
            Assert.True(after.Remove(Path.GetRelativePath(f.Game, f.Destination(path))));
        }
        Assert.Equal(before, after);
    }

    [Fact]
    public void RejectsUnrelatedOrIncompleteSelections()
    {
        using var f = new Fixture();
        Reject(() => PackInstaller.ResolveGame(f.Root));
        Reject(() => PackInstaller.ResolveGame(f.Destination("game/script.rpy")));
        Reject(() => PackInstaller.ResolveGame(f.Destination("game/saves")));
        Reject(() => PackInstaller.ResolveGame(f.Destination("missing.exe")));
        Directory.Delete(f.Destination("renpy"));
        Reject(() => PackInstaller.ResolveGame(f.Game));
        Directory.CreateDirectory(f.Destination("renpy"));
        File.Delete(f.Destination(Path.ChangeExtension(Exe, ".py")));
        Reject(() => PackInstaller.ResolveGame(f.Game));
        File.Delete(f.Destination(Exe));
        Reject(() => PackInstaller.ResolveGame(f.Destination("game")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalExportChecksGameNameAndContentsBeforeWriting(bool rename)
    {
        using var f = new Fixture();
        await f.ExportAsync();
        if (rename)
        {
            File.Move(f.Destination(Exe), f.Destination("Other.exe"));
            File.Move(f.Destination(Path.ChangeExtension(Exe, ".py")), f.Destination("Other.py"));
        }
        else File.AppendAllText(f.Destination(Exe), "different build");
        f.ExpectNoChanges();
    }

    [Theory]
    [InlineData(Shortcut)]
    [InlineData(Preferences)]
    [InlineData(Interpolation)]
    [InlineData(Strings)]
    [InlineData(Font)]
    [InlineData("Install.exe")]
    [InlineData(Metadata)]
    [InlineData(Hashes)]
    public async Task CorruptionDoesNotReachTheGame(string relative)
    {
        using var f = new Fixture();
        await f.ExportAsync();
        File.AppendAllText(f.Source(relative), "changed");
        f.ExpectNoChanges();
    }

    [Theory]
    [InlineData("schema", "9")]
    [InlineData("language", "../outside")]
    [InlineData("count", "0")]
    [InlineData("count", "-1")]
    [InlineData("exe", "../Other.exe")]
    [InlineData("exeSha256", "invalid")]
    public async Task IndependentlyValidatesMetadataEvenWithMatchingDigest(string key, string value)
    {
        using var f = new Fixture();
        await f.ExportAsync();
        var lines = File.ReadAllLines(f.Source(Metadata));
        var index = Array.FindIndex(lines, line => line.StartsWith(key + "=", StringComparison.Ordinal));
        Assert.True(index >= 0);
        lines[index] = key + "=" + value;
        File.WriteAllText(f.Source(Metadata), string.Join('\n', lines) + "\n");
        f.UpdateChecksum(Metadata);
        f.ExpectNoChanges();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("traversal")]
    [InlineData("extra")]
    [InlineData("listed-extra")]
    public async Task RejectsIncompleteOrExpandedManifest(string damage)
    {
        using var f = new Fixture();
        await f.ExportAsync();
        var sums = f.Source(Hashes);
        var line = File.ReadAllLines(sums).Single(s => s.EndsWith("  " + Strings, StringComparison.Ordinal));
        switch (damage)
        {
            case "missing": File.Delete(f.Source(Strings)); break;
            case "duplicate": File.AppendAllText(sums, line + "\n"); break;
            case "traversal": File.AppendAllText(sums, line[..66] + "game/../unexpected.rpy\n"); break;
            default:
                const string extra = "game/extra.rpy";
                File.WriteAllText(f.Source(extra), "not a translation");
                if (damage == "listed-extra") File.AppendAllText(sums, Digest(f.Source(extra)) + "  " + extra + "\n");
                break;
        }
        f.ExpectNoChanges();
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("directory")]
    [InlineData("compiled")]
    [InlineData("preferences")]
    [InlineData("compiled-preferences")]
    public async Task RefusesConflictsAndLeavesUserContentAlone(string conflict)
    {
        using var f = new Fixture();
        await f.ExportAsync();
        if (conflict == "directory") Directory.CreateDirectory(f.Destination(Shortcut));
        else if (conflict == "preferences" || conflict == "compiled-preferences")
            f.Write(conflict == "preferences" ? Preferences : Preferences + "c", "preexisting content");
        else f.Write(conflict == "compiled" ? Strings + "c" : Shortcut, "preexisting content");
        f.ExpectNoChanges();
        if (conflict == "directory") Assert.True(Directory.Exists(f.Destination(Shortcut)));
    }

    [Fact]
    public async Task MidInstallFailureRollsBackOnlyNewFiles()
    {
        using var f = new Fixture();
        await f.ExportAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(f.Destination(Font))!);
        File.Copy(f.Source(Font), f.Destination(Font));
        var before = f.Snapshot();
        var copied = 0;
        Assert.Throws<IOException>(() => PackInstaller.Install(f.Package, f.Game, path =>
        {
            Assert.True(File.Exists(path));
            Assert.NotEqual(f.Destination(Font), path);
            if (++copied == 2) throw new IOException("simulated write failure");
        }));
        Assert.Equal(2, copied);
        Assert.Equal(before, f.Snapshot());
        Assert.True(PackInstaller.Install(f.Package, f.Game) > 0);
    }

    [Fact]
    public async Task DoesNotFollowDestinationJunction()
    {
        using var f = new Fixture();
        await f.ExportAsync();
        var outside = Directory.CreateDirectory(Path.Combine(f.Root, "outside")).FullName;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = f.Root,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "/d", "/c", "mklink", "/J", Path.Combine(f.Game, "game", "tl"), outside })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);
        Assert.Equal(0, process.ExitCode);
        try
        {
            Reject(() => PackInstaller.Install(f.Package, f.Game));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
            Assert.False(File.Exists(f.Destination(Shortcut)));
        }
        finally { Directory.Delete(f.Destination("game/tl")); }
    }

    private static void Reject(Action action)
    {
        var error = Record.Exception(action);
        Assert.True(error is IOException or InvalidDataException or ArgumentException,
            error?.ToString() ?? "Expected the installer to reject this operation.");
    }

    private static string Digest(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tl-language-");
        public string Root => _root.FullName;
        public string Package => Path.Combine(Root, "解压 语言包");
        public string Game => Path.Combine(Root, "游戏副本");
        public string Source(string relative) => Path.Combine(Package, relative);
        public string Destination(string relative) => Path.Combine(Game, relative);
        public void Write(string relative, string value)
        {
            var path = Destination(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
        }

        public Fixture()
        {
            Directory.CreateDirectory(Destination("renpy"));
            Write(Exe, "MZ synthetic player");
            Write(Path.ChangeExtension(Exe, ".py"), "# test loader");
            Write("game/script.rpy", "label start:\n    return\n");
            Write("game/saves/persistent", "user save");
            Write("game/archive.rpa", "game archive");
        }

        public async Task ExportAsync(bool creator = false)
        {
            var resources = Directory.CreateDirectory(Path.Combine(Root, "resources")).FullName;
            File.WriteAllText(Path.Combine(resources, "NotoSansCJKsc-Regular.otf"), "OTTO-synthetic");
            File.WriteAllText(Path.Combine(resources, "OFL.txt"), "SIL OPEN FONT LICENSE\nSynthetic fixture only.\n");
            var original = Directory.CreateDirectory(Path.Combine(Root, "original", "game")).FullName;
            var store = new RenPyNativeTranslationStore(original, "en", "zh-CN", sourceLayerResolved: true);
            var exporter = new RenPyNativePackageService(resources);
            var zip = Path.Combine(Root, "导出.zip");
            var text = new Dictionary<string, string> { ["Hello"] = "你好", ["Goodbye"] = "再见" };
            if (creator) await exporter.ExportCreatorAsync(store, text, zip, "test report", default);
            else
            {
                var originalExe = Path.Combine(Root, "original", Exe);
                File.Copy(Destination(Exe), originalExe);
                var cache = new TranslationCache(Path.Combine(Root, "cache.json"), store);
                foreach (var row in text) cache.Set("en", "zh-CN", "dialogue", row.Key, row.Value);
                await exporter.ExportAsync(cache, "zh-CN", zip, gameExecutable: originalExe);
            }
            ZipFile.ExtractToDirectory(zip, Package);
        }

        public SortedDictionary<string, string> Snapshot() => new(Directory
            .EnumerateFiles(Game, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(Game, file), Digest), StringComparer.Ordinal);

        public void ExpectNoChanges()
        {
            var before = Snapshot();
            Reject(() => PackInstaller.Install(Package, Game));
            Assert.Equal(before, Snapshot());
        }

        public void UpdateChecksum(string relative)
        {
            var sums = Source(Hashes);
            var lines = File.ReadAllLines(sums);
            var index = Array.FindIndex(lines, s => s.EndsWith("  " + relative, StringComparison.Ordinal));
            Assert.True(index >= 0);
            lines[index] = Digest(Source(relative)) + "  " + relative;
            File.WriteAllText(sums, string.Join('\n', lines) + "\n");
        }

        public void Dispose() => _root.Delete(true);
    }
}
