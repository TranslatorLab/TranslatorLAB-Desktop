using System.Text.Json;
using TranslatorLab.Adapters;
using Xunit;

namespace TranslatorLab.App.Tests;

public sealed class CodexLimitsTests
{
    private const string Hello = "{\"id\":1,\"result\":{}}\n";
    private static Task<string?> Read(string response) => CodexLimits.ExchangeAsync(
        new StringReader(Hello+response),new StringWriter(),default);

    [Fact]
    public async Task ProgressUsesExactValuesBeforeRoundingTheDisplayText()
    {
        const string reply = """{"id":2,"result":{"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":10.1234,"windowDurationMins":300},"secondary":{"usedPercent":45,"windowDurationMins":10080}}}}}""";
        var quota=await CodexLimits.ExchangeAllowanceAsync(new StringReader(Hello+reply),new StringWriter(),default);
        Assert.NotNull(quota);
        Assert.Equal("5h · 89.88% / 7d · 55%",quota.Text);
        Assert.Equal(await Read(reply),quota.Text);
        Assert.Collection(quota.Windows,
            first=>Assert.Equal(new AllowanceWindow("5h",89.8766),first),
            second=>Assert.Equal(new AllowanceWindow("7d",55),second));
    }

    [Fact]
    public async Task ProgressDistinguishesAnEmptyWindowFromUnavailableInformation()
    {
        const string reply = """{"id":2,"result":{"rateLimits":{"primary":{"usedPercent":100,"windowDurationMins":15},"secondary":{"usedPercent":0,"windowDurationMins":60}}}}""";
        var quota=await CodexLimits.ExchangeAllowanceAsync(new StringReader(Hello+reply),new StringWriter(),default);
        Assert.NotNull(quota);
        Assert.Equal(new AllowanceWindow("15m",0),quota.Windows[0]);
        Assert.Equal(new AllowanceWindow("1h",100),quota.Windows[1]);
        const string missing = """{"id":2,"result":{"rateLimits":{"primary":{"usedPercent":102,"windowDurationMins":15},"secondary":null}}}""";
        Assert.Null(await CodexLimits.ExchangeAllowanceAsync(new StringReader(Hello+missing),new StringWriter(),default));
    }

    [Fact]
    public async Task UsesOnlyInitializationAndReadAndPrefersCodexBucket()
    {
        const string notice = """{"method":"account/rateLimits/updated","params":{}}""";
        const string result = """{"id":2,"result":{"rateLimits":{"limitId":"other","primary":{"usedPercent":100,"windowDurationMins":5}},"rateLimitsByLimitId":{"codex":{"limitId":"codex","primary":{"usedPercent":10,"windowDurationMins":300},"secondary":{"usedPercent":45,"windowDurationMins":10080}}},"privateData":"never print this"}}""";
        var input=new StringReader(Hello+notice+"\n"+result);
        var output=new StringWriter();
        Assert.Equal("5h · 90% / 7d · 55%",await CodexLimits.ExchangeAsync(input,output,default));
        var methods=output.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Select(s=>JsonDocument.Parse(s).RootElement.GetProperty("method").GetString()).ToArray();
        Assert.Equal(new[]{"initialize","initialized","account/rateLimits/read"},methods);
        Assert.DoesNotContain("never print this",output.ToString());
    }

    [Fact]
    public async Task UsesReportedDurationInsteadOfAssumingFixedLimits()
    {
        Assert.Equal("7d · 0%",await Read("""{"id":2,"result":{"rateLimits":{"primary":{"windowDurationMins":10080,"usedPercent":100},"secondary":null}}}"""));
        Assert.Equal("15m · 98.25%",await Read("""{"id":2,"result":{"rateLimits":{"primary":null,"secondary":{"windowDurationMins":15,"usedPercent":1.75}}}}"""));
        Assert.Equal("1h · 100%",await Read("""{"id":2,"result":{"rateLimits":{"primary":{"windowDurationMins":60,"usedPercent":0}}}}"""));
    }

    [Fact]
    public async Task RejectsWrongIdWrongBucketMalformedOrMissingLimits()
    {
        foreach(string reply in new[]{"","bad json",new string('x',65537),
            """{"id":2,"error":{"message":"private login detail"}}""",
            """{"id":3,"result":{"rateLimits":{"primary":{"windowDurationMins":300,"usedPercent":7}}}}""",
            """{"id":2,"method":"item/tool/call","params":{}}""",
            """{"id":2,"result":{"rateLimits":{"limitId":"other","primary":{"windowDurationMins":300,"usedPercent":10}}}}""",
            """{"id":2,"result":{"rateLimits":{"primary":{"windowDurationMins":null,"usedPercent":3}}}}""",
            """{"id":2,"result":{"rateLimits":{"primary":{"windowDurationMins":0,"usedPercent":3}}}}""",
            """{"id":2,"result":{"rateLimits":{"primary":{"windowDurationMins":300,"usedPercent":-1}}}}""",
            """{"id":2,"result":{"rateLimits":{"primary":{"windowDurationMins":300,"usedPercent":110}}}}""",
            """{"id":2,"result":{"rateLimits":{"primary":{"windowDurationMins":300,"usedPercent":"50"}}}}"""})
            Assert.Null(await Read(reply));
    }

    [Fact]
    public async Task NoReadBeforeHandshakeNoExecutableFallbackAndCallerCancellation()
    {
        var writer=new StringWriter();
        Assert.Null(await CodexLimits.ExchangeAsync(new StringReader("""{"id":1,"error":{"message":"stop"}}"""),writer,default));
        Assert.DoesNotContain("rateLimits",writer.ToString());
        Assert.Null(await CodexLimits.ReadAsync("codex.exe",default));
        Assert.Null(await CodexLimits.ReadAsync(@"\\example.invalid\share\codex.exe",default));
        Assert.Null(await CodexLimits.ReadAsync(Path.Combine(Environment.SystemDirectory,"where.exe"),default));
        using var stop=new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>CodexLimits.ReadAsync("codex.exe",stop.Token));
    }

    [Fact]
    public void ChildIsNonInteractiveAndDoesNotInheritApiOverrides()
    {
        var info=CodexLimits.StartInfo("codex.exe",Path.GetTempPath());
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow && info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError);
        Assert.Equal(Environment.SystemDirectory,info.Environment["PATH"]);
        Assert.DoesNotContain("OPENAI_API_KEY",info.Environment.Keys);
        Assert.DoesNotContain("CODEX_API_KEY",info.Environment.Keys);
        Assert.DoesNotContain("OPENAI_BASE_URL",info.Environment.Keys);
        Assert.DoesNotContain("HTTPS_PROXY",info.Environment.Keys);
        Assert.Contains("stdio://",info.ArgumentList);
        Assert.Contains("app-server",info.ArgumentList);
        Assert.DoesNotContain("login",info.ArgumentList);
        Assert.DoesNotContain("exec",info.ArgumentList);
    }
}
