using System.Net;
using System.Text.Json;
using TranslatorLab.Adapters;

namespace TranslatorLab.App.Tests;

public sealed class ServiceOptionsTests
{
    private sealed class Fake : HttpMessageHandler
    {
        internal int Calls;
        internal JsonElement Body;
        internal string? Key;
        internal string? Version;
        internal string Response = """[{"id":1,"text":"门开了。"}]""";
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal string Finish="stop";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Calls++;
            Body=JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
            bool native=request.RequestUri!.AbsolutePath=="/v1/messages";
            if(native)
            {
                Key=request.Headers.GetValues("x-api-key").Single();
                Version=request.Headers.GetValues("anthropic-version").Single();
                Assert.Null(request.Headers.Authorization);
            }
            else Key=request.Headers.Authorization?.Parameter;
            var data=native ? JsonSerializer.Serialize(new {stop_reason=Finish=="stop"?"end_turn":Finish,
                content=new[]{new{type="thinking",text="must not be displayed"},new{type="text",text=Response}}})
                : JsonSerializer.Serialize(new {choices=new[]{new{finish_reason=Finish,message=new {content=Response}}}});
            return new(Status){Content=new StringContent(data)};
        }
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("claude")]
    [InlineData("ark")]
    [InlineData("gemini")]
    [InlineData("grok")]
    [InlineData("deepseek")]
    public async Task PresetsTestActualBatchFormatWithOneDebit(string id)
    {
        var service=OnlineServices.All.Single(x=>x.Id==id);
        var model=service.DefaultModel;
        var handler=new Fake();
        using var client=new HttpClient(handler);
        var options=new ServiceOptions(id,model,"medium",false);
        var adapter=new ChatAdapter(service.BaseUrl,model,"fixture-key",20,client,options);
        var project=new GameProject { Id="demo",ExecutablePath="Example.exe" };
        Assert.Equal("门开了。",await new ApiTranslationProvider(adapter).ProbeAsync(default));
        var connected=new ProjectConnection(project,id,id,model,20,adapter);
        Assert.Equal(19,connected.Remaining);
        Assert.Equal(1,handler.Calls);
        Assert.Equal("fixture-key",handler.Key);
        var body=handler.Body;
        Assert.False(body.TryGetProperty("service_tier",out _));
        Assert.Contains("The door is open.",body.GetRawText());
        if(id=="claude")
        {
            Assert.Equal("/v1/messages",adapter.Endpoint.AbsolutePath);
            Assert.Equal("2023-06-01",handler.Version);
            Assert.Equal("medium",body.GetProperty("output_config").GetProperty("effort").GetString());
            Assert.False(body.TryGetProperty("thinking",out _));
            Assert.False(body.TryGetProperty("reasoning_effort",out _));
        }
        else Assert.Equal("medium",body.GetProperty("reasoning_effort").GetString());
        if(id is "ark" or "deepseek")Assert.Equal("enabled",body.GetProperty("thinking").GetProperty("type").GetString());
    }

    [Fact]
    public void PriorityAndEffortHaveClosedPresetsAndNoSilentFallback()
    {
        foreach(var s in OnlineServices.All)
        {
            var model=s.DefaultModel;
            Assert.Contains("medium",ServiceOptions.Levels(s.Id,model));
            var fast=new ServiceOptions(s.Id,model,"medium",true);
            if(s.Id is "grok" or "gemini")
            {
                fast.Validate(s.BaseUrl,model);
                var body=new Dictionary<string,object>();
                fast.Apply(body);
                Assert.Equal("priority",body["service_tier"]);
            }
            else Assert.Throws<ArgumentException>(()=>fast.Validate(s.BaseUrl,model));
            Assert.Throws<ArgumentException>(()=>fast.Validate("https://example.invalid",model));
            Assert.Throws<ArgumentException>(()=>(fast with {Effort="forged",Fast=false}).Validate(s.BaseUrl,model));
            if(s.Id is "ark" or "deepseek")
            {
                var off=new ServiceOptions(s.Id,model,"none",false);
                var body=new Dictionary<string,object>();
                off.Apply(body);
                Assert.False(body.ContainsKey("reasoning_effort"));
                Assert.Contains("disabled",JsonSerializer.Serialize(body));
            }
        }
        var custom=new ServiceOptions("custom","my-model","default",false);
        var data=new Dictionary<string,object>();
        custom.Apply(data);
        Assert.Empty(data);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("The door is open.")]
    [InlineData("""[{"id":1,"text":"The door is open."}]""")]
    [InlineData("""[{"id":2,"text":"门开了。"}]""")]
    public async Task ProbeRefusesPartialOrInvalidReply(string reply)
    {
        using var client=new HttpClient(new Fake{Response=reply});
        var adapter=new ChatAdapter("https://example.invalid","fixture","",2,client);
        await Assert.ThrowsAnyAsync<Exception>(()=>new ApiTranslationProvider(adapter).ProbeAsync(default));
        Assert.Equal(1,adapter.RemainingRequests);
    }

    [Fact]
    public async Task FailureIsClassifiedForTheAffectedSessionOnly()
    {
        var handler=new Fake{Status=HttpStatusCode.Unauthorized};
        using var client=new HttpClient(handler);
        var adapter=new ChatAdapter("https://example.invalid","fixture","",2,client);
        var other=new ChatAdapter("https://example.invalid","fixture","",2,client);
        var provider=new ApiTranslationProvider(adapter);
        var settings=new AppSettings { SourceLanguage="en",TargetLanguage="zh-CN" };
        var error=await Assert.ThrowsAsync<TranslationProviderException>(()=>
            provider.TranslateChapterAsync(["One","Two"],"",settings,_=>{},default));
        Assert.DoesNotContain(handler.Response,error.Message);
        Assert.Equal(ServiceFailure.Login,ServiceFailureInfo.For(adapter));
        Assert.Null(ServiceFailureInfo.For(other));
        Assert.Equal(ServiceFailure.Budget,ServiceFailureInfo.Classify(new Exception("API Codex request limit reached.")));
        Assert.Equal(ServiceFailure.Rate,ServiceFailureInfo.Classify(new Exception("API HTTP 429")));
        Assert.Equal(ServiceFailure.Reply,ServiceFailureInfo.Classify(new InvalidDataException("API Codex incomplete turn.")));
        Assert.Equal(ServiceFailure.Batch,ServiceFailureInfo.Classify(new InvalidDataException("API wrong line count.")));
        handler.Status=HttpStatusCode.OK;
        handler.Response="""[{"id":1,"text":"一"},{"id":2,"text":"二"}]""";
        await provider.TranslateChapterAsync(["One","Two"],"",settings,_=>{},default);
        Assert.Null(ServiceFailureInfo.For(adapter));
        Assert.Equal(0,adapter.RemainingRequests);
    }
}
