using System.Text;
using System.IO.Compression;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class CreatorBatchTests : IDisposable
{
    private sealed class Provider : IStreamingTranslationProvider,ITranslationProviderCapacity
    {
        public string DisplayName=>"local fixture";
        public int MaximumBatchItems{get;init;}=30;
        public long MaximumBatchUtf8Bytes{get;init;}=12000;
        public List<string[]> Calls{get;}=[];
        public CancellationTokenSource? Stop;
        public bool Corrupt;
        public string Prefix="翻译";
        public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)=>
            TranslateStreamingAsync(items,settings,progress,null,token);

        public Task<IReadOnlyDictionary<string,string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,Action<TranslationProviderItem>? ready,CancellationToken token)
        {
            Calls.Add(items.Select(x=>x.Text).ToArray());
            Assert.InRange(items.Count,1,MaximumBatchItems);
            if(items.Count>1)Assert.True(items.Sum(i=>Encoding.UTF8.GetByteCount(i.Text))<=MaximumBatchUtf8Bytes);
            var result=new Dictionary<string,string>();
            foreach(var item in items.Reverse())
            {
                result.Add(item.Id,Prefix+item.Text);
                ready?.Invoke(new(item.Id,result[item.Id]));
                Stop?.Cancel();
                token.ThrowIfCancellationRequested();
            }
            if(Corrupt)result.Clear();
            return Task.FromResult<IReadOnlyDictionary<string,string>>(result);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    public async Task RpgUpgradeUsesOnlyExactFieldsAndRebuildsCurrentEvents(int capacity)
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        var old=Directory.CreateDirectory(Path.Combine(project,"www/data")).FullName;
        var next=root.CreateSubdirectory("update").FullName;
        var data=Directory.CreateDirectory(Path.Combine(next,"data")).FullName;
        const string original="""
        [{"list":[{"code":401,"parameters":["Hello \\V[1]!"]},
        {"code":401,"parameters":["This will change."]},
        {"code":102,"parameters":[["Yes","No"]]},
        {"code":355,"parameters":["obsolete()"]}]}]
        """;
        File.WriteAllText(Path.Combine(old,"CommonEvents.json"),original);
        File.WriteAllText(Path.Combine(old,"Items.json"),"""[{"name":"Deleted"}]""");
        var model=new Provider{MaximumBatchItems=capacity,Prefix="旧"};
        Task<int> Export(string folder,string name,string? from=null)=>CreatorExport.RunAsync(
            CreatorFormat.RpgMaker,folder,FileAt(name),settings,name,model,null,default,
            previousPack:from==null?null:FileAt(from));
        await Export(project,"v1");
        Directory.Delete(old,true);
        const string updated="""
        [{"list":[{"code":102,"parameters":[["No","Yes"]]},
        {"code":402,"parameters":[0,"No"]},{"code":401,"parameters":["Hello \\V[1]!"]},
        {"code":401,"parameters":["Changed line."]},{"code":401,"parameters":["Hello \\V[2]!"]},
        {"code":355,"parameters":["current()"]}]}]
        """;
        File.WriteAllText(Path.Combine(data,"CommonEvents.json"),updated);
        model.Calls.Clear();
        model.Prefix="新";
        await Export(next,"v2","v1");
        Assert.Equal(new[]{"Changed line.","Hello"},model.Calls.SelectMany(x=>x));
        using var zip=ZipFile.OpenRead(FileAt("v2"));
        Assert.Null(zip.GetEntry("www/data/Items.json"));
        Assert.Null(zip.GetEntry("data/Items.json"));
        using var input=zip.GetEntry("data/CommonEvents.json")!.Open();
        var list=System.Text.Json.Nodes.JsonNode.Parse(input)![0]!["list"]!;
        Assert.Equal("旧No",list[1]!["parameters"]![1]!.ToString());
        Assert.Equal(@"旧Hello \V[1]!",list[2]!["parameters"]![0]!.ToString());
        Assert.Equal("新Changed line.",list[3]!["parameters"]![0]!.ToString());
        Assert.Equal(@"新Hello \V[2]!",list[4]!["parameters"]![0]!.ToString());
        Assert.Equal("current()",list[5]!["parameters"]![0]!.ToString());
        Assert.Equal(updated,File.ReadAllText(Path.Combine(data,"CommonEvents.json")));
        model.Calls.Clear();
        await Export(next,"v3","v2");
        Assert.Empty(model.Calls);
    }

    [Theory]
    [InlineData("wrong-language")]
    [InlineData("unsafe")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("extra")]
    public async Task RpgRejectsUnusableIndexWithoutReplacingFiles(string test)
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        Directory.CreateDirectory(Path.Combine(project,"data"));
        File.WriteAllText(Path.Combine(project,"data","Items.json"),"""[{"name":"Hello"}]""");
        using(var zip=ZipFile.Open(FileAt("old"),ZipArchiveMode.Create))
        {
            var entries=test=="missing"?0:test=="duplicate"?2:1;
            for(int i=0;i<entries;i++)
            {
                using var output=zip.CreateEntry(RpgMakerReuse.Entry).Open();
                System.Text.Json.JsonSerializer.Serialize(output,new{
                    format="rpg-1",source="en",target=test=="wrong-language"?"ja":"zh-CN",
                    fields=new Dictionary<string,string[]>{
                        [RpgMakerReuse.Key("Hello")]=test=="extra"?["One","Two"]:[test=="unsafe"?@"\V[1]":"Safe"]
                    }
                });
            }
        }
        var model=new Provider();
        await Assert.ThrowsAsync<InvalidDataException>(()=>CreatorExport.RunAsync(CreatorFormat.RpgMaker,
            project,FileAt("updated"),settings,"new",model,null,default,previousPack:FileAt("old")));
        Assert.Empty(model.Calls);
        Assert.False(File.Exists(FileAt("updated")));
        Assert.True(File.Exists(FileAt("old")));
    }

    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("translator-batch-");
    private readonly string project,script,fonts;
    private readonly AppSettings settings=new(){SourceLanguage="en",TargetLanguage="zh-CN"};
    public CreatorBatchTests()
    {
        project=root.CreateSubdirectory("draft").FullName;
        script=Path.Combine(root.CreateSubdirectory("draft/game").FullName,"story.rpy");
        fonts=root.CreateSubdirectory("fonts").FullName;
        File.WriteAllText(Path.Combine(fonts,"NotoSansCJKsc-Regular.otf"),"OTTO-synthetic-font-fixture");
        File.WriteAllText(Path.Combine(fonts,"OFL.txt"),"SIL OPEN FONT LICENSE\nSynthetic font fixture only.\n");
    }
    public void Dispose()=>root.Delete(true);
    private string FileAt(string name)=>Path.Combine(root.FullName,name+".zip");
    private Task<int> Run(Provider provider,string name,string? previous=null,CancellationToken token=default)
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        return CreatorExport.RunAsync(CreatorFormat.RenPyProject,project,FileAt(name),settings,"fixture",
            provider,null,token,fonts,previous);
    }
    private void Lines(params string[] lines)=>File.WriteAllLines(script,lines.Select(s=>"\""+s+"\""));

    [Fact]
    public async Task ChunksRespectLimitsAndReverseOrderAndProtectedDuplicates()
    {
        Lines("Hello [first]!","Hello [second]!","Go home","Run away","Go home","Longer message");
        var model=new Provider{MaximumBatchItems=2,MaximumBatchUtf8Bytes=27};
        Assert.Equal(5,await Run(model,"first"));
        Assert.Equal(4,model.Calls.Sum(c=>c.Length));
        Assert.Contains(model.Calls,c=>c.Length==2);
        Assert.DoesNotContain(model.Calls.SelectMany(c=>c),s=>s.Contains('['));
        var pack=CreatorReview.Load(FileAt("first"),default);
        Assert.All(pack.Rows,row=>Assert.Equal("翻译"+row.Original,row.Value));
        model.Calls.Clear();
        Assert.Equal(5,await Run(model,"again"));
        Assert.Empty(model.Calls);
    }

    [Fact]
    public async Task ChangedSourceCannotOverrideReviewedRowsAndObsoleteOnesDisappear()
    {
        Lines("Leave","Leave ","Stay","Obsolete");
        await Run(new Provider(),"base");
        var draft=CreatorReview.Load(FileAt("base"),default);
        draft.Rows.Single(x=>x.Original=="Leave").Value="离开这里";
        await draft.SaveAsync(FileAt("review"),default,fonts);
        Lines("Leave","Leave ","Stay here","New choice");
        var model=new Provider();
        Assert.Equal(4,await Run(model,"new",FileAt("review")));
        Assert.Equal(new[]{"Stay here","New choice"},Assert.Single(model.Calls));
        var rows=CreatorReview.Load(FileAt("new"),default).Rows;
        Assert.Equal("离开这里",rows.Single(x=>x.Original=="Leave").Value);
        Assert.Equal("翻译Leave ",rows.Single(x=>x.Original=="Leave ").Value);
        Assert.DoesNotContain(rows,x=>x.Original=="Obsolete");
        using var zip=ZipFile.OpenRead(FileAt("new"));
        using var reader=new StreamReader(zip.GetEntry("TranslatorLAB-report.txt")!.Open());
        Assert.Contains("Reused from previous ZIP: 2",reader.ReadToEnd());
    }

    [Fact]
    public async Task PriorPackMustMatchLanguageBeforeAnyTextIsSent()
    {
        Lines("Welcome");
        await Run(new Provider(),"old");
        settings.TargetLanguage="ja";
        var model=new Provider();
        await Assert.ThrowsAsync<InvalidDataException>(()=>Run(model,"bad",FileAt("old")));
        Assert.Empty(model.Calls);
        Assert.False(File.Exists(FileAt("bad")));
    }

    [Fact]
    public async Task CancelMidBatchAndResumeOnlyUnfinishedLines()
    {
        Lines("One","Two","Three");
        using var stop=new CancellationTokenSource();
        var interrupted=new Provider{Stop=stop};
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Run(interrupted,"broken",token:stop.Token));
        Assert.False(File.Exists(FileAt("broken")));
        var model=new Provider();
        Assert.Equal(3,await Run(model,"complete"));
        Assert.Equal(new[]{"One","Two"},Assert.Single(model.Calls));
    }

    [Fact]
    public async Task IncompleteFinalCannotPoisonResumeJournal()
    {
        Lines("One","Two");
        await Assert.ThrowsAsync<InvalidDataException>(()=>Run(new Provider{Corrupt=true},"invalid"));
        var model=new Provider();
        Assert.Equal(2,await Run(model,"retry"));
        Assert.Equal(2,Assert.Single(model.Calls).Length);
    }

    [Fact]
    public async Task TwineUsesBytesAndItemLimits()
    {
        var model=new Provider{MaximumBatchItems=2,MaximumBatchUtf8Bytes=12};
        var batch=new CreatorBatch(CreatorFormat.Twine,settings,model,new(),TextWriter.Null,null);
        var html="<html><body><tw-storydata format=\"SugarCube\" format-version=\"2.37.3\"><tw-passagedata name=\"Start\">一二三\n四五六\nFoo\nBar\nBaz</tw-passagedata></tw-storydata></body></html>";
        using var output=new MemoryStream();
        Assert.Equal(5,await CreatorTwine.WriteAsync(Encoding.UTF8.GetBytes(html),output,"zh-CN",batch.Translate,default,batch));
        Assert.Equal(3,model.Calls.Count);
    }

    [Theory]
    [InlineData("data")]
    [InlineData("www/data")]
    public async Task RpgProjectBatchesOnlyVisibleTextAndReusesAcrossFiles(string folder)
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(root.FullName,"Library");
        var data=Directory.CreateDirectory(Path.Combine(project,folder)).FullName;
        const string json="""
        [{"list":[{"code":101,"parameters":["face",0,0,0,"Speaker"]},
        {"code":401,"parameters":["Hello \\V[1]!"]},{"code":355,"parameters":["secret"]},
        {"code":102,"parameters":[["Accept","Leave"]]},
        {"code":402,"parameters":[1,"Leave"]}]}]
        """;
        File.WriteAllText(Path.Combine(data,"CommonEvents.json"),json);
        File.WriteAllText(Path.Combine(data,"Items.json"),"""[{"name":"Accept","note":"secret"}]""");
        var model=new Provider();
        Task<int> Export(string name)=>CreatorExport.RunAsync(CreatorFormat.RpgMaker,project,FileAt(name),
            settings,"fixture",model,null,default);
        Assert.Equal(5,await Export("first"));
        Assert.Equal(new[]{"Speaker","Hello","Accept","Leave"},Assert.Single(model.Calls));
        using var zip=ZipFile.OpenRead(FileAt("first"));
        using var stream=zip.GetEntry(folder+"/CommonEvents.json")!.Open();
        var list=System.Text.Json.Nodes.JsonNode.Parse(stream)![0]!["list"]!;
        Assert.Equal(@"翻译Hello \V[1]!",list[1]!["parameters"]![0]!.ToString());
        Assert.Equal("secret",list[2]!["parameters"]![0]!.ToString());
        Assert.Equal("翻译Leave",list[4]!["parameters"]![1]!.ToString());
        Assert.Equal(json,File.ReadAllText(Path.Combine(data,"CommonEvents.json")));
        model.Calls.Clear();
        Assert.Equal(5,await Export("second"));
        Assert.Empty(model.Calls);
    }

    [Theory]
    [InlineData(@"\V[5]")]
    [InlineData("%1")]
    [InlineData("<plugin>")]
    public async Task RpgInvalidRepliesAreNotJournaledAndOldBadEntriesAreReplaced(string prefix)
    {
        var model=new Provider{Prefix=prefix};
        using var journal=new StringWriter();
        var cache=new Dictionary<string,string>();
        var batch=new CreatorBatch(CreatorFormat.RpgMaker,settings,model,cache,journal,null);
        await Assert.ThrowsAsync<InvalidDataException>(()=>batch.PrepareAsync(["Yes","No"],default));
        Assert.Empty(cache);
        Assert.Empty(journal.ToString());
        cache[Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("Yes"u8))]=prefix+"Yes";
        model.Prefix="翻译";
        await batch.PrepareAsync(["Yes","No"],default);
        Assert.Equal("翻译Yes",await batch.Translate("Yes",default));
        Assert.Equal(2,model.Calls.Count);
        Assert.Equal(2,model.Calls.Last().Length);
    }
    [Theory]
    [InlineData("data")]
    [InlineData("www/data")]
    public async Task RpgNameFramesProtectNestedCommandsInBatchAndResume(string folder)
    {
        var data=Directory.CreateDirectory(Path.Combine(project,folder)).FullName;
        const string json="""
        [{"list":[{"code":401,"parameters":["\\NT<\\C[3]Guard\\C[0]>\\FBHalt!"]},
                  {"code":401,"parameters":["\\N<Guard>\\FIWait!"]},
                  {"code":355,"parameters":["\\N<Guard>"]}]}]
        """;
        var original=Path.Combine(data,"CommonEvents.json");
        File.WriteAllText(original,json);
        var model=new Provider{Prefix="bad>"};
        using var journal=new StringWriter();
        var key=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("Guard"u8));
        var cache=new Dictionary<string,string>{{key,"cached>damage"}};
        var batch=new CreatorBatch(CreatorFormat.RpgMaker,settings,model,cache,journal,null);
        using var invalid=new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(()=>CreatorRpgMaker.WriteAsync(project,invalid,batch,default));
        Assert.Empty(journal.ToString());
        Assert.Equal(new[]{"Guard","Halt!","Wait!"},Assert.Single(model.Calls));
        model.Prefix="译";
        using var output=new MemoryStream();
        Assert.Equal(2,await CreatorRpgMaker.WriteAsync(project,output,batch,default));
        Assert.Equal(2,model.Calls.Count);
        output.Position=0;
        using var zip=new ZipArchive(output,ZipArchiveMode.Read);
        using var entry=zip.GetEntry(folder+"/CommonEvents.json")!.Open();
        var list=System.Text.Json.Nodes.JsonNode.Parse(entry)![0]!["list"]!;
        Assert.Equal(@"\NT<\C[3]译Guard\C[0]>\FB译Halt!",list[0]!["parameters"]![0]!.ToString());
        Assert.Equal(@"\N<译Guard>\FI译Wait!",list[1]!["parameters"]![0]!.ToString());
        Assert.Equal(@"\N<Guard>",list[2]!["parameters"]![0]!.ToString());
        Assert.Equal(json,File.ReadAllText(original));
        using var again=new MemoryStream();
        Assert.Equal(2,await CreatorRpgMaker.WriteAsync(project,again,batch,default));
        Assert.Equal(2,model.Calls.Count);
    }

    [Fact]
    public async Task RpgNarrationNeverReusesBrokenFrames()
    {
        var model=new Provider{Prefix="]["};
        using var journal=new StringWriter();
        var key=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("Wait!"u8));
        var cache=new Dictionary<string,string>{{key,"bad]frame"}};
        var batch=new CreatorBatch(CreatorFormat.RpgMaker,settings,model,cache,journal,null);
        batch.RegisterNarration("Wait!");
        await Assert.ThrowsAsync<InvalidDataException>(()=>batch.PrepareAsync(["Wait!"],default));
        Assert.Empty(journal.ToString());
        model.Prefix="好";
        Assert.Equal("好Wait!",await batch.Translate("Wait!",default));
        Assert.Equal(2,model.Calls.Count);
    }
}
