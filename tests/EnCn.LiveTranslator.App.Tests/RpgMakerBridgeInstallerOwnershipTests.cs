using System.Security.Cryptography;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RpgMakerBridgeInstallerOwnershipTests
{
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "rpgm-ownership-" + Guid.NewGuid().ToString("N"));
        public string List => Path.Combine(Root, "js", "plugins.js");
        public string Plugin => Path.Combine(Root, "js", "plugins", "EN_CN_LiveTranslator_RPGMaker.js");
        public string Manifest => Plugin + ".en-cn-live-translator.json";
        public string Payload => Path.Combine(Root, "payload.js");
        public Fixture()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Plugin)!);
            File.WriteAllText(List, "var $plugins = [];\n");
            File.WriteAllText(Payload, "/* bridge v1 */");
        }
        public void Install() => new RpgMakerBridgeInstaller().Install(Root, Payload);
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
    }

    [Fact]
    public void UnknownSameNamePayloadStopsBeforeAnyGameWrite()
    {
        using var fixture = new Fixture();
        File.WriteAllText(fixture.Plugin, "/* hand-edited adapter */");
        var originalList = File.ReadAllBytes(fixture.List);
        var originalPlugin = File.ReadAllBytes(fixture.Plugin);
        Assert.Throws<IOException>(fixture.Install);
        Assert.Equal(originalList, File.ReadAllBytes(fixture.List));
        Assert.Equal(originalPlugin, File.ReadAllBytes(fixture.Plugin));
        Assert.False(File.Exists(fixture.Manifest));
        Assert.False(File.Exists(fixture.List + ".en-cn-live-translator.bak"));
    }

    [Fact]
    public void ManualEditsToManagedPayloadAreNotAdoptedOnUpgrade()
    {
        using var fixture = new Fixture();
        fixture.Install();
        File.WriteAllText(fixture.Plugin, "/* user's compatibility fix */");
        File.WriteAllText(fixture.Payload, "/* bridge v2 */");
        var manifest = File.ReadAllBytes(fixture.Manifest);
        Assert.Throws<IOException>(fixture.Install);
        Assert.Equal("/* user's compatibility fix */", File.ReadAllText(fixture.Plugin));
        Assert.Equal(manifest, File.ReadAllBytes(fixture.Manifest));
    }

    [Fact]
    public void KnownUpgradePreservesPreviousPayloadAndFirstListBackup()
    {
        using var fixture = new Fixture();
        var originalList = File.ReadAllBytes(fixture.List);
        fixture.Install();
        var previous = File.ReadAllBytes(fixture.Plugin);
        File.WriteAllText(fixture.Payload, "/* bridge v2 */");
        fixture.Install();
        fixture.Install();
        var backup = fixture.Plugin + ".en-cn-live-translator." + Convert.ToHexString(SHA256.HashData(previous)).ToLowerInvariant() + ".bak";
        Assert.Equal(previous, File.ReadAllBytes(backup));
        Assert.Equal(originalList, File.ReadAllBytes(fixture.List + ".en-cn-live-translator.bak"));
        Assert.Equal("/* bridge v2 */", File.ReadAllText(fixture.Plugin));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(fixture.Plugin)!, "*.bak"));
    }

    [Fact]
    public void FailedFirstRegistrationRestoresAbsentPayloadAndManifest()
    {
        using var fixture = new Fixture();
        var originalList = File.ReadAllBytes(fixture.List);
        using var held = new FileStream(fixture.List, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.True(Record.Exception(fixture.Install) is IOException or UnauthorizedAccessException);
        Assert.Equal(originalList, File.ReadAllBytes(fixture.List));
        Assert.False(File.Exists(fixture.Plugin));
        Assert.False(File.Exists(fixture.Manifest));
        Assert.Equal(originalList, File.ReadAllBytes(fixture.List + ".en-cn-live-translator.bak"));
    }

    [Fact]
    public void FailedUpgradeRestoresOldPayloadAndOwnershipBytes()
    {
        using var fixture = new Fixture();
        fixture.Install();
        var oldPlugin = File.ReadAllBytes(fixture.Plugin);
        var oldManifest = File.ReadAllBytes(fixture.Manifest);
        File.WriteAllText(fixture.List, "var $plugins = [];\n");
        File.WriteAllText(fixture.Payload, "/* bridge v2 */");
        using var held = new FileStream(fixture.List, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.True(Record.Exception(fixture.Install) is IOException or UnauthorizedAccessException);
        Assert.Equal(oldPlugin, File.ReadAllBytes(fixture.Plugin));
        Assert.Equal(oldManifest, File.ReadAllBytes(fixture.Manifest));
    }

    [Fact]
    public void RepeatedMarkerBlocksAreRejectedBeforeOwnershipOrBackups()
    {
        using var fixture = new Fixture();
        File.AppendAllText(fixture.List, "// EN-CN LIVE TRANSLATOR BEGIN\n// EN-CN LIVE TRANSLATOR END\n// EN-CN LIVE TRANSLATOR BEGIN\n// EN-CN LIVE TRANSLATOR END\n");
        Assert.Throws<InvalidOperationException>(fixture.Install);
        Assert.False(File.Exists(fixture.Plugin));
        Assert.False(File.Exists(fixture.Manifest));
    }
}
