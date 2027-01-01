using System.Net;
using System.Text;
using TranslatorLab.Adapters;
using Xunit;

namespace TranslatorLab.App.Tests;

public sealed class ProviderBalanceTests
{
    private const string Fake = "fake-only-local-test";
    private sealed class Mock(Func<HttpRequestMessage,HttpResponseMessage> response) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            Requests++;
            return Task.FromResult(response(request));
        }
    }
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        { Content = new StringContent(json,Encoding.UTF8,"application/json") };

    [Fact]
    public async Task MoneyHasNoPercentageAndUnsupportedServicesHaveNoAllowance()
    {
        var mock=new Mock(_=>Json("""{"balance_infos":[{"currency":"USD","total_balance":"0"},{"currency":"CNY","total_balance":"55.67"}]}"""));
        using var client=new HttpClient(mock);
        var quota=await ProviderBalance.ReadAllowanceAsync("deepseek",Fake,default,client);
        Assert.NotNull(quota);
        Assert.Equal("USD 0.00 · CNY 55.67",quota.Text);
        Assert.Empty(quota.Windows);
        Assert.Null(await ProviderBalance.ReadAllowanceAsync("custom",Fake,default,client));
        Assert.Equal(1,mock.Requests);
    }

    [Fact]
    public void OfficialLinksOnly()
    {
        foreach(var (id,expected) in new Dictionary<string,string>
        {
            ["codex"]="chatgpt.com", ["openai"]="platform.openai.com", ["grok"]="console.x.ai",
            ["ark"]="ark.volcengine.com", ["claude"]="platform.claude.com",
            ["gemini"]="aistudio.google.com", ["deepseek"]="platform.deepseek.com"
        })
        {
            var uri=new Uri(ProviderBalance.Dashboard(id)!);
            Assert.Equal(expected,uri.Host);
            Assert.Equal("https",uri.Scheme);
            Assert.Equal(443,uri.Port);
            Assert.Empty(uri.UserInfo+uri.Query+uri.Fragment);
        }
        Assert.Null(ProviderBalance.Dashboard("custom"));
        Assert.Null(ProviderBalance.Dashboard("https://example.invalid"));
    }

    [Fact]
    public async Task DoesNotContactOtherProvidersOrProcessMalformedCredentials()
    {
        var mock=new Mock(_=>throw new InvalidOperationException());
        using var client=new HttpClient(mock);
        foreach(string id in new[]{"codex","openai","grok","ark","claude","gemini","custom","deepseek.evil",""})
            Assert.Null(await ProviderBalance.ReadAsync(id,Fake,default,client));
        foreach(string key in new[]{""," ","a b","abc\r\nX-Fake: unsafe","中文",new string('a',4097)})
            Assert.Null(await ProviderBalance.ReadAsync("deepseek",key,default,client));
        Assert.Equal(0,mock.Requests);
    }

    [Fact]
    public async Task ReadsOnlyTotalsWithoutAddingGrantsTwice()
    {
        var correct=false;
        var mock=new Mock(r=>
        {
            correct=r.Method==HttpMethod.Get && r.RequestUri?.AbsoluteUri=="https://api.deepseek.com/user/balance"
                && r.Headers.Authorization?.Scheme=="Bearer" && r.Headers.Authorization.Parameter==Fake && r.Content==null;
            return Json("""{"is_available":true,"balance_infos":[{"currency":"USD","total_balance":"1.23","granted_balance":"1.00"},{"currency":"CNY","total_balance":"3.4500","topped_up_balance":"2.00"}]}""");
        });
        using var client=new HttpClient(mock);
        Assert.Equal("USD 1.23 · CNY 3.45",await ProviderBalance.ReadAsync("deepseek",Fake,default,client));
        Assert.True(correct);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
        Assert.Equal(1,mock.Requests);
    }

    [Fact]
    public async Task ZeroAndSubcentAmountsAreDistinctFromUnavailable()
    {
        using var client=new HttpClient(new Mock(_=>Json("""{"is_available":false,"balance_infos":[{"currency":"CNY","total_balance":"0"},{"currency":"USD","total_balance":"0.0012"}]}""")));
        Assert.Equal("CNY 0.00 · USD 0.0012",await ProviderBalance.ReadAsync("deepseek",Fake,default,client));
    }

    [Fact]
    public async Task RefusesRedirectsErrorBodiesAndUnexpectedAmounts()
    {
        foreach(var body in new[]{"not json "+Fake,new string('a',17000),"{}","[]","{\"balance_infos\":[]}",
            """{"balance_infos":[{"currency":"BAD","total_balance":"1"}]}""",
            """{"balance_infos":[{"currency":"USD","total_balance":"unexpected response"}]}""",
            """{"balance_infos":[{"currency":"USD","total_balance":"1.23"},{"currency":"USD","total_balance":"4.56"}]}""",
            """{"balance_infos":[{"currency":"USD","granted_balance":"1.23"}]}"""})
        {
            using var client=new HttpClient(new Mock(_=>Json(body)));
            Assert.Null(await ProviderBalance.ReadAsync("deepseek",Fake,default,client));
        }
        foreach(var status in new[]{HttpStatusCode.Redirect,HttpStatusCode.Unauthorized,HttpStatusCode.InternalServerError})
        {
            var mock=new Mock(_=>new HttpResponseMessage(status)
                {Content=new StringContent(Fake),Headers={Location=new Uri("https://example.invalid/")}});
            using var client=new HttpClient(mock);
            Assert.Null(await ProviderBalance.ReadAsync("deepseek",Fake,default,client));
            Assert.Equal(1,mock.Requests);
        }
    }

    [Fact]
    public async Task SanitizesNetworkFailuresAndHonorsCallerCancellation()
    {
        var mock=new Mock(_=>throw new HttpRequestException(Fake));
        using var client=new HttpClient(mock);
        Assert.Null(await ProviderBalance.ReadAsync("deepseek",Fake,default,client));
        using var cts=new CancellationTokenSource();
        cts.Cancel();
        var cancellation=await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>
            ProviderBalance.ReadAsync("deepseek",Fake,cts.Token,client));
        Assert.DoesNotContain(Fake,cancellation.ToString());
        Assert.Equal(1,mock.Requests);
    }

    [Fact]
    public void RejectsLocalPrivateAndSpecialAddresses()
    {
        foreach(string address in new[]{"127.0.0.1","0.0.0.0","10.0.0.1","100.64.0.1","169.254.169.254","172.16.0.1",
            "192.168.0.1","198.18.1.1","224.0.0.1","::1","::ffff:127.0.0.1","fe80::1","fc00::1","2001:db8::1","2002:0a00::1"})
            Assert.False(ProviderBalance.PublicAddress(IPAddress.Parse(address)));
        Assert.True(ProviderBalance.PublicAddress(IPAddress.Parse("8.8.8.8")));
        Assert.True(ProviderBalance.PublicAddress(IPAddress.Parse("2606:4700:4700::1111")));
    }
}
