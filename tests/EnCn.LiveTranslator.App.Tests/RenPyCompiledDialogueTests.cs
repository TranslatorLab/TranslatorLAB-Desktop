using System.IO.Compression;
using System.Text;
namespace EnCn.LiveTranslator.App.Tests;

public sealed class RenPyCompiledDialogueTests
{
    private static byte[] Sample(string kind="Say")
    {
        // Minimal inert protocol-4 graph with a Say or Menu and unrelated code.
        using var data=new MemoryStream();
        using var w=new BinaryWriter(data);
        void Text(string s) { w.Write((byte)0x8c);w.Write(s); }
        w.Write(new byte[]{0x80,4});
        Text("renpy.ast");Text(kind);
        w.Write(new byte[]{0x93,41,0x81,78,125,40});
        Text("code");Text("hidden text");
        Text("what");Text("Hello there");
        Text("items");
        w.Write((byte)']');
        Text("Stay");Text("private condition");w.Write((byte)'N');
        w.Write(new byte[]{0x87,97,117,0x86,98,46});
        return data.ToArray();
    }
    [Theory]
    [InlineData("Say","Hello there")]
    [InlineData("TranslateSay","Hello there")]
    [InlineData("Menu","Stay")]
    public void OnlyVisibleFieldsOfKnownNodes(string kind,string expected)
    {
        Assert.Equal(expected,Assert.Single(RenPyCompiledDialogue.Read(Sample(kind),default)));
        Assert.Empty(RenPyCompiledDialogue.Read(Sample("Python"),default));
    }
    [Fact]
    public void RejectIncompleteAndUnsupportedWithoutReturningEarlierStrings()
    {
        Assert.Throws<InvalidDataException>(()=>RenPyCompiledDialogue.Read(Sample()[..^1],default));
        Assert.Throws<InvalidDataException>(()=>RenPyCompiledDialogue.Read([..Sample(),1],default));
        Assert.Throws<InvalidDataException>(()=>RenPyCompiledDialogue.Read([0x80,5,0x97,46],default));
        Assert.ThrowsAny<OperationCanceledException>(()=>RenPyCompiledDialogue.Read(Sample(),new CancellationToken(true)));
    }
    [Fact]
    public void Rpc2CompressedSlotIsReadWithoutCallingPython()
    {
        using var body=new MemoryStream();
        using(var zip=new ZLibStream(body,CompressionLevel.Fastest,true))zip.Write(Sample());
        using var file=new MemoryStream();
        using var w=new BinaryWriter(file);
        w.Write("RENPY RPC2"u8);
        w.Write(1);w.Write(34);w.Write((int)body.Length);
        w.Write(new byte[12]);
        w.Write(body.ToArray());
        Assert.Equal("Hello there",Assert.Single(new GameTextCatalogScanner().CreatorDialogue(file.ToArray(),"script.rpyc",default)));
    }
}
