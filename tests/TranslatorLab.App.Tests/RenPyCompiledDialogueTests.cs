using System.IO.Compression;
using System.Text;
namespace TranslatorLab.App.Tests;

public sealed class RenPyCompiledDialogueTests
{
    private static byte[] Sample(string kind="Say",string? who=null)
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
        if(who!=null){Text("who");Text(who);}
        Text("items");
        w.Write((byte)']');
        Text("Stay");Text("private condition");w.Write((byte)'N');
        w.Write(new byte[]{0x87,97,117,0x86,98,46});
        return data.ToArray();
    }
    [Theory]
    [InlineData("Say", "'Station Guard'", "Station Guard")]
    [InlineData("TranslateSay", "\"{color=#aa8844}Women\"", "Women")]
    [InlineData("Say", "'{font=Example.ttf}Inspector{/font}'", "Inspector")]
    [InlineData("Say", "'{b}A{/b}{b}B{/b}'", null)]
    [InlineData("Say", "'The train had left. Only two passengers were waiting.'", null)]
    [InlineData("Say", "store.guard", null)]
    [InlineData("Say", "'[guard]'", null)]
    [InlineData("Say", "lookup('Man')", null)]
    [InlineData("Menu", "'Other'", null)]
    public void OnlyLiteralSayLabelsAreReadAsDisplayNames(string kind,string who,string? expected)
    {
        var rows=RenPyCompiledDialogue.ReadVisible(Sample(kind,who),default,includeCharacters:true);
        var speaker=rows.SingleOrDefault(r=>r.Kind=="name");
        Assert.Equal(expected,speaker.Text);
        if(expected!=null) Assert.True(speaker.DisplayOnly);
        Assert.Single(rows,r=>r.Kind!="name");
    }

    [Fact]
    public void QuotedSpeakersAreIndependentOfDialogueAndMenuRows()
    {
        using var reader=new StringReader("""
            label start:
                "Boy" "Look!"
                "{color=#f90}Boy{/color}" "Over here!"
                "Women" "Wait!"
                "[visitor]" "Hello."
                "The train left."
                menu:
                    "Go home":
                        pass
            """);
        var rows=new List<(string Text,string Kind)>();
        RenPySourceReader.Scan(reader.ReadLine,"fixture",default,(text,kind,_,_)=>rows.Add((text,kind)),includeCharacterNames:true);
        Assert.Equal(new[]{"Boy","Women"}, rows.Where(r=>r.Kind=="name").Select(r=>r.Text));
        Assert.Equal(5,rows.Count(r=>r.Kind=="dialogue"));
        Assert.Single(rows,r=>r.Kind=="menu");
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
    [Theory]
    [InlineData("renpy.ui","_(\"Continue playing\")",true)]
    [InlineData("renpy.ui","\"Continue playing\"",true)]
    [InlineData("renpy.ui","calculate(\"Continue playing\")",false)]
    [InlineData("other.ui","\"Continue playing\"",false)]
    [InlineData("renpy.ui","\"Continue playing\"",false,"Language(None)")]
    [InlineData("renpy.ui","\"Continue playing\"",false,"[Hide('popup'), Language ('de')]")]
    [InlineData("renpy.ui","\"Continue playing\"",true,"Jump('Language(')")]
    [InlineData("renpy.ui","\"Continue playing\"",true,"ChooseLanguage('en')")]
    public void CompiledScreenOnlyReadsKnownLiteralButtons(string module,string expression,bool accepted,string? action=null)
    {
        using var data=new MemoryStream();
        using var w=new BinaryWriter(data);
        void Text(string s){w.Write((byte)0x8c);w.Write(s);}
        void Symbol(string owner,string name){Text(owner);Text(name);w.Write((byte)0x93);}
        w.Write(new byte[]{0x80,4});
        Symbol("renpy.sl2.slast","SLDisplayable");
        w.Write(new byte[]{41,0x81,125,40});
        Text("displayable");Symbol(module,"_textbutton");
        Text("positional");w.Write((byte)']');
        Symbol("renpy.astsupport","PyExpr");Text(expression);
        w.Write(new byte[]{0x85,82,97});
        if(action!=null)
        {
            Text("keyword");w.Write((byte)']');Text("action");
            Symbol("renpy.astsupport","PyExpr");Text(action);
            w.Write(new byte[]{0x85,82,0x86,97});
        }
        w.Write(new byte[]{117,98,46});
        var lines=RenPyCompiledDialogue.Read(data.ToArray(),default);
        if(accepted)Assert.Equal("Continue playing",Assert.Single(lines));
        else Assert.Empty(lines);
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
