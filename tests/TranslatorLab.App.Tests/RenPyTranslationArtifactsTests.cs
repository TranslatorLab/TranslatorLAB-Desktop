using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RenPyTranslationArtifactsTests
{
    private const string Batch = "translation_batch_01.json";
    private static readonly string[] Languages = ["german","japanese","schinese","korean"];
    private static readonly string[] Lines = ["Open the old window.", "Don't move.", "Continue", "Turn to the north."];
    private static CatalogEntry FileRow(string file, string node, string text) =>
        new("text",text,"file:"+file,"tools/"+file,node);
    private static CatalogEntry[] Script() => Lines.Select((s,i) =>
        new CatalogEntry("dialogue",s,"label:start","game/main.rpy","line:"+(i+2))).ToArray();
    private static IEnumerable<CatalogEntry> Export(string filename=Batch)
    {
        for(int i=0;i<Languages.Length;i++)
        {
            yield return FileRow(filename,$"$.languages[{i}]",Languages[i]);
            foreach(string s in Lines)
            {
                var key=s=="Continue"?".Continue":"['"+s.Replace("'","\\'")+"']";
                yield return FileRow(filename,"$.translations"+key+$"[{i}]","Translation "+i);
            }
        }
    }
    private static async Task<IReadOnlyList<CatalogEntry>> Reload(IEnumerable<CatalogEntry> entries)
    {
        var root=Directory.CreateTempSubdirectory("tlab-tools-");
        try
        {
            var path=Path.Combine(root.FullName,"catalog.json");
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new {schemaVersion=1,entries},
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            File.WriteAllBytes(path,bytes);
            var rows=await new GameTextCatalogScanner().LoadCatalogAsync(path);
            Assert.Equal(bytes,File.ReadAllBytes(path));
            return rows;
        }
        finally {root.Delete(true);}
    }

    [Fact]
    public async Task RecognizedColumnsLeaveRealScriptRuntimeAndNeighboringKeysAlone()
    {
        var row=Export().Last();
        CatalogEntry[] keep=[..Script(),row with {Source="game/data/"+Batch},
            row with {Node="$.visible.label"},row with {Context="runtime:ui"},
            row with {Source="tools/levels.json",Context="file:levels.json"}];
        var result=await Reload(Export().Concat(keep).Reverse());
        Assert.Equal(keep.Length,result.Count);
        Assert.All(keep,item=>Assert.Contains(item,result));
    }

    [Fact]
    public void FreshScanSkipsRecognizedBatchesButNotGameDataOrUnknownFields()
    {
        var root=Directory.CreateTempSubdirectory("tlab-fresh-tools-");
        try
        {
            var game=root.CreateSubdirectory("game");
            var tools=root.CreateSubdirectory("tools");
            File.WriteAllText(Path.Combine(game.FullName,"main.rpy"),"label start:\n"+
                string.Join("\n",Lines.Select(s=>"    \""+s+"\"")));
            string data=JsonSerializer.Serialize(new {languages=Languages,
                translations=Lines.ToDictionary(s=>s,s=>new[]{"Hallo Leute","こんにちは","大家好","안녕하세요"}),
                label="Visible label"});
            var file=Path.Combine(tools.FullName,Batch);
            File.WriteAllText(file,data);
            File.WriteAllText(Path.Combine(game.FullName,Batch),data);
            var rows=new GameTextCatalogScanner().ScanDirectory(root.FullName,GameEngineKind.RenPy);
            Assert.DoesNotContain(rows,r=>r.Source=="tools/"+Batch && r.Node.StartsWith("$.translations"));
            Assert.Contains(rows,r=>r.Source=="tools/"+Batch && r.Text=="Visible label");
            Assert.Contains(rows,r=>r.Source=="game/"+Batch && r.Node.StartsWith("$.translations"));
            Assert.All(Lines,s=>Assert.Contains(rows,r=>r.Kind=="dialogue"&&r.Text==s));
            Assert.Equal(data,File.ReadAllText(file));
        }
        finally {root.Delete(true);}
    }

    [Fact]
    public async Task UnconfirmedTablesRemainInTheCatalog()
    {
        foreach(var group in new[]{
            Export().ToArray(),
            Export().Concat(Script().Take(2)).ToArray(),
            Export("dialogue.json").Concat(Script()).ToArray(),
            Export().Skip(1).Concat(Script()).ToArray(),
            Export().Append(FileRow(Batch,"$.translations.Other[11]","Unexpected column")).Concat(Script()).ToArray(),
            Export().Where(e=>e.Node.StartsWith("$.languages")||e.Node.EndsWith("[0]")).Concat(Script()).ToArray(),
            Export().Select(e=>e.Node.StartsWith("$.languages")?e with{Text="japanese"}:e).Concat(Script()).ToArray()})
        {
            var rows=await Reload(group);
            Assert.Equal(group.Length,rows.Count);
        }
    }

    [Fact]
    public async Task RequireConfirmedBatchesForCompanionExportsAndMatchOnlyMetadata()
    {
        var progress=FileRow("translation_progress.json","$.note","Review the remaining English locale entries.");
        var variant=FileRow("translation_progress.json","$.portuguese_variant","Brazilian");
        var label=progress with{Node="$.caption",Text="Play the game"};
        var hashes=Enumerable.Range(0,4).Select(i=>FileRow("localization_english_baseline.json",
            "$['game/part"+i+".rpy']",new string('a',64))).ToArray();
        var normal=hashes[0] with {Text="Start your journey",Node="$.quest"};
        var fixes=Languages.SelectMany(lang=>Lines.Select(s=>FileRow("interface_translation_fixes.json",
            "$."+lang+"['"+s.Replace("'","\\'")+"']","A new label"))).ToArray();
        CatalogEntry[] companion=[..hashes,..fixes,progress,variant];
        var standalone=await Reload(companion.Concat(Script()));
        Assert.All(companion,x=>Assert.Contains(x,standalone));
        var result=await Reload([..Script(),..Export(),..Export("translation_batch_2.json"),..companion,label,normal]);
        Assert.All(companion,x=>Assert.DoesNotContain(x,result));
        Assert.Contains(label,result);
        Assert.Contains(normal,result);
    }

    [Fact]
    public async Task LibraryReadmeNeedsBothPathAndSelfReference()
    {
        CatalogEntry Row(int i,string s)=>new("text",s,"file:libs.txt","game/libs/libs.txt","line:"+i);
        CatalogEntry[] body=[Row(1,"The game/libs/ directory contains libraries."),Row(2,"Files to put in game/libs."),
            Row(4,"Ren'Py reads game/libs/libs.txt here."),Row(5,"Read before any other file in game/."),Row(6,"Use its name under game/libs here.")];
        var actual=body[0] with {Source="game/notes/libs.txt"};
        var extra=Row(8,"Enter the library.");
        Assert.Equal(4,(await Reload(body.Take(3).Append(extra))).Count);
        var rows=await Reload([..Script(),..body,actual,extra]);
        Assert.Contains(actual,rows);
        Assert.Contains(extra,rows);
        Assert.All(body,r=>Assert.DoesNotContain(r,rows));
    }
}
