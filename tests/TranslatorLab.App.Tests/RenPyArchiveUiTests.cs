using System.IO.Compression;
using System.Text;

namespace TranslatorLab.App.Tests;

public sealed class RenPyArchiveUiTests : IDisposable
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("archive-screens-");
    public void Dispose()=>root.Delete(true);

    private static byte[] Payload(Action<BinaryWriter> build)
    {
        using var bytes=new MemoryStream();
        using (var z=new ZLibStream(bytes,CompressionLevel.Fastest,true))
        using (var w=new BinaryWriter(z))
        {
            w.Write(new byte[]{0x80,4,(byte)']',(byte)'('});
            build(w);
            w.Write("e."u8);
        }
        return bytes.ToArray();
    }

    private static void Text(BinaryWriter w,string text)
    {
        var bytes=Encoding.UTF8.GetBytes(text);
        w.Write((byte)'X');w.Write(bytes.Length);w.Write(bytes);
    }

    private static void Symbol(BinaryWriter w,string name)
    {
        Text(w,"renpy.ast");Text(w,name);w.Write((byte)0x93);
    }

    private static void Expression(BinaryWriter w,string value)
    {
        Symbol(w,"PyExpr");Text(w,value);w.Write((byte)0x85);w.Write((byte)'R');
    }

    private static byte[] Table(string language,params string[] keys)=>Payload(w=>
    {
        foreach (var key in keys)
        {
            Symbol(w,"TranslateString");w.Write(new byte[]{41,0x81,78,125,40});
            Text(w,"language");Text(w,language);
            Text(w,"old");Text(w,key);
            Text(w,"new");Text(w,"Localized only "+language);
            w.Write(new byte[]{117,0x86,98});
        }
    });

    private void Archive(string filename,params (string Name,byte[] Bytes)[] files)
    {
        var folder=root.CreateSubdirectory("game");
        using var archive=File.Create(Path.Combine(folder.FullName,filename));
        int offset="RPA-3.0 0000000000000000 00000000\n".Length;
        archive.Write(Encoding.ASCII.GetBytes($"RPA-3.0 {offset+files.Sum(e=>e.Bytes.Length):X16} 00000000\n"));
        foreach (var file in files) archive.Write(file.Bytes);
        using var stream=new ZLibStream(archive,CompressionLevel.Fastest,true);
        using var w=new BinaryWriter(stream);
        w.Write(new byte[]{0x80,4,(byte)'}'});
        foreach (var file in files)
        {
            Text(w,file.Name); w.Write("](J"u8);w.Write(offset);w.Write((byte)'J');w.Write(file.Bytes.Length);
            w.Write("Ntas"u8);
            offset+=file.Bytes.Length;
        }
        w.Write((byte)'.');
    }

    private IReadOnlyList<CatalogEntry> Scan()=>new GameTextCatalogScanner().ScanDirectory(root.FullName,GameEngineKind.RenPy);

    [Fact]
    public void CorroboratedOriginalsUseBaseLocationsAndSkipExpressions()
    {
        string[] keys=["Ready for the parade?", "Take the red path.", "ROUND 3", "Unused line.", "Q.Store",
            "Route: Find the map.", "Control value", "%Y-%m-%d %H:%M", "Turn back now."];
        var script=Payload(w=>
        {
            Expression(w,"[\n ('Ready for the parade?', 'quiet'),\n ('Take the red path.', 'bright')\n]");
            Expression(w,"PAGES = [\n {'label': 'ROUND 3', 'icon': 'Control value'}\n]");
            Expression(w,"items[slot - 1][0]");
            Expression(w,"data['caption']");
            Expression(w,"entries[:count]");
            Expression(w,"None if busy else hint");
            Expression(w,"_('Q.Store')");
            Expression(w,"FileTime(cell, format=__('%Y-%m-%d %H:%M'), empty='')");
            Expression(w,"[('Go', Show('route_page'))]");
            Expression(w,"[(chat_said(_(\"Route: Find the map.\")), 'bright')]");
            Expression(w,"[\n ('Turn back now.', 'quiet')\n]");
        });
        var helper=Payload(w=>
        {
            Symbol(w,"PyCode");w.Write(new byte[]{41,0x81,75,1});
            Text(w,"def chat_said(s, *args):\n    t = __(s)\n    return t.split(\": \", 1)[1] if \": \" in t else t");
            w.Write(new byte[]{0x86,98});
        });
        Archive("base.rpa",("tl/de/labels.rpyc",Table("de",keys)),
            ("map.rpyc",script),("z_helper.rpyc",helper),("tl/fr/labels.rpyc",Table("fr",keys[..^1])));
        var rows=Scan();
        foreach (var caption in new[]{"Ready for the parade?", "Take the red path.", "ROUND 3", "Q.Store", "Go", "Find the map."})
            Assert.Contains(rows,e=>e.Text==caption && e.Source=="game/base.rpa!map.rpyc" && e.Node.Contains("/marked:"));
        Assert.DoesNotContain(rows,e=>e.Source.Contains("tl/") || e.Text.StartsWith("Localized")
            || e.Text is "Unused line." or "Control value" or "Turn back now." or "data['caption']" or "entries[:count]"
                or "None if busy else hint" or "items[slot - 1][0]" or "%Y-%m-%d %H:%M");
    }

    [Fact]
    public void NeverBorrowAnUnconfirmedOrForeignArchiveKeyOrAssumeASenderSplit()
    {
        var script=Payload(w=>
        {
            Expression(w,"[\n ('A forgotten postcard.', 'dim')\n]");
            Expression(w,"chat_said(_(\"Guide: We left at noon.\"))");
        });
        string[] keys=["A forgotten postcard.","Guide: We left at noon."];
        Archive("content.rpa",("map.rpyc",script),("tl/de/ui.rpyc",Table("de",keys)),
            ("tl/de/more.rpyc",Table("de",keys)),("tl/fr/common.rpyc",Table("fr",keys)),
            ("tl/it/ui.rpyc",Table("fr",keys)),("tl/es/ui.rpyc",[1,2,3]));
        Archive("other.rpa",("tl/fr/map.rpyc",Table("fr",keys)),("tl/it/map.rpyc",Table("it",keys)),("scene.rpyc",script));
        var rows=Scan();
        Assert.Contains(rows,e=>e.Text=="A forgotten postcard." && e.Source=="game/other.rpa!scene.rpyc");
        Assert.DoesNotContain(rows,e=>e.Text=="We left at noon." || e.Text=="A forgotten postcard." && e.Source.Contains("content.rpa"));
    }
}
