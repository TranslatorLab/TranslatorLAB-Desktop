using System.Diagnostics;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

[CollectionDefinition("Isolated package user profile", DisableParallelization = true)]
public sealed class TestUserDataProfileCollection;

[Collection("Isolated package user profile")]
public sealed class TestUserDataProfileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "en-cn-user-profile-" + Guid.NewGuid().ToString("N"));
    private readonly string _app;
    private readonly string _local;
    private readonly string _documents;
    private readonly string _unmarked;

    public TestUserDataProfileTests()
    {
        _app = Path.Combine(_root, "中文 Test Package", "app");
        _local = Path.Combine(_root, "local-app-data");
        _documents = Path.Combine(_root, "documents");
        _unmarked = Path.Combine(_root, "unmarked");
        Directory.CreateDirectory(_app);
        Directory.CreateDirectory(_unmarked);
    }

    

    

    

    

    

    

    [Fact]
    public void TestCodexChildUsesProfileFileCredentialsAndDropsInheritedAccountVariables()
    {
        WriteMarker("codex-clean");
        Initialize();
        var info = new ProcessStartInfo("synthetic-cli.exe") { UseShellExecute = false };
        info.Environment.Clear();
        info.Environment["CODEX_HOME"] = "old-home-not-read";
        info.Environment["CODEX_API_KEY"] = "synthetic-old-key";
        info.Environment["OPENAI_API_KEY"] = "synthetic-old-key";
        info.Environment["openai_base_url"] = "synthetic-old-url";
        info.Environment["PATH"] = "unchanged-path";
        info.ArgumentList.Add("app-server");

        TestUserDataProfile.ApplyCodexProcessIsolation(info);

        Assert.Equal(TestUserDataProfile.CodexHome, info.Environment["CODEX_HOME"]);
        Assert.False(info.Environment.ContainsKey("CODEX_API_KEY"));
        Assert.False(info.Environment.ContainsKey("OPENAI_API_KEY"));
        Assert.False(info.Environment.ContainsKey("openai_base_url"));
        Assert.Equal("unchanged-path", info.Environment["PATH"]);
        Assert.Equal(new[] { "app-server", "-c", "cli_auth_credentials_store=\"file\"" }, info.ArgumentList);
        Assert.True(Directory.Exists(TestUserDataProfile.CodexHome));
        Assert.Empty(Directory.EnumerateFileSystemEntries(TestUserDataProfile.CodexHome!));
    }

    [Fact]
    public void OrdinaryCodexChildKeepsItsExistingAccountEnvironmentAndArguments()
    {
        WriteMarker(profileId: null);
        Initialize();
        var info = new ProcessStartInfo("synthetic-cli.exe") { UseShellExecute = false };
        info.Environment.Clear();
        info.Environment["CODEX_HOME"] = "existing-home";
        info.Environment["OPENAI_API_KEY"] = "synthetic-existing-key";
        info.ArgumentList.Add("app-server");

        TestUserDataProfile.ApplyCodexProcessIsolation(info);

        Assert.Equal("existing-home", info.Environment["CODEX_HOME"]);
        Assert.Equal("synthetic-existing-key", info.Environment["OPENAI_API_KEY"]);
        Assert.Equal(new[] { "app-server" }, info.ArgumentList);
        Assert.False(Directory.Exists(_local));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../other")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:\\other")]
    [InlineData("name:stream")]
    [InlineData("name.")]
    [InlineData(" name")]
    [InlineData("_name")]
    [InlineData("测试")]
    [InlineData("CON")]
    [InlineData("LPT9")]
    [InlineData("COM1")]
    public void UnsafeProfileIdFailsClosed(string profileId)
    {
        WriteMarker(profileId);
        Assert.Throws<InvalidDataException>(() => TestUserDataProfile.ReadPackageProfileId(_app));
        Assert.False(Directory.Exists(_local));
    }

    [Fact]
    public void OverlongProfileIdIsRejected()
    {
        WriteMarker(new string('a', 65));
        Assert.Throws<InvalidDataException>(() => TestUserDataProfile.ReadPackageProfileId(_app));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("{}")]
    public void WrongProfileValueTypeDoesNotFallBackToPersonalData(string value)
    {
        WriteRawMarker("{\"schemaVersion\":1,\"product\":\"EN-CN Live Translator\",\"layout\":\"app-resources\",\"testProfileId\":" + value + "}");
        Assert.Throws<InvalidDataException>(() => TestUserDataProfile.ReadPackageProfileId(_app));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":2,\"product\":\"EN-CN Live Translator\",\"layout\":\"app-resources\",\"testProfileId\":\"fresh\"}")]
    [InlineData("{\"schemaVersion\":1,\"product\":\"Other product\",\"layout\":\"app-resources\",\"testProfileId\":\"fresh\"}")]
    [InlineData("{\"schemaVersion\":1,\"product\":\"EN-CN Live Translator\",\"layout\":\"other\",\"testProfileId\":\"fresh\"}")]
    [InlineData("{\"schemaVersion\":1,\"product\":\"EN-CN Live Translator\",\"layout\":\"app-resources\",\"testProfileId\":\"fresh\",\"testProfileId\":\"other\"}")]
    public void InvalidPackageMarkerDoesNotFallBackToPersonalData(string marker)
    {
        WriteRawMarker(marker);
        Assert.Throws<InvalidDataException>(() => TestUserDataProfile.ReadPackageProfileId(_app));
    }

    [Fact]
    public void OversizedMarkerIsRejected()
    {
        WriteMarker("fresh");
        File.AppendAllText(Path.Combine(Path.GetDirectoryName(_app)!, "package-layout.json"), new string(' ', 16 * 1024));
        Assert.Throws<InvalidDataException>(() => TestUserDataProfile.ReadPackageProfileId(_app));
    }

    [Fact]
    public void ProfileDeclarationIsOnlyReadFromImmediateAppPackage()
    {
        WriteMarker("fresh");
        Assert.Equal("fresh", TestUserDataProfile.ReadPackageProfileId(_app));
        Assert.Null(TestUserDataProfile.ReadPackageProfileId(_root));
        Assert.Null(TestUserDataProfile.ReadPackageProfileId(Path.Combine(_app, "nested", "app")));
        Assert.Null(TestUserDataProfile.ReadPackageProfileId(Path.Combine(Path.GetDirectoryName(_app)!, "bin")));
    }

    private void Initialize() => TestUserDataProfile.InitializeFromPackage(_app, _local, _documents);

    private void WriteMarker(string? profileId)
    {
        var marker = new Dictionary<string, object>
        {
            ["schemaVersion"] = 1, ["product"] = "EN-CN Live Translator", ["layout"] = "app-resources",
        };
        if (profileId is not null) marker["testProfileId"] = profileId;
        WriteRawMarker(JsonSerializer.Serialize(marker));
    }

    private void WriteRawMarker(string marker) => File.WriteAllText(Path.Combine(Path.GetDirectoryName(_app)!, "package-layout.json"), marker);

    private static string WriteFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public void Dispose()
    {
        // Restore only in-memory defaults before removing this test's temp
        // directory. This never loads or removes actual user data.
        TestUserDataProfile.InitializeFromPackage(_unmarked);
        Directory.Delete(_root, recursive: true);
    }
}
