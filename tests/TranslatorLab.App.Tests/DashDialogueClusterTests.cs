using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class DashDialogueClusterTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("dash-dialogue-");
    public void Dispose() => _root.Delete(true);

    private static readonly string[] Sentences =
    [
        "We left the station after sunset.",
        "She brought the books to the house.",
        "Could you watch the door tonight?",
        "They forgot to bring the tickets.",
        "Please bring us the morning paper.",
        "When will the next train arrive?",
        "What happened?",
        "Not today..."
    ];
    private static CatalogEntry Row(string s,int i) => new("dialogue",s,"label:travel","game/main.rpy","line:"+(i+1));

    [Theory]
    [InlineData("en","zh-CN","all",8)]
    [InlineData("auto","zh-TW","all",8)]
    [InlineData("en","zh-CN","curated",0)]
    [InlineData("en","zh-CN","choice",0)]
    [InlineData("en","zh-CN","differentChapter",0)]
    [InlineData("en","zh-CN","repeated",0)]
    [InlineData("en","zh-CN","short",0)]
    [InlineData("en","zh-CN","sameStart",0)]
    [InlineData("en","zh-CN","punctuation",0)]
    [InlineData("fr","zh-CN","all",0)]
    [InlineData("en","ja","all",0)]
    public async Task OnlyIndependentDraftsInOneChapterAreQuarantined(string source,string target,
        string variant,int expected)
    {
        string layer=RenPyNativeLanguageContext.Scope("",""), other=RenPyNativeLanguageContext.Scope("archive","");
        var rows=Sentences.Select(Row).ToList();
        switch (variant)
        {
            case "choice": rows[7]=rows[7] with {Kind="menu"}; break;
            case "differentChapter": rows[7]=rows[7] with {Context="label:other"}; break;
            case "repeated": rows[7]=rows[6] with {Text="What happened!"}; break;
            case "short": rows[0]=Row("Those books...",0); break;
            case "sameStart": rows=Sentences.Select((s,i)=>Row("We believe "+s.ToLowerInvariant(),i)).ToList(); break;
        }
        string[] safe = ["Michael Walker...", "Bang boom!", "Press the door button twice.",
            "Draw a dash on the page.", "Waiting...", "He heard [noise] at the door.", "{i}Where are the books?{/i}",
            "Do you know this song?", "Read the English message.", "-------"];
        rows.AddRange(safe.Select((s,i)=>Row(s,i+10)));
        string Key(CatalogEntry e,string lang) => TranslationCache.Key(source,target,e.Kind,lang,e.Text);
        var entries=new Dictionary<string,string>();
        var qualities=new Dictionary<string,int>();
        foreach (var lang in new[]{layer,other})
            for (int i=0;i<rows.Count;i++)
            {
                string key=Key(rows[i],lang);
                entries[key]=variant=="punctuation"&&i==7?"—":"-";
                qualities[key]=variant=="curated"&&i==0?200:0;
            }
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new {version=5,revision=1,entries,qualities});
        var path=Path.Combine(_root.FullName,"translations.json");
        File.WriteAllBytes(path,bytes);
        var cache=new TranslationCache(path);
        Assert.Equal(expected,cache.QuarantineShiftedDialogue(rows,source,target,layer,default));
        Assert.Equal(0,cache.QuarantineShiftedDialogue(rows,source,target,layer,default));
        Assert.Equal(bytes,File.ReadAllBytes(path));
        if (expected>0)
            Assert.Equal(bytes,File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName,"language-repairs")))));
        await cache.SavePendingAsync(default);
        var reopened=new TranslationCache(path);
        for(int i=0;i<rows.Count;i++)
        {
            var e=rows[i];
            Assert.True(reopened.TryGet(source,target,e.Kind,other,e.Text,out _));
            Assert.Equal(i>=expected,reopened.TryGet(source,target,e.Kind,layer,e.Text,out _));
        }
    }

    [Theory]
    [InlineData(false,false,false)]
    [InlineData(true,false,false)]
    [InlineData(false,true,false)]
    [InlineData(true,true,true)]
    public async Task RejectsBadChapterBeforePublishingAnythingAndSkipsKnownRows(
        bool grouped,bool known,bool manual)
    {
        string layer=RenPyNativeLanguageContext.Scope("","");
        var cache=new TranslationCache(Path.Combine(_root.FullName,"translations.json"),
            new RenPyNativeTranslationStore(_root.FullName,"en","zh-CN"));
        var settings=new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN",WorkerParallelism=1};
        await using var coordinator=new TranslationCoordinator(cache,new Dummy(),settings);
        coordinator.SetNativeSourceLanguageHint("en","");
        if (known)
            Assert.True(cache.Publish("en","zh-CN","dialogue",layer,Sentences[0],"-",
                manual?TranslationResultQuality.Curated:TranslationResultQuality.MachineDraft,true).CandidateAccepted);
        const string other="The shops are open.";
        var rows=Sentences.Prepend(other).Select(Row).ToArray();
        var output=Sentences.Select(_=>"-").Prepend("商店营业了。").ToArray();
        int attempts=0;
        coordinator.AttachChapters(rows,_root.FullName,GameEngineKind.RenPy,
            submit:(_,_,_,_,_)=>{ attempts++; return Task.FromResult<IReadOnlyList<string>>(output); },
            submitGroup:(inputs,_,finished,_,_,_)=>{
                attempts++;
                Assert.Equal(output.Length,Assert.Single(inputs).Texts.Count);
                finished(0,output,null);
                return Task.CompletedTask;
            });
        if (grouped)
            await coordinator.RunCatalogGroupsAsync([0],[],false,(_,_)=>{},default);
        else
            Assert.Equal(known,await coordinator.EnsureChapterAsync(0,default));
        Assert.Equal(1,attempts);
        foreach(var e in rows)
            Assert.Equal(known,cache.TryGet("en","zh-CN","dialogue",layer,e.Text,out _));
        if(known)
        {
            Assert.True(cache.TryGetEntry("en","zh-CN","dialogue",layer,Sentences[0],out var hit));
            Assert.Equal(manual?TranslationResultQuality.Curated:TranslationResultQuality.MachineDraft,hit.Quality);
        }
    }

    [Fact]
    public async Task VariableAndStyleRowsCannotCompleteAClusterOfSevenNewDrafts()
    {
        var cache=new TranslationCache(Path.Combine(_root.FullName,"translations.json"),
            new RenPyNativeTranslationStore(_root.FullName,"en","zh-CN"));
        var settings=new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN",WorkerParallelism=1};
        await using var coordinator=new TranslationCoordinator(cache,new Dummy(),settings);
        coordinator.SetNativeSourceLanguageHint("en","");
        var rows=Sentences.Take(7).Append("{i}We left the lobby together.{/i}")
            .Append("Has [guest] gone home already?").Select(Row).ToArray();
        coordinator.AttachChapters(rows,_root.FullName,GameEngineKind.RenPy,submit:(texts,_,_,_,_)=>
        {
            var output=texts.Select((text,i)=>i<7 ? "-" : text.Replace("We left the lobby together.","-")
                .Replace("Has ","").Replace(" gone home already?","-")).ToArray();
            return Task.FromResult<IReadOnlyList<string>>(output);
        });
        Assert.True(await coordinator.EnsureChapterAsync(0,default));
        string layer=RenPyNativeLanguageContext.Scope("","");
        Assert.True(cache.TryGet("en","zh-CN","dialogue",layer,rows[7].Text,out var style));
        Assert.Equal("{i}-{/i}",style);
        Assert.True(cache.TryGet("en","zh-CN","dialogue",layer,rows[8].Text,out var variable));
        Assert.Equal("[guest]-",variable);
    }

    private sealed class Dummy : ITranslationProvider,ITranslationProviderResultQuality
    {
        public string DisplayName => "test";
        public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
        public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token) =>
            throw new NotSupportedException();
    }
}
