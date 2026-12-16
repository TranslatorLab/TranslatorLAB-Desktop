using System.Net;
using System.Net.Http;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public class GitHubFeedTests
{
    static readonly Uri Repo=GitHubFeed.Parse("https://github.com/example/lab");
    sealed class Fake(params string[] redirects):HttpMessageHandler
    {
        public readonly List<Uri> Requests=new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Requests.Add(request.RequestUri!);
            if(Requests.Count>redirects.Length) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            var redirect=new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location=new Uri(redirects[Requests.Count-1],UriKind.RelativeOrAbsolute);
            return Task.FromResult(redirect);
        }
    }

    [Theory]
    [InlineData("https://example.org/lab/")]
    [InlineData("http://localhost/test/repo")]
    [InlineData("https://github.com/user/..")]
    [InlineData("https://github.com/user/repo?token=x")]
    [InlineData("https://github.com/user/repo/releases")]
    public void RejectsOtherFeeds(string input)=>Assert.Throws<InvalidDataException>(()=>GitHubFeed.Parse(input));

    [Fact]
    public async Task FollowsLatestThenPinsPatchToSignedVersion()
    {
        var fake=new Fake("/example/lab/releases/download/v2.0.1/bulletin.json","https://release-assets.githubusercontent.com/path?sig=test");
        using var http=new HttpClient(fake);
        using var response=await GitHubFeed.GetAsync(http,Repo,"bulletin.json",null,default);
        Assert.Equal(3,fake.Requests.Count);
        Assert.Equal("/example/lab/releases/latest/download/bulletin.json",fake.Requests[0].AbsolutePath);
        Assert.Equal("/example/lab/releases/download/v2.0.1/1.0.1.json",GitHubFeed.Asset(Repo,"1.0.1.json","2.0.1").AbsolutePath);
        var file=new string('a',64)+".delta";
        Assert.Equal("/example/lab/releases/download/v2.0.1/"+file,GitHubFeed.Asset(Repo,file,"2.0.1").AbsolutePath);
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/path")]
    [InlineData("https://release-assets.githubusercontent.com.evil.com/path")]
    [InlineData("https://github.com/example/else/releases/download/v2.0.1/bulletin.json")]
    [InlineData("https://objects.githubusercontent.com:8443/test")]
    [InlineData("https://token@objects.githubusercontent.com/test")]
    public async Task StopsBeforeUnsafeRedirect(string location)
    {
        var fake=new Fake(location);
        using var http=new HttpClient(fake);
        await Assert.ThrowsAsync<InvalidDataException>(()=>GitHubFeed.GetAsync(http,Repo,"bulletin.json",null,default));
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task StopsRedirectLoop()
    {
        var fake=new Fake(Enumerable.Repeat("https://objects.githubusercontent.com/loop",9).ToArray());
        using var http=new HttpClient(fake);
        await Assert.ThrowsAsync<InvalidDataException>(()=>GitHubFeed.GetAsync(http,Repo,"bulletin.json",null,default));
        Assert.Equal(5,fake.Requests.Count);
    }
}
