using System.Net;
using System.Text.Json;
using TranslatorLab.Adapters;

namespace TranslatorLab.App.Tests;

public sealed class ProjectConnectionTests
{
    private readonly GameProject project = new() { Id="one", ExecutablePath="ProjectA.exe" };

    [Fact]
    public void NeverExtendsAuthorizationToOtherProjectsOrBulkOfflineCommands()
    {
        var connection=new ProjectConnection(project,"custom","Custom","test",1,
            new ChatAdapter("https://example.invalid/v1","test","",1));
        var other=project with { Id="two",ExecutablePath="ProjectB.exe" };
        Assert.True(connection.Matches(project with { ExecutablePath="projecta.exe" }));
        Assert.False(connection.Matches(project with { Id="two" }));
        Assert.False(connection.Matches(project with { ExecutablePath="ProjectB.exe" }));
        Assert.Throws<InvalidOperationException>(()=>connection.AdapterFor(other));
        Assert.Null(ProjectConnection.ForQueue(null,true,[project]));
        Assert.Null(ProjectConnection.ForQueue(connection,false,[project]));
        Assert.Null(ProjectConnection.ForQueue(connection,true,[project,other]));
        Assert.Null(ProjectConnection.ForQueue(connection,true,[other]));
        Assert.Same(connection,ProjectConnection.ForQueue(connection,true,[project]));
    }

    [Fact]
    public async Task AllPresetsUseTheSameBoundedSessionAcrossRetriesAndLaunch()
    {
        foreach(var service in OnlineServices.All)
        {
            var handler=new MockChat(service);
            using var http=new HttpClient(handler);
            var connection=new ProjectConnection(project,service.Id,service.Name,service.DefaultModel,1,
                new ChatAdapter(service.BaseUrl,service.DefaultModel,"fake-key-for-test",1,http));
            var adapter=ProjectConnection.ForQueue(connection,true,[project])!.AdapterFor(project);
            var settings=new AppSettings { SessionAdapter=adapter };
            TranslationRuntime.ValidateTranslationProviderPreflight(settings);
            Assert.False(LocalTranslationScheduling.IsLocal(settings));
            Assert.DoesNotContain("fake-key",JsonSerializer.Serialize(settings));
            Assert.DoesNotContain(service.BaseUrl,JsonSerializer.Serialize(settings));
            Assert.DoesNotContain(service.DefaultModel,JsonSerializer.Serialize(settings));
            Assert.Equal("开始游戏",await adapter.TranslateAsync("Start game","en","zh-CN",default));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>
                connection.AdapterFor(project).TranslateAsync("Again","en","zh-CN",default));
            Assert.Equal(1,handler.Count);
            settings.SessionAdapter=null;
            Assert.True(LocalTranslationScheduling.IsLocal(settings));
        }
    }

    private sealed class MockChat(OnlineService service) : HttpMessageHandler
    {
        public int Count;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Count++;
            Assert.Equal(service.BaseUrl+"/chat/completions",request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer fake-key-for-test",request.Headers.Authorization?.ToString());
            var raw=await request.Content!.ReadAsStringAsync(token);
            Assert.DoesNotContain("fake-key",raw);
            Assert.DoesNotContain("ProjectA",raw);
            using var content=JsonDocument.Parse(raw);
            Assert.Equal(service.DefaultModel,content.RootElement.GetProperty("model").GetString());
            Assert.Equal("Start game",content.RootElement.GetProperty("messages")[1].GetProperty("content").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content=new StringContent("""{"choices":[{"message":{"content":"开始游戏"},"finish_reason":"stop"}]}""")
            };
        }
    }
}
