using System.Security.Cryptography;
using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public class UpdateTests
{
    [Theory]
    [InlineData("../secrets")]
    [InlineData("app/../Library/data")]
    [InlineData("LIBRARY/Imports/test")]
    [InlineData("app/file:stream")]
    [InlineData("app\\test.dll")]
    [InlineData("app./file")]
    [InlineData(".update-test/demo")]
    public void RejectsUnmanagedPaths(string path)
        => Assert.Throws<InvalidDataException>(()=>UpdateProtocol.Safe(Path.GetTempPath(),path));

    [Theory]
    [InlineData("http://example.org/")]
    [InlineData("https://test:pass@example.org/")]
    [InlineData("file:///C:/test")]
    public void RejectsUnsafeServer(string address)
        => Assert.Throws<InvalidDataException>(()=>UpdateClient.ParseFeed(address));

    [Fact]
    public void UsesFeedSubdirectory()
        => Assert.Equal("https://github.com/example/lab/",UpdateClient.ParseFeed("https://github.com/example/lab").AbsoluteUri);

    [Fact]
    public void RejectsOtherPublisher()
    {
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] data="{}"u8.ToArray();
        var sig=key.SignData(data,HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence);
        var input=JsonSerializer.SerializeToUtf8Bytes(new UpdateEnvelope(Convert.ToBase64String(data),Convert.ToBase64String(sig)));
        Assert.Throws<CryptographicException>(()=>UpdateProtocol.Read(input,"1.4.78"));
    }
}
