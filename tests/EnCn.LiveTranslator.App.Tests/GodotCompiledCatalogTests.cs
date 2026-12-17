using System.IO.Compression;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class GodotCompiledCatalogTests:IDisposable
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("catalog-");
    public void Dispose()=>root.Delete(true);
    private readonly List<string> requests=[];
    private async Task<string> Export(byte[] data,string ext)
    {
        string file=Path.Combine(root.FullName,"table."+ext);
        File.WriteAllBytes(file,data);
        using var stream=new MemoryStream();
        await CreatorCsv.ExportToStreamAsync(file,stream,"en","zh-CN",(s,_)=>{
            requests.Add(s);return Task.FromResult(s.Replace("Hello","你好"));
        },default);
        Assert.Equal(data,File.ReadAllBytes(file));
        stream.Position=0;
        using var zip=new ZipArchive(stream,ZipArchiveMode.Read);
        using var reader=new StreamReader(zip.GetEntry("Godot/TranslatorLAB/zh_CN.po")!.Open());
        return reader.ReadToEnd();
    }

    private static byte[] Binary(bool arrays,bool script=false,bool optimized=false)
    {
        using var buf=new MemoryStream();
        using var b=new BinaryWriter(buf);
        void S(string text)
        {
            var raw=Encoding.UTF8.GetBytes(text+"\0");
            b.Write(raw.Length);b.Write(raw);
        }
        void Name(string text){b.Write(44);S(text);}
        b.Write("RSRC"u8);b.Write(0);b.Write(0);b.Write(4);b.Write(arrays?6:4);b.Write(6);
        S(optimized?"OptimizedTranslation":"Translation");b.Write(0L);b.Write(3);b.Write(new byte[52]);
        b.Write(3);S("messages");S("locale");S("script");
        b.Write(0);b.Write(1);S("local://Translation_sample");b.Write(buf.Position+8);
        S("Translation");b.Write(3);b.Write(0);b.Write(26);b.Write(arrays?3:1);
        if(!arrays){Name("GREET");Name("Hello {name}");}
        else
        {
            void Row(string context,string key,params string[] forms)
            {
                b.Write(30);b.Write(2);Name(context);Name(key);
                b.Write(30);b.Write(forms.Length);
                foreach(var f in forms)Name(f);
            }
            Row("","GREET","Hello {name}");
            Row("private","other","skip");
            Row("","count","one","many");
        }
        b.Write(1);b.Write(5);S("en");
        b.Write(2);b.Write(script?24:1);b.Write("RSRC"u8);
        return buf.ToArray();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DecodesOnlyFlatStrings(bool arrays)
    {
        var po=await Export(Binary(arrays),"translation");
        Assert.Contains("msgid \"GREET\"\nmsgstr \"你好 {name}\"",po);
        Assert.Equal("Hello __RPT_0000__",Assert.Single(requests));
    }

    [Fact]
    public async Task RefusesNonDataAndTruncatedTablesBeforeCalls()
    {
        var bytes=Binary(true);
        foreach(var data in new[]{Binary(true,true),Binary(false,false,true),bytes[..^1],bytes[..55],bytes.Concat(bytes).ToArray()})
            await Assert.ThrowsAsync<InvalidDataException>(()=>Export(data,"translation"));
        Assert.Empty(requests);
    }

    [Fact]
    public async Task MultilineAndEscapedPoIgnoresContextPluralAndFuzzy()
    {
        var po=await Export("""
            msgid ""
            msgstr ""
            "Language: en\n"

            #, fuzzy
            msgid "FUZZY"
            msgstr "Skip this"

            msgctxt "speaker"
            msgid "PRIVATE"
            msgstr "Skip context"

            msgid "ITEM"
            msgid_plural "ITEMS"
            msgstr[0] "One"
            msgstr[1] "Many"

            msgid "GREET"
            msgstr ""
            "Hello \"friend\""
            "\n{user}"
            """u8.ToArray(),"po");
        Assert.Contains("msgstr \"你好 \\\"friend\\\"\\n{user}\"",po);
        Assert.Single(requests);
    }

    private static byte[] Mo()
    {
        string[] strings=["","GREET","context\u0004SECRET","one\0many","Language: en\n","Hello %s","private","one\0many"];
        using var buf=new MemoryStream();
        using var w=new BinaryWriter(buf);
        w.Write(0x950412deu);w.Write(0);w.Write(4);w.Write(28);w.Write(60);w.Write(0L);
        int at=92;
        foreach(var s in strings)
        {
            int size=Encoding.UTF8.GetByteCount(s);
            w.Write(size);w.Write(at);at+=size+1;
        }
        foreach(var s in strings)w.Write(Encoding.UTF8.GetBytes(s+"\0"));
        return buf.ToArray();
    }

    [Fact]
    public async Task MoPreservesPrintfAndRejectsBadOffsets()
    {
        var bytes=Mo();
        foreach(var i in new[]{8,12,16,28,32,68,72})
        {
            var bad=bytes.ToArray();
            BitConverter.GetBytes(int.MaxValue).CopyTo(bad,i);
            await Assert.ThrowsAsync<InvalidDataException>(()=>Export(bad,"mo"));
        }
        Assert.Empty(requests);
        var po=await Export(bytes,"mo");
        Assert.Contains("msgstr \"你好 %s\"",po);
        Assert.Equal("Hello __RPT_0000__",Assert.Single(requests));
    }

    [Fact]
    public void KeepsExistingTargetAndOmitsConflictsAcrossFiles()
    {
        var cat=new GodotCompiledCatalog();
        foreach(string row in new[]{"en|A|Hello","en|B|Different","en|B|Conflict","zh_CN|A|人工"})
        {
            var f=row.Split('|');
            var bytes=Encoding.UTF8.GetBytes($"msgid \"\"\nmsgstr \"Language: {f[0]}\\n\"\n\nmsgid \"{f[1]}\"\nmsgstr \"{f[2]}\"");
            using var mem=new MemoryStream(bytes);
            cat.Read(mem,mem.Length,default);
        }
        var tables=new Dictionary<string,byte[]>{{"godot-messages.csv",[]}};
        cat.Append(tables,"auto","zh-CN",new());
        Assert.Equal("keys,en,zh_CN\n\"A\",\"Hello\",\"人工\"\n",Encoding.UTF8.GetString(tables["godot-messages-1.csv"]));
    }

    private const string Header="[gd_resource type=\"Translation\" format=3]\n\n[resource]\n";

    [Fact]
    public async Task GodotTextKeepsPlaceholdersAndSkipsNonSingularForms()
    {
        var text=Header+"""
            messages = {
            [&"", &"GREET"]: [&"Hello {name}"],
            [&"hidden", &"GREET"]: [&"Not global"],
            [&"", &"N"]: [&"one", &"many"]
            }
            locale = "en"
            """;
        string po=await Export(Encoding.UTF8.GetBytes(text),"tres");
        Assert.Contains("你好 {name}",po);
        Assert.DoesNotContain("many",po);
        Assert.Equal("Hello __RPT_0000__",Assert.Single(requests));
    }

    [Fact]
    public async Task OlderTextHeaderWithUidAndEscapedQuotes()
    {
        string text="\uFEFF"+Header.Replace("format=3","format=3 uid=\"uid://ab234\"")+
            "messages = {&\"GREET\": &\"Hello \\\"friend\\\"\\nWelcome\"}";
        var po=await Export(Encoding.UTF8.GetBytes(text),"tres");
        Assert.Contains("你好 \\\"friend\\\"\\nWelcome",po);
    }

    [Theory]
    [InlineData("script = ExtResource(\"bad\")")]
    [InlineData("messages = {}")]
    [InlineData("[sub_resource type=\"Script\"]")]
    [InlineData("locale = \"en\" garbage")]
    [InlineData("resource_name = \"bad\\z\"")]
    [InlineData("locale = load(\"file\")")]
    public async Task RejectEntireResourceBeforeProviderOnUnexpectedProperty(string suffix)
    {
        var bytes=Encoding.UTF8.GetBytes(Header+"messages = {&\"GREET\": &\"Hello\"}\n"+suffix);
        await Assert.ThrowsAsync<InvalidDataException>(()=>Export(bytes,"tres"));
        Assert.Empty(requests);
    }

    [Fact]
    public void BoundedHeaderProbeRewindsAndExcludesUnrelatedResources()
    {
        foreach(var (header,expected) in new[]{(Header,true),("\uFEFF"+Header,true),
            (Header.Replace("Translation","OptimizedTranslation"),false),("xxx",false)})
        {
            using var data=new MemoryStream(Encoding.UTF8.GetBytes("skip"+header));
            data.Position=4;
            Assert.Equal(expected,GodotCompiledCatalog.IsTextTranslation(data,data.Length-4));
            Assert.Equal(4,data.Position);
        }
    }

    [Theory]
    [InlineData(false,false,true)]
    [InlineData(true,false,false)]
    [InlineData(false,true,false)]
    public void PortableStartupNeedsCompleteOriginalTextResource(bool plural,bool missing,bool portable)
    {
        var catalog=new GodotCompiledCatalog();
        var bytes=Encoding.UTF8.GetBytes(Header+"messages={&\"OPEN\": &\"Open\""+
            (plural?", [&\"\",&\"COUNT\"]: [&\"one\",&\"many\"]":"")+"}");
        using var input=new MemoryStream(bytes);
        catalog.Read(input,bytes.Length,default,missing?"elsewhere.tres":"base.en.tres");
        using var buffer=new MemoryStream();
        var writer=new CreatorGodot("zh-CN");
        writer.Add("OPEN","打开");
        using(var archive=new ZipArchive(buffer,ZipArchiveMode.Create,true))
            writer.Write(archive,new(),["res://base.en.tres","res://fr.po"],default,catalog);
        buffer.Position=0;
        using var result=new ZipArchive(buffer,ZipArchiveMode.Read);
        var config=result.GetEntry("Godot/Portable/override.cfg");
        Assert.Equal(portable,config!=null);
        var backup=result.GetEntry("Godot/Portable/TranslatorLAB/original-0.po");
        Assert.Equal(portable,backup!=null);
        if(!portable)
        {
            Assert.NotNull(result.GetEntry("Godot/TranslatorLAB/zh_CN.po"));
            return;
        }
        using var reader=new StreamReader(config!.Open());
        var cfg=reader.ReadToEnd();
        Assert.Contains("res://TranslatorLAB/original-0.po",cfg);
        Assert.Contains("res://fr.po",cfg);
        Assert.DoesNotContain(".tres",cfg);
        using var po=new StreamReader(backup!.Open());
        Assert.Contains("msgstr \"Open\"",po.ReadToEnd());
    }
}
