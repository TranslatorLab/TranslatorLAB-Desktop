using System.Buffers.Binary;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class TkpkCaptionTests
{
    // A data-only fixture. No instruction section, entry point or external files.
    private const ulong Base=0x140000000;
    private static byte[] Fixture(int count=20,uint flags=0x40000040)
    {
        byte[] image=new byte[4608];
        using var stream=new MemoryStream(image);
        using var writer=new BinaryWriter(stream);
        writer.Write("MZ"u8);
        stream.Position=60;writer.Write(128);
        stream.Position=128;writer.Write("PE\0\0"u8);
        writer.Write((ushort)0x8664);writer.Write((ushort)1);
        stream.Position=148;writer.Write((ushort)240);writer.Write((ushort)2);
        stream.Position=152;writer.Write((ushort)0x20b);
        stream.Position=176;writer.Write(Base);
        writer.Write(4096);writer.Write(512);
        stream.Position=208;writer.Write(8192);writer.Write(512);
        stream.Position=260;writer.Write(16);
        stream.Position=392;writer.Write(".rdata\0\0"u8);
        writer.Write(4096);writer.Write(4096);writer.Write(4096);writer.Write(512);
        stream.Position=428;writer.Write(flags);
        stream.Position=1024;
        writer.Write("\0assets/lang/\0Options\0Auto dialogue\0Game language.\0Language\0Ambience\0Unrelated text\0"u8);
        writer.Write("Save\0\0Continue\0\0Log (H)\0Main Menu\0History\0Yes\0Hidden setting\0"u8);
        stream.Position=1536;
        for(int i=0;i<count;i++)
        {
            string text=i switch
            {
                0=>"The mountains are beautiful.",
                1=>"config/private.txt",
                2=>"Welcome %s",
                3=>"DEBUG: failed to open files",
                4=>"test@example.invalid",
                5=>"Internal_identifier",
                6=>"The number is 42.",
                _=>"We walked along road "+(char)('A'+i)+"."
            };
            long offset=stream.Position;
            writer.Write(Encoding.UTF8.GetBytes(text));writer.Write((byte)0);
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(512+8*i),Base+4096+(ulong)offset-512);
        }
        return image;
    }

    [Fact]
    public void AcceptOnlyTableTextAndKnownPanels()
    {
        var image=Fixture();
        byte[] original=image.ToArray();
        var lines=TkpkCaptionSource.ReadImage(new MemoryStream(image),default);
        Assert.Contains("The mountains are beautiful.",lines);
        Assert.Contains("Language",lines);
        Assert.Contains("History",lines);
        Assert.Contains("Continue",lines);
        Assert.Equal(25,lines.Count);
        Assert.DoesNotContain(lines,x=>x.Contains("private") || x.Contains("Hidden") || x.Contains("DEBUG") ||
            x.Contains("Unrelated") || x.Contains('%') || x.Contains('@') || x.Contains('_') || x.Any(char.IsDigit));
        Assert.Equal(original,image);
    }

    [Fact]
    public void ArbitraryImageOrSmallGroupIsNotAProject()
    {
        Assert.Empty(TkpkCaptionSource.ReadImage(new MemoryStream(Fixture(10)),default));
        var image=Fixture();
        image[1025]=0;
        Assert.Empty(TkpkCaptionSource.ReadImage(new MemoryStream(image),default));
        Assert.Empty(TkpkCaptionSource.ReadImage(new MemoryStream(new byte[512]),default));
        Assert.Empty(TkpkCaptionSource.ReadImage(new MemoryStream(Fixture()[..2000]),default));
        Assert.ThrowsAny<OperationCanceledException>(()=>TkpkCaptionSource.ReadImage(new MemoryStream(image),new CancellationToken(true)));
    }

    [Theory]
    [InlineData(0xc0000040u)]
    [InlineData(0x60000040u)]
    [InlineData(0x40000020u)]
    public void IgnoreWritableExecutableAndCodeSections(uint flags)
    {
        Assert.Empty(TkpkCaptionSource.ReadImage(new MemoryStream(Fixture(flags:flags)),default));
    }

    [Fact]
    public void InvalidReferencesCannotSelectStrings()
    {
        var bytes=Fixture();
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(512),ulong.MaxValue);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(520),Base+4096+1025);
        var lines=TkpkCaptionSource.ReadImage(new MemoryStream(bytes),default);
        Assert.DoesNotContain("The mountains are beautiful.",lines);
        Assert.DoesNotContain("he mountains are beautiful.",lines);
        Assert.Contains("Language",lines);
    }
}
