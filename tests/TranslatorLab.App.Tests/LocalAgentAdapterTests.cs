using System.Diagnostics;
using System.Text.Json;
using TranslatorLab.Adapters;
using TranslatorLab.App;
using Result = TranslatorLab.Adapters.LocalAgentAdapter.Result;

namespace TranslatorLab.App.Tests;

// Synthetic CLI only. Never run the installed CLI or load an account.
public sealed class LocalAgentAdapterTests
{
    private const string Exe = @"C:\Fixture\codex.exe";
    private static readonly Result Help = new(0, "--ignore-user-config --ephemeral", "");
    private static readonly Result Ready = new(0, "", "Logged in using ChatGPT\r\n");
    private static readonly Result Missing = new(1, "", "Not logged in\n");
    private static string Events(string answer, string kind = "agent_message") =>
        "{\"type\":\"thread.started\",\"thread_id\":\"synthetic\"}\n{\"type\":\"turn.started\"}\n" +
        JsonSerializer.Serialize(new { type = "item.completed", item = new { type = kind, text = answer } }) +
        "\n{\"type\":\"turn.completed\"}\n";

    [Fact]
    public void DiscoveryRejectsUnsignedImpostorAndUnrelatedMicrosoftBinary()
    {
        var folder = Directory.CreateTempSubdirectory("tl-cli-probe-");
        try
        {
            var fake = Path.Combine(folder.FullName, "codex.exe");
            File.WriteAllText(fake, "MZ unsigned fixture");
            Assert.Null(LocalAgentAdapter.FindOfficial([fake]));
            File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), fake, true);
            Assert.Null(LocalAgentAdapter.FindOfficial([fake]));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task NativeLoginIsOnlyStartedOnExplicitRequest(bool already, bool allowed)
    {
        var calls = new List<string>();
        Task<Result> Run(ProcessStartInfo p, string? text, CancellationToken token)
        {
            Assert.Null(text);
            var arg = p.ArgumentList.Last();
            calls.Add(arg);
            return Task.FromResult(arg switch
            {
                "--help" => Help,
                "status" => already || calls.Contains("login") ? Ready : Missing,
                "login" => new Result(0, "", "Login completed"),
                _ => throw new Exception()
            });
        }
        Assert.Equal(already || allowed, await LocalAgentAdapter.CheckLoginAsync(Exe, allowed, Run, default));
        Assert.Equal(allowed && !already ? new[] { "--help", "status", "login", "status" } :
            new[] { "--help", "status" }, calls);
    }

