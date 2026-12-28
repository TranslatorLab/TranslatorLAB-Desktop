using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class RpgMakerAsideEchoTests
{
    private static string Frame(string text) => @"\.[..." + text + "...]";
    private static readonly string[] Context =
    [
        "Messages arrived for Marlow, Selene and Lennox",
        "The courier found Marlow, Selene and Lennox",
        "A package awaited Marlow, Selene and Lennox",
        "Visitors spoke to Marlow, Selene and Lennox",
        "Someone had invited Marlow, Selene and Lennox",
        "Marlow's desk stood between Selene's chair and Lennox's cupboard"
    ];
    private static readonly string[] Prose =
    [
        "Marlow found his parcel outside the station",
        "Selene kept her map safe until morning",
        "Lennox sketched a bridge in his notebook",
        "He brought the evening papers to the library",
        "She moved the heavy boxes into storage",
        "They wandered through several quiet streets",
        "Marlow never mentioned his plans to anyone",
        "Selene slowly unpacked her tools before sunset",
        "Lennox returned to his office before noon",
        "He could hardly believe the surprising news",
        "She packed a lunch for the journey",
        "With Marlow nearby, they quietly finished packing"
    ];
    private const string Echo = "我已经越过了那条河道";
    private static string Draft(int i,string phrase=Echo,int repeats=2) =>
        @"\.[..." + phrase + (i<repeats ? "，"+phrase : "") + "，" + "春夏秋冬东南西北风雨雪霜"[i] + "天。]";
    private static CatalogEntry Row(string source,int index,int page=0) =>
        new("dialogue",source,"event:show-text","Map003.json",$"$.events[3].pages[{page}].list[{index}].parameters[0]");

    [Theory]
    [InlineData("auto","zh-CN","confirmed",12)]
    [InlineData("en","zh-TW","confirmed",12)]
    [InlineData("en","zh-CN","manual",0)]
    [InlineData("en","zh-CN","separatePage",0)]
    [InlineData("en","zh-CN","missingNames",0)]
    [InlineData("en","zh-CN","fixedPair",0)]
    [InlineData("en","zh-CN","firstPerson",0)]
    [InlineData("en","zh-CN","secondPerson",0)]
    [InlineData("en","zh-CN","imperative",0)]
    [InlineData("en","zh-CN","noPause",0)]
    [InlineData("en","zh-CN","oneRepeat",0)]
    [InlineData("en","zh-CN","our",0)]
    [InlineData("en","zh-CN","friend",0)]
    [InlineData("en","zh-CN","offer",0)]
    [InlineData("fr","zh-CN","confirmed",0)]
    [InlineData("en","ja","confirmed",0)]
    public async Task RequiresIndependentSamePageMachineDraftsAndBacksUpBeforeQuarantine(
        string source,string target,string variant,int expected)
    {
        var root = Directory.CreateTempSubdirectory("aside-echo-");
        try
        {
            var path=Path.Combine(root.FullName,"translations.json");
            var rows=new List<CatalogEntry>();
            var entries=new Dictionary<string,string>();
            var qualities=new Dictionary<string,int>();
            void Add(string text,string translation,bool manual=false,int page=0)
            {
                var key=TranslationCache.Key(source,target,"dialogue",text);
                entries.Add(key,translation);
                qualities.Add(key,manual ? (int)TranslationResultQuality.Curated : 0);
                rows.Add(Row(text,rows.Count,page));
            }
            if (variant!="missingNames")
                foreach(var context in Context) Add(Frame(context),Frame("正常旁白"));
            var phrase=variant switch
            {
                "our"=>"我们的伙伴早已出发了", "friend"=>"我的朋友等在车站外面",
                "offer"=>"让我来看看这份文件吧", _=>Echo
            };
            for(int i=0;i<Prose.Length;i++)
            {
                var s=Frame(variant switch
                {
                    "fixedPair"=>Prose[i]+" nearby today",
                    "firstPerson"=>Prose[i]+" with me",
                    "secondPerson"=>Prose[i]+" beside you",
                    "imperative"=>"Tell him to "+Prose[i],
                    _=>Prose[i]
                });
                Add(variant=="noPause"?s[2..]:s,Draft(i,phrase,variant=="oneRepeat"?1:2),
                    variant=="manual" && i==11,variant=="separatePage" && i==11?1:0);
            }
            var manualText=Frame("They walked back to the harbour late at night");
            Add(manualText,Draft(0),manual:true);
            var raw=JsonSerializer.SerializeToUtf8Bytes(new {version=5, revision=5, entries, qualities, rpgMakerTextSyntaxVersion=2});
            File.WriteAllBytes(path,raw);
            var cache=new TranslationCache(path,repairRpgMakerText:true);
            var engine=target=="zh-TW"?GameEngineKind.RpgMakerMz:GameEngineKind.RpgMakerMv;
            int Check()=>cache.QuarantineShiftedDialogue(rows,source,target,"",default,engine);
            Assert.Equal(expected,Check());
            Assert.Equal(0,Check());
            Assert.Equal(raw,File.ReadAllBytes(path));
            if(expected>0) Assert.Equal(raw,File.ReadAllBytes(Assert.Single(Directory.GetFiles(
                Path.Combine(root.FullName,"language-repairs")))));
            await cache.SavePendingAsync(default);
            cache=new TranslationCache(path,repairRpgMakerText:true);
            Assert.Equal(0,Check());
            Assert.True(cache.TryGet(source,target,"dialogue",manualText,out var keep));
            Assert.Equal(Draft(0),keep);
            Assert.Equal(rows.Count-expected,rows.Count(e=>cache.TryGet(source,target,"dialogue",e.Text,out _)));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task NewEchoesRejectTheWholeChapterAndKnownTranslationsNeverVote(bool known,bool manual)
    {
        var root=Directory.CreateTempSubdirectory("aside-commit-");
        try
        {
            var cache=new TranslationCache(Path.Combine(root.FullName,"translations.json"),repairRpgMakerText:true);
            var settings=new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN",PrimaryTranslationEngine="offline",
                OfflineTranslationModel="hy-mt3",WorkerParallelism=1};
            await using var coordinator=new TranslationCoordinator(cache,new ResilientTranslationProvider(
                new OfflineTranslationProvider(Path.Combine(root.FullName,"no-runtime"))),settings);
            foreach(var context in Context) cache.Set("en","zh-CN","dialogue",Frame(context),Frame("正常旁白"));
            if (known) Assert.True(cache.Publish("en","zh-CN","dialogue","",Frame(Prose[^1]),Draft(11),
                manual?TranslationResultQuality.Curated:TranslationResultQuality.MachineDraft,true).CandidateAccepted);
            const string extra="The library opens tomorrow.";
            var rows=Context.Concat(Prose).Select(Frame).Prepend(extra).Select((s,i)=>Row(s,i)).ToArray();
            int calls=0;
            coordinator.AttachChapters(rows,root.FullName,GameEngineKind.RpgMakerMz,rolling:(input,_,complete,_,_,_,_)=>
            {
                calls++;
                var batch=Assert.Single(input);
                Assert.Equal(Context.Length+(known?1:0),batch.Known!.Count);
                var output=batch.Texts.Select((s,i)=>batch.Known.Contains(i) ? s :
                    i==0?"明天开馆。":Draft(i-Context.Length-1)[3..^1]).ToArray();
                complete(0,output,null);
                return Task.CompletedTask;
            });
            await coordinator.RunCatalogGroupsAsync([0],[],false,(_,_)=>{},default);
            Assert.Equal(1,calls);
            Assert.Equal(known,cache.TryGet("en","zh-CN","dialogue",extra,out _));
            foreach(var text in Prose) Assert.Equal(known,cache.TryGet("en","zh-CN","dialogue",Frame(text),out _));
            if (known)
            {
                Assert.True(cache.TryGet("en","zh-CN","dialogue",Frame(Prose[^1]),out var prior));
                Assert.Equal(Draft(11),prior);
            }
        }
        finally { root.Delete(true); }
    }
}
