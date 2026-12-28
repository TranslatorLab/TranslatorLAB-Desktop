using System.Diagnostics;
using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class GodotPackV4Tests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("godot-v4-");
    private readonly string exe;
    private readonly string? previous = GameLibrary.IsolatedRoot.Value;

    public GodotPackV4Tests()
    {
        exe = Path.Combine(root.CreateSubdirectory("source").FullName, Guid.NewGuid().ToString("N") + ".exe");
        GameLibrary.IsolatedRoot.Value = Path.Combine(root.FullName, "library");
    }

    public void Dispose()
    {
        GameLibrary.IsolatedRoot.Value = previous;
        root.Delete(true);
    }

    // Header-only AMD64 player marker. No code, entry point or game assets.
    private string Pack(bool embedded = true, int version = 4, int minor = 7, int options = 2,
        int entryFlags = 0, string extra = "maps/title.csv", long? offset = null,
        long? size = null, long? directory = null, int count = 2)
    {
        using (var pe = new BinaryWriter(File.Create(exe)))
        {
            pe.Write("MZ"u8);
            pe.BaseStream.Position = 60;
            pe.Write(128);
            pe.BaseStream.Position = 128;
            pe.Write(0x4550);
            pe.Write((ushort)0x8664);
            pe.Write((ushort)1);
            pe.Write(new byte[12]);
            pe.Write((ushort)240);
            pe.Write((ushort)2);
            pe.Write((ushort)0x20b);
            pe.Write(new byte[238]);
            pe.Write("pck"u8);
            pe.BaseStream.SetLength(512);
        }
        var path = embedded ? exe : Path.ChangeExtension(exe, ".pck");
        using var file = new BinaryWriter(File.Open(path, FileMode.Append, FileAccess.Write));
        var start = file.BaseStream.Position;
        file.Write("GDPC"u8);
        file.Write(version);
        file.Write(4);
        file.Write(minor);
        file.Write(2);
        file.Write(options);
        file.Write(112L);
        file.Write(directory ?? 160L);
        file.Write(new byte[72]);
        file.Write("ECFG"u8);
        file.Write(0);
        var table = "key,en\nTITLE,Station\n"u8;
        file.Write(table);
        file.BaseStream.Position = start + 160;
        file.Write(count);
        void Record(string name, long relative, long length, int flags)
        {
            var bytes = Encoding.UTF8.GetBytes(name);
            int padding = (4 - bytes.Length % 4) % 4;
            file.Write(bytes.Length + padding);
            file.Write(bytes);
            file.Write(new byte[padding]);
            file.Write(relative);
            file.Write(length);
            file.Write(new byte[16]);
            file.Write(flags);
        }
        Record("project.binary", 0, 8, 0);
        Record(extra, offset ?? 8, size ?? table.Length, entryFlags);
        if (embedded)
        {
            file.Write(file.BaseStream.Position - start);
            file.Write("GDPC"u8);
        }
        return path;
    }

    [Theory]
    [InlineData(true, 2)]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public void PlainV4UsesRelativeBasesAndThePrivateLiveBridge(bool embedded, int options)
    {
        var path = Pack(embedded, options: options);
        var original = File.ReadAllBytes(path);
        var game = GameDetector.Detect(exe);
        Assert.Equal(GameEngineKind.Godot, game.Engine);
        Assert.Equal("4.7.2", game.Version);
        Assert.Equal("key,en\nTITLE,Station\n"u8.ToArray(), GodotLocalizationPack.Read(path, default)["title.csv"]);
        var launch = new ProcessStartInfo();
        GodotGameAdapter.ConfigureLaunch(game, launch, true);
        Assert.True(GameLibrary.Inside(GameLibrary.Root, launch.FileName));
        Assert.True(File.Exists(Path.Combine(launch.WorkingDirectory, "override.cfg")));
        Assert.True(File.Exists(Path.Combine(launch.WorkingDirectory, "live_translator_bridge.gd")));
        Assert.False(File.Exists(Path.Combine(game.RootDirectory, "override.cfg")));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task CompiledScenesAloneAreLiveOnlyAndNeverAnEmptyOfflineSuccess()
    {
        Pack(extra: "game/dialogue/sample.tres.remap");
        var settings = new AppSettings { GameExecutable = exe, SourceLanguage = "auto", TargetLanguage = "zh-CN" };
        var game = GameDetector.Detect(exe);
        Assert.Null(StaticAdapterCatalog.For(game, settings, GameLibrary.Root));
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => TranslationRuntime.StartOfflineAsync(settings, null, CancellationToken.None));
        Assert.Contains("运行时", error.Message);
        Assert.Null(GameLibrary.Current(exe));
    }

    [Theory]
    [InlineData(5, 7, 2, 0)]
    [InlineData(4, 6, 2, 0)]
    [InlineData(4, 8, 2, 0)]
    [InlineData(4, 7, 3, 0)]
    [InlineData(4, 7, 6, 0)]
    [InlineData(4, 7, 8, 0)]
    [InlineData(4, 7, 2, 1)]
    [InlineData(4, 7, 2, 2)]
    [InlineData(4, 7, 2, 4)]
    public void RejectsUnsupportedVersionsFlagsAndPartialPacks(int version, int minor, int options, int flags) =>
        Rejected(Pack(version: version, minor: minor, options: options, entryFlags: flags));

    [Fact]
    public void BoundsEveryRecordBeforeOpeningAnyResource()
    {
        Rejected(Pack(offset: -1));
        Rejected(Pack(offset: 48));
        Rejected(Pack(size: long.MaxValue));
        Rejected(Pack(directory: 90));
        Rejected(Pack(directory: long.MaxValue));
        Rejected(Pack(count: 250001));
        Rejected(Pack(count: 3));
    }

    private void Rejected(string path)
    {
        Assert.Null(GodotGameAdapter.TryDetect(exe, Path.GetDirectoryName(exe)!));
        Assert.Throws<InvalidDataException>(() => GodotLocalizationPack.Read(path, default));
    }

    [Theory]
    [InlineData("override.cfg")]
    [InlineData("native.gdextension")]
    [InlineData("live_translator_bridge.gd")]
    [InlineData(".godot/mono/assembly.dll")]
    public void RuntimeCollisionsRemainBlocked(string name)
    {
        Pack(extra: name);
        Assert.Null(GodotGameAdapter.TryDetect(exe, Path.GetDirectoryName(exe)!));
    }
}