    [Fact]
    public async Task OldCliAndOtherBillingModeStopBeforeInput()
    {
        var old = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalAgentAdapter.CheckLoginAsync(Exe, true, (_, _, _) => Task.FromResult(new Result(0, "", "")), default));
        Assert.Contains("version unsupported", old.Message);
        var calls = 0;
        var adapter = new LocalAgentAdapter(Exe, 1, (info, text, _) =>
        {
            ++calls;
            Assert.Null(text);
            return Task.FromResult(new Result(0, "", "Logged in using an API key: synthetic-private"));
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.TranslateAsync("Hello", "en", "zh-CN", default));
        Assert.Contains("ChatGPT", error.Message);
        Assert.DoesNotContain("synthetic-private", error.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task OnePrivateProcessPerGroupNoSensitiveArgumentsAndHardRequestLimit()
    {
        var dirs = new HashSet<string>();
        int groups = 0;
        var adapter = new LocalAgentAdapter(Exe, 2, (info, text, token) =>
        {
            Assert.True(Directory.Exists(info.WorkingDirectory) && dirs.Add(info.WorkingDirectory));
            Assert.False(info.UseShellExecute);
            Assert.True(info.RedirectStandardInput && info.RedirectStandardOutput && info.RedirectStandardError);
            Assert.DoesNotContain("OPENAI_API_KEY", info.Environment.Keys);
            Assert.DoesNotContain("CODEX_API_KEY", info.Environment.Keys);
            Assert.DoesNotContain("OPENAI_BASE_URL", info.Environment.Keys);
            if (text is null) return Task.FromResult(Ready);
            var args = string.Join(" ", info.ArgumentList);
            foreach (var feature in new[] { "shell_tool", "unified_exec", "apps", "plugins", "hooks",
                         "browser_use", "computer_use", "image_generation", "multi_agent_v2" })
                Assert.Contains("--disable " + feature, args);
            foreach (var flag in new[] { "exec", "--json", "--ignore-user-config", "--ephemeral", "--no-subagents",
                         "--web-search disabled", "--sandbox read-only", "--ask-for-approval never", "mcp_servers={}" })
                Assert.Contains(flag, args);
            Assert.Equal("-", info.ArgumentList.Last());
            Assert.DoesNotContain("SyntheticSecretLine", args);
            Assert.Contains("SyntheticSecretLine", text);
            Assert.Contains("ordered game passage", text);
            ++groups;
            return Task.FromResult(new Result(0, Events("""[{"id":1,"text":"甲"},{"id":2,"text":"乙"}]"""), ""));
        });
        var api = new ApiTranslationProvider(adapter);
        Task<IReadOnlyList<string>> Send() => api.TranslateChapterAsync(["SyntheticSecretLine", "Other line"], "",
            new AppSettings { SourceLanguage = "en", TargetLanguage = "zh-CN" }, _ => { }, default);
        Assert.Equal(new[] { "甲", "乙" }, await Send());
        Assert.Equal(new[] { "甲", "乙" }, await Send());
        var error = await Assert.ThrowsAsync<TranslationProviderException>(Send);
        Assert.Contains("request limit", error.Message);
        Assert.Equal(2, groups);
        Assert.All(dirs, dir => Assert.False(Directory.Exists(dir)));
    }

    [Theory]
    [InlineData("command_execution")]
    [InlineData("web_search")]
    [InlineData("mcp_tool_call")]
    [InlineData("file_change")]
    [InlineData("unknown")]
    public void RejectUnexpectedToolEventsAndTruncation(string kind)
    {
        Assert.Throws<InvalidDataException>(() => LocalAgentAdapter.ParseEvents(Events("private", kind)));
        var trace = Events("translated");
        Assert.Throws<InvalidDataException>(() => LocalAgentAdapter.ParseEvents(trace[..trace.LastIndexOf('{')]));
        Assert.Throws<InvalidDataException>(() => LocalAgentAdapter.ParseEvents(trace + trace));
    }

    [Fact]
    public async Task SingleTextAndDiagnosticRedaction()
    {
        var replies = new Queue<Result>([new Result(0, Events("完成"), ""), new Result(1, "", "usage limit: synthetic-private")]);
        var adapter = new LocalAgentAdapter(Exe, 2, (_, text, token) =>
            Task.FromResult(text is null ? Ready : replies.Dequeue()));
        Assert.Equal("完成", await adapter.TranslateAsync("Done", "en", "zh-CN", default));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.TranslateAsync("Done", "en", "zh-CN", default));
        Assert.Contains("usage limit", error.Message);
        Assert.DoesNotContain("synthetic-private", error.Message);
    }

    [Fact]
    public async Task CancellationLeavesNoPartialResultOrWorkingDirectory()
    {
        using var cts = new CancellationTokenSource();
        var folder = "";
        var adapter = new LocalAgentAdapter(Exe, 1, (info, text, token) =>
        {
            if (text is null) return Task.FromResult(Ready);
            folder = info.WorkingDirectory;
            cts.Cancel();
            return Task.FromResult(new Result(0, Events("中断"), ""));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.TranslateAsync("Cancel", "en", "zh-CN", cts.Token));
        Assert.NotEmpty(folder);
        Assert.False(Directory.Exists(folder));
    }
}
