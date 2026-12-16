using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

[CollectionDefinition("Package path working directory", DisableParallelization = true)]
public sealed class PackagePathCollection;

[Collection("Package path working directory")]
public sealed class PackagePathsTests
{
    private const string Marker = "{\"schemaVersion\":1,\"product\":\"EN-CN Live Translator\",\"layout\":\"app-resources\",\"version\":\"1.4.1\"}";

    [Theory]
    [InlineData("bridge/bridge.rpy")]
    [InlineData("bridge/rpgmaker/EN_CN_LiveTranslator_RPGMaker.js")]
    [InlineData("unity-loader/BepInEx/plugins/EnCn.LiveTranslator.UnityPlugin.dll")]
    public void PackagedAppUsesDeclaredSiblingResources(string relative)
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("中文 Software/app");
        directory.Write("中文 Software/package-layout.json", Marker);
        var expected = directory.Write("中文 Software/resources/" + relative, "packaged");

        Assert.Equal(expected, PackagePaths.ResolveResourceFile(relative, app));
    }

    [Theory]
    [InlineData("bridge/bridge.rpy")]
    [InlineData("bridge/rpgmaker/EN_CN_LiveTranslator_RPGMaker.js")]
    [InlineData("unity-loader/BepInEx/core/BepInEx.dll")]
    public void DevelopmentOutputFindsItsOwnResources(string relative)
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("bin/x64/Release/net8.0-windows");
        var expected = directory.Write("bin/x64/Release/net8.0-windows/resources/" + relative, "development");

        Assert.Equal(expected, PackagePaths.ResolveResourceFile(relative, app));
    }

    [Theory]
    [InlineData("bridge/bridge.rpy")]
    [InlineData("bridge/rpgmaker/EN_CN_LiveTranslator_RPGMaker.js")]
    [InlineData("unity-loader/BepInEx/core/BepInEx.dll")]
    public void ExistingFlatPayloadRemainsCompatible(string relative)
    {
        using var directory = new TemporaryDirectory();
        var expected = directory.Write(relative, "legacy");

        Assert.Equal(expected, PackagePaths.ResolveResourceFile(relative, directory.Path));
    }

    [Fact]
    public void DeclaredPackageIgnoresStaleResourcesInsideApp()
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("app");
        directory.Write("package-layout.json", Marker);
        directory.Write("app/resources/bridge/bridge.rpy", "stale development");
        directory.Write("app/bridge/bridge.rpy", "stale legacy");
        var expected = directory.Write("resources/bridge/bridge.rpy", "current");

        Assert.Equal(expected, PackagePaths.ResolveResourceFile("bridge/bridge.rpy", app));
    }

    [Fact]
    public void MissingPackagedFileDoesNotUseStaleDevelopmentOrLegacyCopies()
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("app");
        directory.Write("package-layout.json", Marker);
        directory.Write("app/resources/bridge/bridge.rpy", "stale development");
        directory.Write("app/bridge/bridge.rpy", "stale legacy");

        var error = Assert.Throws<FileNotFoundException>(() => PackagePaths.ResolveResourceFile("bridge/bridge.rpy", app));

        Assert.Equal(System.IO.Path.Combine(directory.Path, "resources", "bridge", "bridge.rpy"), error.FileName);
        Assert.Contains("完整解压", error.Message);
    }

    [Fact]
    public void MissingDevelopmentFileDoesNotUseLegacyCopy()
    {
        using var directory = new TemporaryDirectory();
        directory.Directory("resources");
        directory.Write("bridge/bridge.rpy", "stale legacy");

        var error = Assert.Throws<FileNotFoundException>(() => PackagePaths.ResolveResourceFile("bridge/bridge.rpy", directory.Path));

        Assert.Equal(System.IO.Path.Combine(directory.Path, "resources", "bridge", "bridge.rpy"), error.FileName);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":2,\"product\":\"EN-CN Live Translator\",\"layout\":\"app-resources\"}")]
    [InlineData("{\"schemaVersion\":\"1\",\"product\":\"EN-CN Live Translator\",\"layout\":\"app-resources\"}")]
    [InlineData("{\"schemaVersion\":1,\"product\":\"Other software\",\"layout\":\"app-resources\"}")]
    [InlineData("{\"schemaVersion\":1,\"product\":null,\"layout\":\"app-resources\"}")]
    [InlineData("{\"schemaVersion\":1,\"product\":\"EN-CN Live Translator\",\"layout\":\"other-layout\"}")]
    public void InvalidMarkerRejectsAllFallbacks(string marker)
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("app");
        directory.Write("package-layout.json", marker);
        directory.Write("resources/bridge/bridge.rpy", "sibling");
        directory.Write("app/resources/bridge/bridge.rpy", "development");
        directory.Write("app/bridge/bridge.rpy", "legacy");

        var error = Assert.Throws<InvalidDataException>(() => PackagePaths.ResolveResourceFile("bridge/bridge.rpy", app));

        Assert.Contains("package-layout.json", error.Message);
    }

    [Fact]
    public void OversizedMarkerIsRejectedBeforeParsing()
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("app");
        directory.Write("package-layout.json", Marker + new string(' ', 16 * 1024));

        Assert.Throws<InvalidDataException>(() => PackagePaths.ResolveResourceFile("bridge/bridge.rpy", app));
    }

    [Fact]
    public void MissingMarkerDoesNotLoadSiblingResources()
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("app");
        directory.Write("resources/bridge/bridge.rpy", "unidentified sibling");

        Assert.Throws<FileNotFoundException>(() => PackagePaths.ResolveResourceFile("bridge/bridge.rpy", app));
    }

    [Fact]
    public void DoesNotSearchMarkedAncestorsAboveImmediatePackage()
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("nested/app");
        directory.Write("package-layout.json", Marker);
        directory.Write("resources/bridge/bridge.rpy", "unrelated ancestor");

        Assert.Throws<FileNotFoundException>(() => PackagePaths.ResolveResourceFile("bridge/bridge.rpy", app));
    }

    [Fact]
    public void ParentMarkerOnlyAppliesToAppDirectory()
    {
        using var directory = new TemporaryDirectory();
        var output = directory.Directory("output");
        directory.Write("package-layout.json", Marker);
        directory.Write("resources/bridge/bridge.rpy", "unrelated parent");

        Assert.Throws<FileNotFoundException>(() => PackagePaths.ResolveResourceFile("bridge/bridge.rpy", output));
    }

    [Theory]
    [InlineData("app", true)]
    [InlineData("bin", false)]
    public void ResourcePathsAreIndependentOfWorkingDirectory(string leaf, bool packaged)
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("installation/" + leaf);
        if (packaged) directory.Write("installation/package-layout.json", Marker);
        var expected = directory.Write("installation/" + (packaged ? "" : leaf + "/") + "resources/bridge/bridge.rpy", "correct");
        var current = directory.Directory("unrelated working directory");
        directory.Write("unrelated working directory/package-layout.json", Marker);
        directory.Write("unrelated working directory/resources/bridge/bridge.rpy", "incorrect");
        var previous = System.IO.Directory.GetCurrentDirectory();
        try
        {
            System.IO.Directory.SetCurrentDirectory(current);
            Assert.Equal(expected, PackagePaths.ResolveResourceFile("bridge/bridge.rpy", app));
            Assert.Throws<FileNotFoundException>(() => PackagePaths.ResolveResourceFile("bridge/missing.rpy", app));
        }
        finally { System.IO.Directory.SetCurrentDirectory(previous); }
    }

    [Theory]
    [InlineData("packaged")]
    [InlineData("development")]
    [InlineData("legacy")]
    public void LoaderDirectoryUsesSameLayoutAsBridgeFiles(string layout)
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory(layout == "packaged" ? "app" : "bin");
        if (layout == "packaged") directory.Write("package-layout.json", Marker);
        var relative = layout switch
        {
            "packaged" => "resources/unity-loader",
            "development" => "bin/resources/unity-loader",
            _ => "bin/unity-loader",
        };
        var expected = directory.Directory(relative);

        Assert.Equal(expected, PackagePaths.ResolveResourceDirectory("unity-loader", app));
    }

    [Fact]
    public void MissingLoaderDirectoryReportsExpectedResourcePath()
    {
        using var directory = new TemporaryDirectory();
        var app = directory.Directory("app");
        directory.Write("package-layout.json", Marker);

        var error = Assert.Throws<DirectoryNotFoundException>(() => PackagePaths.ResolveResourceDirectory("unity-loader", app));

        Assert.Contains(System.IO.Path.Combine(directory.Path, "resources", "unity-loader"), error.Message);
    }

    [Theory]
    [InlineData("../bridge.rpy")]
    [InlineData("bridge/../bridge.rpy")]
    [InlineData("bridge/./bridge.rpy")]
    [InlineData("bridge//bridge.rpy")]
    [InlineData("C:\\bridge.rpy")]
    [InlineData("bridge/bridge.rpy:stream")]
    public void ResourceNamesCannotEscapeResourceDirectory(string relative)
    {
        using var directory = new TemporaryDirectory();

        Assert.Throws<ArgumentException>(() => PackagePaths.ResolveResourceFile(relative, directory.Path));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "en-cn-package-paths-" + Guid.NewGuid().ToString("N"));

        public TemporaryDirectory() => System.IO.Directory.CreateDirectory(Path);

        public string Directory(string relative)
        {
            var path = System.IO.Path.Combine(Path, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
            System.IO.Directory.CreateDirectory(path);
            return path;
        }

        public string Write(string relative, string value)
        {
            var path = System.IO.Path.Combine(Path, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
            return path;
        }

        public void Dispose() => System.IO.Directory.Delete(Path, recursive: true);
    }
}
