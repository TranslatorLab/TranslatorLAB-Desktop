using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class NameLinkTests : IDisposable
{
    private readonly string? _priorLibrary=GameLibrary.IsolatedRoot.Value;
    private const TranslationResultQuality Draft=TranslationResultQuality.MachineDraft;
    private readonly string _root=Directory.CreateTempSubdirectory("tlab-links-").FullName;
    private readonly AppSettings _settings=new() {SourceLanguage="auto",TargetLanguage="zh-CN",
        PrimaryTranslationEngine="offline",OfflineTranslationModel="hy-mt3",SequentialTranslation=true};
    private static CatalogEntry Name(string name) => new("name",name,"character","game/cast.rpy","line:1");
    private static CatalogEntry Say(string line,int position,int menu=0) =>
        new(menu>0?"menu":"dialogue",line,"compiled-ast","game/story.rpyc","line:"+position)
            {StoryChapter=1,ChoiceMenu=menu,ChoiceFlow=1};

    private TranslationCache Open()
    {
        GameLibrary.IsolatedRoot.Value=Path.Combine(_root,"Library");
        var root=Path.Combine(_root,"fixture");
        var data=Directory.CreateDirectory(Path.Combine(root,"game")).FullName;
        var exe=Path.Combine(root,"test.exe");
        if (!File.Exists(exe)) File.WriteAllText(exe,"fixture");
        var library=new GameLibrary(new GameInfo(GameEngineKind.RenPy,exe,root,data,"8"),default);
        return TranslationCache.OpenLibrary(library,"auto","zh-CN",default,sourceLayer:"english");
    }

    private TranslationCoordinator Create(TranslationCache cache)
    {
        var coordinator=new TranslationCoordinator(cache,new OfflineTranslationProvider(Path.Combine(_root,"no-model")),_settings);
        coordinator.SetNativeSourceLanguageHint("en","english");
        return coordinator;
    }
    private static readonly string Scope=RenPyNativeLanguageContext.Scope("english","");
    private static void Seed(TranslationCache c,CatalogEntry e,string v,TranslationResultQuality q=Draft,string? layer=null,string previous="")
        => Assert.True(c.Publish("auto","zh-CN",e.Kind,layer??Scope,e.Text,v,q,true,previous).CandidateAccepted);
    private static string Read(TranslationCache c,CatalogEntry e,string? layer=null)
    {
        Assert.True(c.TryGet("auto","zh-CN",e.Kind,layer??Scope,e.Text,out var value));
        return value;
    }
    public void Dispose()
    {
        GameLibrary.IsolatedRoot.Value=_priorLibrary;
        Directory.Delete(_root,true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorrectionsFollowScopedStoryAndChoiceRowsAndPreserveReview(bool retired)
    {
        var owner=Name("Mira");
        var question=Say("Who took this?",1);
        var choice=Say("Show Mira's photo",2,2);
        var story=Say("{b}Mira{/b} visits [Mira] and Nina.",3);
        var manual=Say("Mira, wait!",4);
        var outside=Say("A different Mira",5);
        var alternate=RenPyNativeLanguageContext.Scope("french","");
        var context=RenPyNativeLanguageContext.Scope("english","path:b");
        var cache=Open();
        Seed(cache,owner,"米拉");
        Seed(cache,question,"这是谁拍的？");
        Seed(cache,choice,"展示米拉的照片",previous:question.Text);
        Seed(cache,story,"{b}Mira{/b}去看[Mira]和妮娜。");
        Seed(cache,story,"{b}米拉{/b}去看[Mira]和妮娜。",layer:alternate);
        Seed(cache,story,"{b}米拉{/b}拜访[Mira]和妮娜。",layer:context);
        Seed(cache,manual,"等一下，米拉。",TranslationResultQuality.Curated);
        Seed(cache,outside,"另一位米拉");
        await cache.SavePendingAsync(default);
        var c=Create(cache);
        TranslationGroupDetails view;
        try
        {
            c.AttachChapters([owner,question,choice,story,manual],_root,GameEngineKind.RenPy);
            view=c.TranslationDetails;
            await cache.SavePendingAsync(default);
            var stale=view.ReadLines(TranslationLineGroup.Choices).Items.Single();
            Assert.Equal("{b}米拉{/b}去看[Mira]和妮娜。",Read(cache,story));
            if (retired) await c.DisposeAsync();
            var item=view.ReadLines(TranslationLineGroup.Names).Items.Single();
            await view.SaveCorrectionAsync(TranslationLineGroup.Names,0,item,"米娅",default);
            Assert.Equal("展示米娅的照片",view.ReadLines(TranslationLineGroup.Choices).Items.Single().Translation);
            await Assert.ThrowsAsync<TranslationCorrectionException>(()=>
                view.SaveCorrectionAsync(TranslationLineGroup.Choices,0,stale,"旧改动",default));
            var disk=Open();
            Assert.Equal("米娅",Read(disk,owner));
            Assert.Equal("展示米娅的照片",Read(disk,choice));
            Assert.Equal("{b}米娅{/b}去看[Mira]和妮娜。",Read(disk,story));
            Assert.Equal("{b}米娅{/b}拜访[Mira]和妮娜。",Read(disk,story,context));
            Assert.Equal("{b}米拉{/b}去看[Mira]和妮娜。",Read(disk,story,alternate));
            Assert.Equal("等一下，米拉。",Read(disk,manual));
            Assert.Equal("另一位米拉",Read(disk,outside));
            Assert.False(disk.NeedsChoiceReview("auto","zh-CN",Scope,choice.Text,question.Text));
            Assert.True(disk.NeedsChoiceReview("auto","zh-CN",Scope,choice.Text,"Another question?"));
        }
        finally { if (!retired) await c.DisposeAsync(); }
    }

    [Fact]
    public async Task PossessiveDialogueAndNameOnlyChoiceUseRoleWithoutExtraInference()
    {
        var owner=Name("Mira");
        var caption=Say("Mira",2,2);
        var story=Say("Look at Mira’s photos.",3);
        var cache=Open();
        Seed(cache,owner,"米拉");
        await using var coordinator=Create(cache);
        int calls=0;
        var rows=new[]{owner,caption,story};
        coordinator.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(jobs,_,complete,_,_,_)=>
        {
            calls++;
            var job=Assert.Single(jobs);
            // The full chapter retains the resolved choice as context.
            Assert.Equal(new[]{"[V001]","Look at [V002]’s photos."},job.Texts);
            Assert.Contains(0,job.Known!);
            complete(0,["[V001]","看看[V002]的照片。"],null);
            return Task.CompletedTask;
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,coordinator,cache,_settings,null,default);
        Assert.Equal(1,calls);
        Assert.Equal("米拉",Read(cache,caption));
        Assert.Equal("看看米拉的照片。",Read(cache,story));
    }

    [Fact]
    public void TokenBoundariesAndAmbiguousWordsDoNotBecomeRoles()
    {
        var links=new NameLinks(["Mira","Mira Stone","Will","May","Mom"],"auto","zh-CN",Scope);
        string t="Mira Stone, [Mira] {font=Mira.ttf}Mira-Jane{/font} and Mira's sister. Will May meet Mom?";
        links.Add("dialogue",t);
        var row=Assert.Single(links.Rows).Value;
        Assert.Equal(2,row.Counts.Count);
        Assert.Equal(1,row.Counts["Mira"]);
        Assert.Equal(1,row.Counts["Mira Stone"]);
        Assert.Null(NameLinks.Rewrite(t,"米拉和米拉", "Mira",1,"米拉","米娅"));
        Assert.Null(NameLinks.Rewrite("Mira!","安全！","Mira",1,"安","米娅"));
        Assert.Equal("米娅知道[Mira]。",NameLinks.Rewrite("Mira knows [Mira].","Mira知道[Mira]。","Mira",1,"米拉","米娅"));
    }

    [Fact]
    public async Task ConflictingOwnersDoNotRewriteExistingChinese()
    {
        var cache=Open();
        var owner=Name("Mira");
        var other=Name("Mila");
        var story=Say("Mira and Mila.",1);
        Seed(cache,owner,"米拉");
        Seed(cache,other,"米拉");
        Seed(cache,story,"米拉和米拉。");
        await using var c=Create(cache);
        c.AttachChapters([owner,other,story],_root,GameEngineKind.RenPy);
        var view=c.TranslationDetails;
        var row=view.ReadLines(TranslationLineGroup.Names).Items.First(r=>r.Source=="Mira");
        await view.SaveCorrectionAsync(TranslationLineGroup.Names,0,row,"米娅",default);
        Assert.Equal("米拉和米拉。",Read(cache,story));
    }
}
