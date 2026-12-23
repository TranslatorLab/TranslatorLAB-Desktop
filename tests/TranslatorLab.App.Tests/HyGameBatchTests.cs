using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class HyGameBatchTests
{
    [Fact]
    public async Task InvalidChaptersStopBeforeWorkerStartup()
    {
        await using var provider=new OfflineTranslationProvider(Path.Combine(Path.GetTempPath(),"does-not-exist"));
        foreach (var texts in new string[][] { Enumerable.Repeat("x",100000).ToArray(),
                    [new string('x',256*1024)], ["a\0b"], ["a\u2028b"] })
        {
            var error=await Assert.ThrowsAsync<TranslationProviderException>(()=>
                provider.TranslateChapterAsync(texts,"",new(),_=>{},default));
            Assert.Contains(texts.Length>99999 || texts[0].Length>10000 ? "超出" : "控制符",error.Message);
            Assert.DoesNotContain("缩小批次",error.Message);
        }
    }

    [Theory]
    [InlineData("CHAPTER_ALIGNMENT",true)]
    [InlineData("CHAPTER_LIMIT",true)]
    [InlineData("INVALID_OUTPUT",true)]
    [InlineData("INFERENCE_FAILED",false)]
    public async Task OnlyFullyDrainedContentRejectionsCanReuseTheModel(string error,bool expected)
    {
        var terminal=false;
        Task<JsonDocument> Read()=>Task.FromResult(JsonSerializer.SerializeToDocument(new {id="b1",error}));
        await Assert.ThrowsAsync<TranslationProviderException>(()=>OfflineWorkerClient.ReadTranslationsAsync(
            "b1",3,Read,null,default,terminalRejection:()=>terminal=true));
        Assert.Equal(expected,terminal);
        terminal=false;
        await Assert.ThrowsAsync<TranslationProviderException>(()=>OfflineWorkerClient.ReadTranslationsAsync(
            "wrong-id",3,Read,null,default,terminalRejection:()=>terminal=true));
        Assert.False(terminal);
    }

    [Fact]
    public void NumberedUiBatchIsTerminalAndDistinctFromStandaloneUsage()
    {
        string[] texts=["Start", "Load", "Help"];
        var contexts=texts.Select(_=>new GameTranslationContext(Kind:"ui")).ToArray();
        var wire=JsonSerializer.SerializeToElement(OfflineWorkerClient.CreateGameBatchRequest("test",texts,new(),contexts));
        Assert.Equal("game-batch-v1",wire.GetProperty("prompt_profile").GetString());
        Assert.False(wire.GetProperty("stream").GetBoolean());
        Assert.Equal(texts,wire.GetProperty("texts").EnumerateArray().Select(t=>t.GetString()));
        Assert.Equal(3,wire.GetProperty("contexts").GetArrayLength());
        Assert.Throws<TranslationProviderException>(()=>OfflineWorkerClient.CreateGameBatchRequest("test",texts,new(),null));
        Assert.Throws<TranslationProviderException>(()=>OfflineWorkerClient.CreateGameBatchRequest("test",texts,new(),contexts[..2]));
        var legacy=JsonSerializer.SerializeToElement(OfflineWorkerClient.CreateRequest("test",texts,new(),contexts));
        Assert.Equal("game-context-v2",legacy.GetProperty("prompt_profile").GetString());
    }

    [Fact]
    public void CompleteBatchRequiredBeforeRestoringMarkersAndBreaks()
    {
        var protectedLine=RenPyTextProtector.Protect("Ask [who] to wait.",renPySyntax:true);
        var whole=OfflineVariableSentence.Create("menu",protectedLine)!;
        var plan=OfflineTextPlan.Create([new("a","ui","Gate I.\nHelp"),new("b","menu",whole.Text)],useGamePrompt:true);
        var labels=plan.Texts.Select(t=>LocationCodes.Create(t,"en")).ToArray();
        Assert.Equal("Gate QX71.",labels[0]!.Masked);
        var sentences=new Dictionary<string,OfflineVariableSentence>{{"b",whole}};
        IReadOnlyDictionary<string,string> Restore(params string[] parts)=>
            OfflineTranslationProvider.RestoreGameBatch(plan,parts,labels,sentences);
        var ok=Restore("QX71号门","帮助","让ZXVA等一会儿。");
        Assert.Equal("I号门\n帮助",ok["a"]);
        Assert.Equal("让[who]等一会儿。",RenPyTextProtector.Restore(ok["b"],protectedLine));
        Assert.Throws<TranslationProviderException>(()=>Restore("门","帮助","让ZXVA等一会儿。"));
        Assert.Throws<TranslationProviderException>(()=>Restore("QX71号门","帮助","等一会儿。"));
        Assert.Throws<TranslationProviderException>(()=>Restore("QX71号门","帮\n助","让ZXVA等一会儿。"));
        Assert.Throws<TranslationProviderException>(()=>Restore("QX71号门","帮助"));
    }
}
