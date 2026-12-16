using EnCn.LiveTranslator.App;
namespace EnCn.LiveTranslator.App.Tests;
public sealed class TargetScriptRegressionTests
{
    [Fact]
    public async Task WrongScriptWorkerTerminalRemainsAContentFailure()
    {
        var error=await Assert.ThrowsAsync<TranslationProviderException>(()=>OfflineWorkerClient.ReadTranslationsAsync("q",1,
            ()=>Task.FromResult(System.Text.Json.JsonDocument.Parse("{\"id\":\"q\",\"error\":\"TARGET_LANGUAGE\"}")),null,CancellationToken.None));
        Assert.Equal("OFFLINE_TARGET_LANGUAGE",error.ErrorCode);
        Assert.False(error.IsTransient);
    }
    [Theory]
    [InlineData("谢谢","tl",false)][InlineData("客户要一套枪管。","uk",false)][InlineData("こんにちは","de",false)]
    [InlineData("你好","ko",false)][InlineData("Привет","zh-CN",false)][InlineData("はい","ja",true)]
    [InlineData("無料","ja",true)][InlineData("HP 20","ko",true)][InlineData("12%","fr",true)]
    [InlineData("Привет","ru",true)][InlineData("Chào bạn","vi",true)]
    public void RejectsOnlyObviousTargetScriptMismatch(string value,string target,bool expected)
        =>Assert.Equal(expected,TranslationTargetScript.IsPlausible(value,target));
    [Fact] public void NamesMayPreserveOriginalWriting()=>Assert.True(TranslationTargetScript.IsPlausible("田中","en",true));
}
