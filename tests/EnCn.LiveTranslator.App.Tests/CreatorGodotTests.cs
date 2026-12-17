using System.IO.Compression;
using System.Text;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorGodotTests
{
    private static byte[] Settings(string key,int type,int count,params string[] paths)
    {
        using var stream=new MemoryStream();
        using var w=new BinaryWriter(stream);
        w.Write("ECFG"u8);
        w.Write(1);
        w.Write(key.Length);
        w.Write(Encoding.UTF8.GetBytes(key));
        long at=stream.Position;
        w.Write(0);
        w.Write(type);
        w.Write(count);
        foreach(var path in paths)
        {
            byte[] raw=Encoding.UTF8.GetBytes(path+"\0");
            w.Write(raw.Length);
            w.Write(raw);
            while((stream.Position-at)%4!=0)w.Write((byte)0);
        }
        stream.Position=at;
        w.Write((int)(stream.Length-at-4));
        return stream.ToArray();
    }

    private const string Paths="internationalization/locale/translations";

    [Fact]
    public void OnlyKnownDataTypesAndCompleteSettingsAreAccepted()
    {
        string[] paths=["res://old.en.po","res://界面/翻译.fr.translation","res://ja.mo"];
        var bytes=Settings(Paths,34,3,paths);
        Assert.Equal(paths,CreatorGodot.OriginalPaths(bytes));
        for(int i=0;i<bytes.Length;i++)Assert.Null(CreatorGodot.OriginalPaths(bytes[..i]));
        Assert.Null(CreatorGodot.OriginalPaths(Settings(Paths,24,1,"res://a.po")));
        Assert.Null(CreatorGodot.OriginalPaths(Settings(Paths,34,int.MaxValue)));
        Assert.Null(CreatorGodot.OriginalPaths(Settings(Paths+".windows",34,0)));
        Assert.Null(CreatorGodot.OriginalPaths(Settings("application/config/disable_project_settings_override",1,1)));
    }

    [Theory]
    [InlineData("res://evil.gd")]
    [InlineData("res://../escape.po")]
    [InlineData("user://unsafe.po")]
    [InlineData("res://bad\")\n[autoload]\nX=\"res://fake.po")]
    [InlineData("res://bad\0.po")]
    [InlineData("C:/test.po")]
    public void RefusesUnexpectedPaths(string path)=>
        Assert.Null(CreatorGodot.OriginalPaths(Settings(Paths,34,1,path)));

    [Fact]
    public void CatalogEscapesConflictsAndPreservesExistingLocales()
    {
        var catalog=new CreatorGodot("zh-CN");
        catalog.Add("quote\"","one\\ntwo");
        catalog.Add("KEY","一");
        catalog.Add("KEY","二");
        catalog.Add("KEY","一");
        catalog.Add("B","[b]你好[/b] {player}");
        catalog.Add("B","[b]你好[/b] {player}");
        using var mem=new MemoryStream();
        var report=new StringBuilder();
        using(var zip=new ZipArchive(mem,ZipArchiveMode.Create,true))
            catalog.Write(zip,report,["res://original.en.po"],default);
        mem.Position=0;
        using var read=new ZipArchive(mem,ZipArchiveMode.Read);
        string Read(string path)
        {
            using var reader=new StreamReader(read.GetEntry("Godot/Portable/"+path)!.Open());
            return reader.ReadToEnd();
        }
        var po=Read("TranslatorLAB/zh_CN.po");
        Assert.Contains("msgid \"quote\\\"\"\nmsgstr \"one\\ntwo\"",po);
        Assert.DoesNotContain("KEY",po);
        Assert.Contains("2 messages, 1 conflicting",report.ToString());
        var config=Read("override.cfg");
        Assert.Contains("res://original.en.po",config);
        Assert.DoesNotContain("autoload",config);
    }

    [Theory]
    [InlineData("override.cfg")]
    [InlineData("TranslatorLAB")]
    [InlineData("")]
    public async Task ConfigOnlyWhenNoExistingOverrideOrTranslationFolder(string occupied)
    {
        var root=Directory.CreateTempSubdirectory("godot-csv-");
        try
        {
            string input=Path.Combine(root.FullName,"demo.pck");
            if(occupied=="override.cfg")File.WriteAllText(Path.Combine(root.FullName,occupied),"keep");
            if(occupied=="TranslatorLAB")root.CreateSubdirectory(occupied);
            var settings=Settings(Paths,34,1,"res://old.fr.po");
            byte[] csv="keys,en\nMESSAGE,Hello"u8.ToArray();
            using(var w=new BinaryWriter(File.Create(input)))
            {
                w.Write("GDPC"u8);w.Write(3);w.Write(4);w.Write(6);w.Write(2);w.Write(2);
                w.Write(112L);w.Write(112L+settings.Length+csv.Length);
                w.Write(new byte[72]);w.Write(settings);w.Write(csv);
                w.Write(2);
                void Entry(string path,long offset,long length)
                {
                    w.Write(path.Length);w.Write(Encoding.UTF8.GetBytes(path));w.Write(offset);
                    w.Write(length);w.Write(new byte[20]);
                }
                Entry("res://project.binary",0,settings.Length);
                Entry("res://table.csv",settings.Length,csv.Length);
            }
            using var mem=new MemoryStream();
            Assert.Equal(1,await CreatorCsv.ExportToStreamAsync(input,mem,"en","zh-CN",(_,_)=>Task.FromResult("你好"),default));
            mem.Position=0;
            using var read=new ZipArchive(mem,ZipArchiveMode.Read);
            Assert.Equal(occupied=="",read.GetEntry("Godot/Portable/override.cfg")!=null);
            Assert.Single(read.Entries.Where(x=>x.FullName.EndsWith(".po")));
            if(occupied=="override.cfg")Assert.Equal("keep",File.ReadAllText(Path.Combine(root.FullName,occupied)));
        }
        finally{root.Delete(true);}
    }
}
