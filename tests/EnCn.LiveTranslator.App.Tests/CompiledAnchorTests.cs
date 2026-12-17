using System.IO.Compression;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CompiledAnchorTests
{
    private static byte[] Build(int line, string type, string value)
    {
        using var data=new MemoryStream();
        using var w=new BinaryWriter(data);
        void Text(string text){w.Write((byte)0x8c);w.Write(text);}
        void Number(int n)
        {
            if(n is >=0 and <=255){w.Write((byte)'K');w.Write((byte)n);}
            else if(n is >=0 and <=65535){w.Write((byte)'M');w.Write((ushort)n);}
            else{w.Write((byte)'J');w.Write(n);}
        }
        void Node(string kind)
        {
            Text("renpy.ast");Text(kind);
            w.Write(new byte[]{0x93,41,0x81,125,40});
            Text("linenumber");Number(line);
            Text("who");Text("PrivateSpeaker");
            Text("what");Text(value);
            Text("items");w.Write((byte)']');
            Text(value);Text("HiddenCondition");w.Write((byte)']');
            w.Write(new byte[]{0x87,97,117,98,97});
        }
        w.Write(new byte[]{0x80,4,93});
        Node(type);
        line+=10;
        Node(type);
        w.Write((byte)'.');
        return data.ToArray();
    }

    [Theory]
    [InlineData(10,"Say","dialogue","Run")]
    [InlineData(500,"TranslateSay","dialogue","Wait")]
    [InlineData(70000,"Menu","menu","Stay")]
    public void RepeatedShortTextHasTwoDistinctPositions(int line,string type,string kind,string value)
    {
        var data=Build(line,type,value);
        var root=Directory.CreateTempSubdirectory("compiled-positions-");
        try
        {
            var game=root.CreateSubdirectory("game");
            using(var file=File.Create(Path.Combine(game.FullName,"story.rpyc")))
            using(var zip=new ZLibStream(file,CompressionLevel.Fastest))zip.Write(data);
            var entries=new GameTextCatalogScanner().ScanDirectory(root.FullName,GameEngineKind.RenPy);
            Assert.Equal(2,entries.Count);
            Assert.All(entries,e=>{
                Assert.Equal(value,e.Text);
                Assert.Equal(kind,e.Kind);
                Assert.Equal("compiled-ast",e.Context);
            });
            var index=new CatalogSourceBatchIndex(entries);
            Assert.True(index.TryResolveAnchor(kind,value,$"game/story.rpy:{line+10}#say",out var result));
            Assert.Equal($"line:{line+10}",result.Batch.Entries[result.Ordinal].Node);
            Assert.False(index.TryResolveAnchor(kind,value,null,out _));
            File.WriteAllText(Path.Combine(game.FullName,"story.rpy"),"label start:\n    \"Use this version.\"");
            Assert.DoesNotContain(new GameTextCatalogScanner().ScanDirectory(root.FullName,GameEngineKind.RenPy),
                e=>e.Context=="compiled-ast");
        }
        finally{root.Delete(true);}
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LooseAndArchivedCopiesShareOnlyMatchingOccurrences(bool archiveSource)
    {
        var root=Directory.CreateTempSubdirectory("paired-");
        try
        {
            var game=root.CreateSubdirectory("game");
            var text=Encoding.UTF8.GetBytes("label start:\n    \"Stay\"\n");
            using var stream=new MemoryStream();
            using(var zip=new ZLibStream(stream,CompressionLevel.Fastest,true))zip.Write(Build(2,"Say","Stay"));
            var code=stream.ToArray();
            File.WriteAllBytes(Path.Combine(game.FullName,archiveSource?"story.rpyc":"story.rpy"),archiveSource?code:text);
            CoreTests.CreateRpa3(Path.Combine(game.FullName,"data.rpa"),archiveSource?"story.rpy":"game/story.rpyc",archiveSource?text:code);
            var rows=new GameTextCatalogScanner().ScanDirectory(root.FullName,GameEngineKind.RenPy);
            Assert.Equal(2,rows.Count);
            var index=new CatalogSourceBatchIndex(rows);
            Assert.True(index.TryResolveAnchor("dialogue","Stay","story.rpy:2#say",out var first));
            Assert.EndsWith(".rpy",first.Batch.Source);
            Assert.True(index.TryResolveAnchor("dialogue","Stay","story.rpy:12#say",out var next));
            Assert.EndsWith(".rpyc",next.Batch.Source);
        }
        finally{root.Delete(true);}
    }

    [Fact]
    public void NoPositionIsInventedForMissingOrNegativeLines()
    {
        var rows=RenPyCompiledDialogue.ReadVisible(Build(-20,"Say","Welcome"),default);
        Assert.Equal(2,rows.Count);
        Assert.All(rows,e=>Assert.Equal(0,e.Line));
        Assert.True(rows[0].Offset<rows[1].Offset);
        Assert.Empty(RenPyCompiledDialogue.ReadVisible(Build(1,"Python","Internal"),default));
        Assert.Throws<InvalidDataException>(()=>RenPyCompiledDialogue.ReadVisible(Build(1,"Say","Early")[..^1],default));
    }

    [Fact]
    public void CompiledScreenUsesLocationTupleAndCorrectButtonKind()
    {
        using var data=new MemoryStream();
        using var w=new BinaryWriter(data);
        void Text(string text){w.Write((byte)0x8c);w.Write(text);}
        w.Write(new byte[]{0x80,4});
        Text("renpy.sl2.slast");Text("SLDisplayable");
        w.Write(new byte[]{0x93,41,0x81,125,40});
        Text("location"); Text("game/options.rpy");w.Write(new byte[]{75,42,0x86});
        Text("displayable");Text("renpy.ui");Text("_textbutton");w.Write((byte)0x93);
        Text("positional");w.Write((byte)']');Text("_(\"Continue\")");
        w.Write(new byte[]{97,117,98,46});
        var item=Assert.Single(RenPyCompiledDialogue.ReadVisible(data.ToArray(),default));
        Assert.Equal(("Continue","menu",42),(item.Text,item.Kind,item.Line));
    }
}
