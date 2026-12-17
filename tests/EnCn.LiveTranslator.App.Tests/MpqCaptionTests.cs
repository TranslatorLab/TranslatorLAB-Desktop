namespace EnCn.LiveTranslator.App.Tests;

public sealed class MpqCaptionTests
{
    // Inert two-entry classic archive containing invented labels and tips.
    private static byte[] Fixture()=>Convert.FromHexString(
        "4d50511a200000009801000000000300200000006000000004000000020000005c275282ff3b04408cbb141fb68fbba56b7cb7139865cd50b77e4ee0e09044c0818f33d1d3981c2358b60c7f25ddc92623a511fd75127fa869fc762e7870dfd10b67483da8d408ca75c735f89b2035e8db1adab238b8c0f4fa8ae07122779db7504c41595f425554544f4e203d2022506c617920616761696e223b0a2d2d2050524956415445203d202248696464656e2074657874223b0a534c4153485f414c54203d202248696464656e206f7074696f6e223b0a57454c434f4d45203d202257656c636f6d65202573223b0a44594e414d4943203d2022496e7465726e616c206b657922202e2e206e616d653b0a534543524554203d207265616428227072697661746522293b0a57444243010000000a000000280000003300000001000000010000001e0000000000000000000000000000000000000000000000000000000000000000466f6c6c6f7720746865207061746820746f2074686520746f7765722e004e6f7420612076697369626c65206669656c6400");

    private static HashSet<string> Read(byte[] data,long budget=4096,CancellationToken token=default)
    {
        var lines=new HashSet<string>();
        using var stream=new MemoryStream(data);
        MpqCaptionSource.Scan(stream,lines,new(),ref budget,token);
        return lines;
    }

    [Fact]
    public void OnlyNamedDisplayFieldsReachCaptions()
    {
        var sample=Fixture();
        Assert.Equal(new[]{"Follow the path to the tower.","Play again"},Read(sample).Order(StringComparer.Ordinal));
        Assert.Empty(Read(sample,1));
        Assert.ThrowsAny<OperationCanceledException>(()=>Read(sample,4096,new CancellationToken(true)));
        Assert.Empty(Read(sample[..^1]));
        Assert.Empty(Read(sample[..31]));
        sample[12]=1;
        Assert.Empty(Read(sample));
    }

    [Fact]
    public void StripOnlyCompleteColorSpansFromDatabaseText()
    {
        var sample=Fixture();
        int start=sample.AsSpan().IndexOf("Follow the path to the tower."u8);
        var body=sample.AsSpan(start,29);
        body.Fill(32);
        "|cffffd100Tip:|r Go\r\nhome"u8.CopyTo(body);
        Assert.Contains("Tip: Go home",Read(sample));
        body[15]=(byte)'x';
        Assert.Equal("Play again",Assert.Single(Read(sample)));
        body.Fill(32);
        "|Tprivate|t Secret"u8.CopyTo(body);
        Assert.Equal("Play again",Assert.Single(Read(sample)));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(28)]
    public void InvalidDirectoryRangesAreRejected(int index)
    {
        var sample=Fixture();
        Array.Fill(sample,(byte)255,index,4);
        Assert.Empty(Read(sample));
    }

    [Fact]
    public void UnsupportedResourceFlagsNeverReturnPlainBytes()
    {
        var sample=Fixture();
        Convert.FromHexString("0b67483da8d408ca75c735f89b2034e8db1adbb238b8e1f4fa8a21762277ff43").CopyTo(sample,96);
        Assert.Empty(Read(sample));
    }

    [Fact]
    public void WrongSchemaOrNonBoundaryStringOffsetCannotSupplyTips()
    {
        var sample=Fixture();
        int start=sample.AsSpan().IndexOf("WDBC"u8);
        Assert.True(start>0);
        sample[start+8]=11;
        Assert.Equal("Play again",Assert.Single(Read(sample)));
        sample[start+8]=10;
        sample[start+24]=2;
        Assert.Equal("Play again",Assert.Single(Read(sample)));
    }
}
