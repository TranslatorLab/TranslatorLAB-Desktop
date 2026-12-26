using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class InterfaceMenuTests : IDisposable
{
    private readonly string? _priorLibrary=GameLibrary.IsolatedRoot.Value;
    private readonly string _root=Directory.CreateTempSubdirectory("tlab-buttons-").FullName;
    private static readonly string Scope=RenPyNativeLanguageContext.Scope("english","");
    private static readonly AppSettings Settings=new() { SourceLanguage="auto",TargetLanguage="zh-CN",
        PrimaryTranslationEngine="offline",OfflineTranslationModel="hy-mt3",SequentialTranslation=true };
    private static CatalogEntry Button(string text) =>
        new("menu",text,"compiled-ast","game/buttons.rpyc","line:5") { StoryChapter=-1 };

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
        var coordinator=new TranslationCoordinator(cache,new OfflineTranslationProvider(Path.Combine(_root,"no-model")),Settings);
        coordinator.SetNativeSourceLanguageHint("en","english");
        return coordinator;
    }

    private static void Seed(TranslationCache c,string kind,string text,string value,TranslationResultQuality q=TranslationResultQuality.MachineDraft)
        => Assert.True(c.Publish("auto","zh-CN",kind,Scope,text,value,q,true).CandidateAccepted);

    private static void Check(TranslationCache cache,string text,string value)
    {
        Assert.True(cache.TryGet("auto","zh-CN","ui",Scope,text,out var display));
        Assert.Equal(value,display);
        Assert.True(cache.TryGetEntry("auto","zh-CN","ui",RenPyNativeLanguageContext.Scope("english","hud"),text,out var hit));
        Assert.Equal(value,hit.Text);
        Assert.False(cache.TryGet("auto","zh-CN","ui",RenPyNativeLanguageContext.Scope("french",""),text,out _));
        Assert.False(cache.TryGet("en","zh-CN","ui",Scope,text,out _));
        Assert.False(cache.TryGet("auto","zh-TW","ui",Scope,text,out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ButtonAliasesFollowCorrectionsWithoutCreatingAnIndependentUiKey(bool retired)
    {
        var button=Button("Take camera");
        var cache=Open();
        Seed(cache,"menu",button.Text,"拿相机");
        await cache.SavePendingAsync(default);
        Assert.False(cache.TryGet("auto","zh-CN","ui",Scope,button.Text,out _));
        var c=Create(cache);
        try
        {
            c.AttachChapters([button],_root,GameEngineKind.RenPy);
            await cache.SavePendingAsync(default);
            Check(cache,button.Text,"拿相机");
            var view=c.TranslationDetails;
            var line=Assert.Single(view.ReadLines(TranslationLineGroup.Interface).Items);
            if (retired) await c.DisposeAsync();
            await view.SaveCorrectionAsync(TranslationLineGroup.Interface,0,line,"拿起相机",default);
            if (!retired) Check(cache,button.Text,"拿起相机");
            var reopened=Open();
            Check(reopened,button.Text,"拿起相机");
            using var doc=JsonDocument.Parse(File.ReadAllBytes(reopened.Path));
            var keys=doc.RootElement.GetProperty("interfaceMenus");
            Assert.Equal(TranslationCache.Key("auto","zh-CN","menu",Scope,button.Text),
                Assert.Single(keys.EnumerateArray()).GetString());
            Assert.False(doc.RootElement.GetProperty("entries").TryGetProperty(
                TranslationCache.Key("auto","zh-CN","ui",Scope,button.Text),out _));
        }
        finally { if (!retired) await c.DisposeAsync(); }
    }

    [Fact]
    public async Task OnlyConfirmedButtonsParticipateAndExplicitUiOverridesThem()
    {
        var choice=Button("Stay here") with {StoryChapter=3,ChoiceMenu=5};
        var screenChoice=Button("Leave") with {Context="screen-choice:ask"};
        var button=Button("Delete photo") with {Context="screen:camera",StoryChapter=0};
        var unknown=Button("Maybe") with {Context="unknown"};
        var cache=Open();
        await using var c=Create(cache);
        c.AttachChapters([button,Button(choice.Text),choice,screenChoice,unknown],_root,GameEngineKind.RenPy);
        Seed(cache,"menu",button.Text,"删除照片");
        Check(cache,button.Text,"删除照片");
        Seed(cache,"ui",button.Text,"移除相片",TranslationResultQuality.Curated);
        Seed(cache,"menu",button.Text,"删掉照片");
        Check(cache,button.Text,"移除相片");
        foreach (var row in new[]{choice,screenChoice,unknown})
        {
            Seed(cache,"menu",row.Text,"选择");
            Assert.False(cache.TryGetEntry("auto","zh-CN","ui",Scope,row.Text,out _));
        }
        await cache.SavePendingAsync(default);
        Check(Open(),button.Text,"移除相片");
    }

    [Fact]
    public async Task AlreadyTranslatedButtonAndRenderedUiDoNotStartInferenceOrLeavePendingRows()
    {
        var button=Button("Grab the camera");
        CatalogEntry[] rows=[button,new("ui",button.Text,"runtime","game/screen.rpy","line:6")];
        var cache=Open();
        Seed(cache,"menu",button.Text,"拿起相机");
        int requests=0;
        await using var c=Create(cache);
        c.AttachChapters(rows,_root,GameEngineKind.RenPy,submitGroup:(_,_,_,_,_,_)=>
        {
            requests++;
            throw new InvalidOperationException("Unexpected model request");
        });
        await TranslationRuntime.PretranslateProjectAsync(rows,c,cache,Settings,null,default);
        Assert.Equal(0,requests);
        Assert.Equal(0,c.TranslationGroups.Interface.Pending);
        Assert.All(c.TranslationDetails.ReadLines(TranslationLineGroup.Interface).Items,
            x=>Assert.Equal("拿起相机",x.Translation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyMachineEchoesUseTheButtonWhilePreservingTheOriginalUiRecord(bool human)
    {
        var button=Button("Upload sync");
        var cache=Open();
        Seed(cache,"menu",button.Text,"上传同步");
        Seed(cache,"ui",button.Text,"Upload  sync",human ? TranslationResultQuality.Curated : TranslationResultQuality.MachineDraft);
        await using var c=Create(cache);
        c.AttachChapters([button],_root,GameEngineKind.RenPy);
        await cache.SavePendingAsync(default);
        Check(cache,button.Text,human ? "Upload  sync" : "上传同步");
        using var doc=JsonDocument.Parse(File.ReadAllBytes(cache.Path));
        var ui=TranslationCache.Key("auto","zh-CN","ui",Scope,button.Text);
        Assert.Equal("Upload  sync",doc.RootElement.GetProperty("entries").GetProperty(ui).GetString());
    }

    public void Dispose()
    {
        GameLibrary.IsolatedRoot.Value=_priorLibrary;
        Directory.Delete(_root,true);
    }
}
