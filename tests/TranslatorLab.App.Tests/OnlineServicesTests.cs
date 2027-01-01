using System.Security.Cryptography;
using System.Text;
using TranslatorLab.Adapters;

namespace TranslatorLab.App.Tests;

public sealed class OnlineServicesTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("translator-online-tests-");
    private string Folder => Path.Combine(root.FullName, "fake-credentials");
    private static OnlineService First => OnlineServices.All[0];
    private const string FakeKey = "fake-api-key-for-local-dpapi-test-only";

    public void Dispose() => root.Delete(recursive: true);

    [Fact]
    public void PresetsResolveToOfficialChatRoutesWithoutSendingRequests()
    {
        var hosts = new Dictionary<string, (string Endpoint, string Console)>
        {
            ["openai"] = ("https://api.openai.com/v1/chat/completions", "platform.openai.com"),
            ["deepseek"] = ("https://api.deepseek.com/chat/completions", "platform.deepseek.com"),
            ["ark"] = ("https://ark.cn-beijing.volces.com/api/v3/chat/completions", "ark.volcengine.com"),
            ["claude"] = ("https://api.anthropic.com/v1/chat/completions", "platform.claude.com"),
            ["grok"] = ("https://api.x.ai/v1/chat/completions", "console.x.ai"),
            ["gemini"] = ("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", "aistudio.google.com")
        };
        foreach (var service in OnlineServices.All)
        {
            Assert.True(hosts.Remove(service.Id, out var expected));
            var adapter = new ChatAdapter(service.BaseUrl, service.DefaultModel, FakeKey, 1);
            Assert.Equal(expected.Endpoint, adapter.Endpoint.AbsoluteUri);
            var link = new Uri(service.KeyPage);
            Assert.Equal("https", link.Scheme);
            Assert.Equal(expected.Console, link.Host);
            Assert.Empty(link.UserInfo);
            Assert.False(string.IsNullOrWhiteSpace(service.Name));
            Assert.False(string.IsNullOrWhiteSpace(adapter.Model));
        }
        Assert.Empty(hosts);
    }

    [Fact]
    public void ReadingOrDeletingAbsentKeysDoesNotCreateStorage()
    {
        var store = new ServiceKeyStore(Folder);
        Assert.Null(store.Read(First));
        store.Delete(First);
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void RememberedKeysSurviveReopeningAndCanBeReplacedOrDeletedIndividually()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new ServiceKeyStore(Folder);
        foreach (var service in OnlineServices.All)
            store.Save(service, FakeKey + service.Id);
        var reopened = new ServiceKeyStore(Folder);
        foreach (var service in OnlineServices.All)
            Assert.Equal(FakeKey + service.Id, reopened.Read(service));
        reopened.Save(First, "  replacement-test-key  ");
        Assert.Equal("replacement-test-key", store.Read(First));
        var files = Directory.GetFiles(Folder);
        Assert.Equal(OnlineServices.All.Count, files.Length);
        foreach (var file in files)
        {
            var bytes = File.ReadAllBytes(file);
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(FakeKey)));
            Assert.Equal(-1, bytes.AsSpan().IndexOf("replacement-test-key"u8));
        }
        store.Delete(First);
        Assert.Null(reopened.Read(First));
        Assert.Equal(FakeKey + OnlineServices.All[1].Id, reopened.Read(OnlineServices.All[1]));
    }

    [Fact]
    public void KeysCannotBeReusedByRenamingTheFileOrChangingTheEndpoint()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new ServiceKeyStore(Folder);
        store.Save(First, FakeKey);
        var firstFile = Assert.Single(Directory.GetFiles(Folder));
        var other = OnlineServices.All[1];
        store.Save(other, FakeKey + "2");
        var secondFile = Assert.Single(Directory.GetFiles(Folder), path => path != firstFile);
        File.Copy(firstFile, secondFile, overwrite: true);
        Assert.Throws<CryptographicException>(() => store.Read(other));
        var fake = First with { BaseUrl = "https://example.invalid/v1" };
        Assert.Throws<ArgumentException>(() => store.Read(fake));
        Assert.Throws<ArgumentException>(() => store.Save(fake, FakeKey));
        Assert.Throws<ArgumentException>(() => store.Delete(fake));
        Assert.Throws<ArgumentException>(() => store.Read(First with { Id = "../other" }));
        Assert.Equal(FakeKey, store.Read(First));
    }

    [Fact]
    public void InvalidKeysAndCorruptFilesFailWithoutReturningOrLoggingSecrets()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new ServiceKeyStore(Folder);
        store.Save(First, FakeKey);
        foreach (var invalid in new[] { "", "  ", FakeKey + "\r\n", FakeKey + " extra", new string('x', 4097) })
        {
            var error = Assert.Throws<ArgumentException>(() => store.Save(First, invalid));
            Assert.DoesNotContain(FakeKey, error.Message);
        }
        Assert.Equal(FakeKey, store.Read(First));
        string file = Assert.Single(Directory.GetFiles(Folder));
        File.WriteAllBytes(file, Encoding.ASCII.GetBytes(FakeKey));
        var exception = Assert.Throws<CryptographicException>(() => store.Read(First));
        Assert.DoesNotContain(FakeKey, exception.Message);
        File.WriteAllBytes(file, new byte[65537]);
        Assert.Throws<InvalidDataException>(() => store.Read(First));
        File.WriteAllBytes(file, []);
        Assert.Throws<InvalidDataException>(() => store.Read(First));
    }
}
