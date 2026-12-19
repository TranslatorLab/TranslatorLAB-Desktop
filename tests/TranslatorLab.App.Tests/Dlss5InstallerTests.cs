using System.Net;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class Dlss5InstallerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("translator-render-").FullName;

    [Theory]
    [InlineData("LICENSE")]
    [InlineData("bin/runtime/host/LICENSE-ReShade.txt")]
    [InlineData("bin/runtime/dlssnr/LICENSE-RenoDX.txt")]
    [InlineData("bin/runtime/dlss/LICENSE-NVIDIA-DLSS.txt")]
    [InlineData("bin/runtime/dlssnr/nvngx_dlssnr.dll")]
    [InlineData("bin/python-3.13.15-embed-amd64/Lib/site-packages/cv2/LICENSE-3RD-PARTY.txt")]
    [InlineData("bin/python-3.13.15-embed-amd64/Lib/site-packages/numpy/__init__.py")]
    [InlineData("bin/python-3.13.15-embed-amd64/Lib/site-packages/numpy.libs/openblas.dll")]
    public void IncludesRuntimeAndNotices(string path) => Assert.True(Dlss5Installer.Include(path));

    [Theory]
    [InlineData("../runtime/bin/runtime/host/nvngx.dll")]
    [InlineData("app.py")]
    [InlineData("start.bat")]
    [InlineData("src/core/settings.py")]
    [InlineData("bin/runtime/host/ReShade.ini")]
    [InlineData("bin/python-3.13.15-embed-amd64/Lib/site-packages/cv2/../../app.py")]
    [InlineData("bin/python-3.13.15-embed-amd64/Lib/site-packages/cv2/a.py:stream")]
    [InlineData("bin/python-3.13.15-embed-amd64/Lib/site-packages/cv2/..\\app.py")]
    [InlineData("bin/python-3.13.15-embed-amd64/Lib/site-packages/numpy/tests/test_array.py")]
    [InlineData("bin/python-3.13.15-embed-amd64/Lib/site-packages/numpy/logs/session.txt")]
    [InlineData("bin/python-3.13.15-embed-amd64/Lib/site-packages/other/module.py")]
    public void OmitsUnrelatedAndInvalidPaths(string path) => Assert.False(Dlss5Installer.Include(path));

    [Fact]
    public async Task DoesNotChangeAnExistingPartialRuntime()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "runtime")).FullName;
        var existing = Path.Combine(dir, "keep");
        File.WriteAllText(existing, "previous");
        using var client = new HttpClient(new Handler(_ => throw new InvalidOperationException("Unexpected request")));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Dlss5Installer.InstallAsync(_root, client, null, default));
        Assert.Contains("incomplete", failure.Message);
        Assert.Equal("previous", File.ReadAllText(existing));
        Assert.Single(Directory.GetFileSystemEntries(_root));
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/download")]
    [InlineData("https://example.com/")]
    [InlineData("https://objects.githubusercontent.com:8080/")]
    [InlineData("https://user@release-assets.githubusercontent.com/")]
    [InlineData("https://objects.githubusercontent.com.example.com/")]
    public async Task RefusesUnexpectedRedirectAndCleansStaging(string location)
    {
        int requests = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            requests++;
            Assert.Equal(Dlss5Installer.Source, request.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Dlss5Installer.InstallAsync(_root, client, null, default));
        Assert.Equal(1, requests);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task RejectsIncorrectLengthAtAssetHostAndPreservesOtherFiles()
    {
        var keep = Path.Combine(_root, "host.py");
        File.WriteAllText(keep, "existing");
        int requests = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            if (++requests == 1) return new HttpResponseMessage(HttpStatusCode.Found)
                { Headers = { Location = new Uri("https://release-assets.githubusercontent.com/a") } };
            Assert.Equal("release-assets.githubusercontent.com", request.RequestUri!.Host);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0, 1, 2]) };
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Dlss5Installer.InstallAsync(_root, client, null, default));
        Assert.Equal(2, requests);
        Assert.Equal("existing", File.ReadAllText(keep));
        Assert.Single(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task CancellationDuringTransferDoesNotPublishOrKeepStaging()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(_ =>
        {
            cancellation.Cancel();
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StreamContent(Stream.Null) { Headers = { ContentLength = Dlss5Installer.ArchiveBytes } } };
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Dlss5Installer.InstallAsync(_root, client, null, cancellation.Token));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task WrongDigestDoesNotReachZipReader()
    {
        var archive = Path.Combine(_root, "wrong.zip");
        using (var file = File.Create(archive)) file.SetLength(Dlss5Installer.ArchiveBytes);
        var stage = Path.Combine(_root, "runtime");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Dlss5Installer.VerifyAndExtractAsync(archive, stage, null, default));
        Assert.Contains("SHA-256", failure.Message);
        Assert.False(Directory.Exists(stage));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(handle(request));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
