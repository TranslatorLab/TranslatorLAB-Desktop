using System.Net;
using System.Text;
using System.Text.Json;
using TranslatorLab.Adapters;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class ApiChapterTests
{
    static readonly AppSettings Settings = new() { SourceLanguage = "en", TargetLanguage = "zh-CN" };

    private sealed class Stub(Func<string, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string LastInput { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            ++Calls;
            using var envelope = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var messages = envelope.RootElement.GetProperty("messages");
            LastInput = messages[1].GetProperty("content").GetString()!;
            return reply(LastInput);
        }
    }

    static HttpResponseMessage Answer(string text, string reason = "stop") => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = reason, message = new { content = text } } }
        }), Encoding.UTF8, "application/json")
    };

    static ApiTranslationProvider Api(HttpClient client, int limit = 10) =>
        new(new ChatAdapter("https://example.invalid/v1", "test", "", limit, client));

    [Fact]
    public async Task OneChapterOneRequestIncludingLongRepeatedRowsAndGlossary()
    {
        var stub=new Stub(input=>{
            using var json=JsonDocument.Parse(input);
            var rows=json.RootElement.GetProperty("lines");
            return Answer(JsonSerializer.Serialize(rows.EnumerateArray().Select(r=>
                new { id=r.GetProperty("id").GetInt32(),text="译"+r.GetProperty("text").GetString() })));
        });
        using var client=new HttpClient(stub);
        var api=Api(client,1);
        var lines=Enumerable.Repeat("Wait for [V001] and [V002]. "+new string('a',112),400).ToArray();
        var translated=await api.TranslateChapterAsync(lines,"Wait = 等待;",Settings,_=>{},default);
        Assert.Equal(1,stub.Calls);
        Assert.Equal(lines.Select(x=>"译"+x),translated);
        using var request=JsonDocument.Parse(stub.LastInput);
        Assert.Equal("Wait = 等待;",request.RootElement.GetProperty("terms").GetString());
        Assert.Equal(Enumerable.Range(1,400),request.RootElement.GetProperty("lines").EnumerateArray()
            .Select(r=>r.GetProperty("id").GetInt32()));
        var failure=await Assert.ThrowsAsync<TranslationProviderException>(()=>
            api.TranslateChapterAsync(lines,"",Settings,_=>{},default));
        Assert.Contains("request limit",failure.Message);
        Assert.Equal(1,stub.Calls);
    }

    [Fact]
    public async Task OrdinaryGroupsAreSeparatedByRoleAndDoNotLeakProtectedMetadata()
    {
        var requests=new List<string>();
        var stub=new Stub(input=>
        {
            requests.Add(input);
            return input switch
            {
                "Welcome" => Answer("欢迎"),
                "Open" => Answer("打开"),
                _ => Answer("""[{"id":1,"text":"再见"},{"id":2,"text":"回头见"}]""")
            };
        });
        using var client=new HttpClient(stub);
        var api=Api(client);
        Assert.True(api.MaximumBatchItems>1);
        var result=await api.TranslateAsync([
            new("x","dialogue","Bye","private-context"),
            new("y","dialogue","Bye","private-choice"),
            new("z","ui","__RPT_0000__Welcome",ProtectedPlaceholderPrefix:"__RPT_")],Settings,null,default);
        Assert.Equal(2,stub.Calls);
        Assert.Equal("Welcome",requests[0]);
        using var dialogue=JsonDocument.Parse(requests[1]);
        Assert.Equal("dialogue",dialogue.RootElement.GetProperty("kind").GetString());
        Assert.All(requests,request=>
        {
            Assert.DoesNotContain("private",request);
            Assert.DoesNotContain("__RPT_",request);
        });
        Assert.Equal("再见",result["x"]);
        Assert.Equal("回头见",result["y"]);
        Assert.Equal("__RPT_0000__欢迎",result["z"]);
        Assert.Equal("打开",(await api.TranslateAsync([new("u","ui","Open")],Settings,null,default))["u"]);
        Assert.Equal(3,stub.Calls);
        Assert.Equal("Open",stub.LastInput);
    }

    [Fact]
    public async Task EvenSingleNameMenuAndOtherBatchesCarryTheirOwnMeaning()
    {
        var batches=new List<(string Kind,string Source)>();
        var stub=new Stub(input=>
        {
            using var json=JsonDocument.Parse(input);
            var root=json.RootElement;
            var line=Assert.Single(root.GetProperty("lines").EnumerateArray());
            batches.Add((root.GetProperty("kind").GetString()!,line.GetProperty("text").GetString()!));
            return Answer("""[{"id":1,"text":"测试"}]""");
        });
        using var client=new HttpClient(stub);
        var result=await Api(client).TranslateAsync([
            new("s","script","A short note"),
            new("n","name","Alice"),
            new("m","menu","Go home")],Settings,null,default);
        Assert.Equal(3,result.Count);
        Assert.Equal(new[]{("menu","Go home"),("name","Alice"),("other","A short note")},batches);
    }

    [Theory]
    [InlineData("""[{"id":2,"text":"[V001]你好"},{"id":1,"text":"再见"}]""")]
    [InlineData("""[{"id":1,"text":"[V001]你好"},{"id":1,"text":"再见"}]""")]
    [InlineData("""[{"id":1,"text":"[V001]你好"}]""")]
    [InlineData("""[{"id":1,"text":"[V001]你好"},{"id":2,"text":"再见"},{"id":3,"text":"多余"}]""")]
    [InlineData("""[{"id":1,"text":"[V001]你好"},{"id":2,"text":"  "}]""")]
    [InlineData("""[{"id":1,"text":"你好"},{"id":2,"text":"[V001]再见"}]""")]
    [InlineData("""[{"id":1,"text":"[V001][V001]你好"},{"id":2,"text":"再见"}]""")]
    [InlineData("""[{"id":1,"text":"[v001]你好"},{"id":2,"text":"再见"}]""")]
    [InlineData("""[{"id":1,"id":1,"text":"[V001]你好"},{"id":2,"text":"再见"}]""")]
    [InlineData("""[{"id":"1","text":"[V001]你好"},{"id":2,"text":"再见"}]""")]
    [InlineData("""[{"id":1,"text":"[V001]你好\n再见"},{"id":2,"text":"再见"}]""")]
    [InlineData("partial")]
    public async Task InvalidChapterNeverSplitsOrPublishesPartialResults(string response)
    {
        var stub=new Stub(_=>Answer(response));
        using var client=new HttpClient(stub);
        var progress=new List<int>();
        var failure=await Assert.ThrowsAsync<TranslationProviderException>(()=>Api(client).TranslateChapterAsync(
            ["Hello [V001]", "Bye"],"",Settings,progress.Add,default));
        Assert.False(failure.IsCapacityError);
        Assert.False(failure.IsTransient);
        Assert.Empty(progress);
        Assert.Equal(1,stub.Calls);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(413)]
    [InlineData(200)]
    public async Task ProviderLimitsAreExplicitAndDoNotEchoServerDetails(int status)
    {
        var stub=new Stub(_=>status==200?Answer("partial","length"):
            new HttpResponseMessage((HttpStatusCode)status){ Content=new StringContent("context_length_exceeded private-content") });
        using var client=new HttpClient(stub);
        var failure=await Assert.ThrowsAsync<TranslationProviderException>(()=>Api(client)
            .TranslateChapterAsync(["First","Second"],"",Settings,_=>{},default));
        Assert.Contains("limit",failure.Message);
        Assert.DoesNotContain("private-content",failure.Message);
        Assert.False(failure.IsCapacityError);
        Assert.Equal(1,stub.Calls);
    }

    [Fact]
    public async Task CancellationAndEmptyInputUseNoQuota()
    {
        var stub=new Stub(_=>Answer("打开"));
        using var client=new HttpClient(stub);
        var api=Api(client,1);
        Assert.Empty(await api.TranslateChapterAsync([],"",Settings,_=>{},default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>api.TranslateChapterAsync(
            ["First","Second"],"",Settings,_=>{},new CancellationToken(true)));
        Assert.Equal(0,stub.Calls);
        Assert.Equal("打开",Assert.Single(await api.TranslateChapterAsync(["Open"],"",Settings,_=>{},default)));
        Assert.Equal(1,stub.Calls);
    }
}
