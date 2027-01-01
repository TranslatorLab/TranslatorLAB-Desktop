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
    private const string Warning = """
        {"type":"item.completed","item":{"id":"item_0","type":"error","severity":"warning","message":"Under-development features enabled: skip_host_skill_discovery."}}
        """;
    private static string WithStartupItem(string events, string item = Warning) =>
        events.Insert(events.IndexOf('\n') + 1, item + "\n");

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
        Assert.Equal(1, adapter.RemainingRequests);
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
                         "--web-search disabled", "--sandbox read-only", "--ask-for-approval never", "mcp_servers={}",
                         "--effort medium", "--disable fast_mode", "--disable ultrafast_mode", "approval_policy=\"never\"" })
                Assert.Contains(flag, args);
            Assert.DoesNotContain("--service-tier", args);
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
        Assert.Equal(2, adapter.RemainingRequests);
        Assert.Equal(new[] { "甲", "乙" }, await Send());
        Assert.Equal(1, adapter.RemainingRequests);
        Assert.Equal(new[] { "甲", "乙" }, await Send());
        var error = await Assert.ThrowsAsync<TranslationProviderException>(Send);
        Assert.Contains("request limit", error.Message);
        Assert.Equal(0, adapter.RemainingRequests);
        Assert.Equal(2, groups);
        Assert.All(dirs, dir => Assert.False(Directory.Exists(dir)));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(13)]
    public async Task StartupNoticePreservesEveryOrderedRowAndRejectsMissingRow(int count)
    {
        string Reply(int rows) => WithStartupItem(Events(JsonSerializer.Serialize(
            Enumerable.Range(1, rows).Select(id => new { id, text = $"译文{id}" }))));
        var replies = new Queue<string>([Reply(count), Reply(count - 1)]);
        var adapter = new LocalAgentAdapter(Exe, 2, (info, text, token) => Task.FromResult(
            text is null ? Ready : new Result(0, replies.Dequeue(), "")));
        var api = new ApiTranslationProvider(adapter);
        Task<IReadOnlyList<string>> Send() => api.TranslateChapterAsync(
            Enumerable.Range(1, count).Select(id => $"Source line {id}").ToArray(), "",
            new AppSettings { SourceLanguage = "en", TargetLanguage = "zh-CN" }, _ => { }, default);
        Assert.Equal(Enumerable.Range(1, count).Select(id => $"译文{id}"), await Send());
        var error = await Assert.ThrowsAsync<TranslationProviderException>(Send);
        Assert.Contains("wrong line count", error.Message);
        Assert.Empty(replies);
    }

    [Fact]
    public void WarningsDoNotTurnCommentaryOrIncompleteTurnsIntoAnswers()
    {
        const string status = """
            {"type":"item.completed","item":{"id":"item_1","type":"agent_message","phase":"commentary","text":"Working"}}
            """;
        const string final = """
            {"type":"item.completed","item":{"id":"item_2","type":"agent_message","phase":"final_answer","text":"完成"}}
            """;
        var trace = WithStartupItem(Events("unused"));
        var lines = trace.Split('\n');
        var complete = trace.Replace(lines[3], string.Join('\n', status, Warning, final), StringComparison.Ordinal);
        Assert.Equal("完成", LocalAgentAdapter.ParseEvents(complete));
        var missing = Assert.Throws<InvalidDataException>(() => LocalAgentAdapter.ParseEvents(complete.Replace(final, "")));
        Assert.Contains("final message", missing.Message);
        var cut = Assert.Throws<InvalidDataException>(() => LocalAgentAdapter.ParseEvents(complete[..complete.LastIndexOf('{')]));
        Assert.Contains("incomplete turn", cut.Message);
        Assert.Throws<InvalidDataException>(() => LocalAgentAdapter.ParseEvents(complete + Warning));
    }

    [Theory]
    [InlineData("""{"type":"error","severity":"warning","message":"private"}""")]
    [InlineData("""{"type":"item.completed","item":{"type":"error","message":"private"}}""")]
    [InlineData("""{"type":"item.completed","item":{"type":"error","severity":"error","message":"private"}}""")]
    [InlineData("""{"type":"item.started","item":{"type":"error","severity":"warning","message":"private"}}""")]
    [InlineData("""{"type":"turn.failed","error":{"message":"private"}}""")]
    public void StartupErrorIsFatalAndPrivate(string item)
    {
        var error = Assert.Throws<InvalidOperationException>(() => LocalAgentAdapter.ParseEvents(WithStartupItem(Events("Done"), item)));
        Assert.DoesNotContain("private", error.Message);
    }

    [Fact]
    public void AToolCannotPretendToBeAStartupWarning()
    {
        var error = Assert.Throws<InvalidDataException>(() => LocalAgentAdapter.ParseEvents(
            WithStartupItem(Events("Done"), Warning.Replace("\"error\"", "\"command_execution\""))));
        Assert.Contains("unexpected tool", error.Message);
    }

    [Theory]
    [InlineData("low", false)]
    [InlineData("low", true)]
    [InlineData("medium", false)]
    [InlineData("medium", true)]
    [InlineData("high", false)]
    [InlineData("high", true)]
    [InlineData("xhigh", false)]
    [InlineData("xhigh", true)]
    public async Task EffortAndFastAreIndependentPerTranslationOnly(string effort, bool fast)
    {
        var calls = new List<string[]>();
        var adapter = new LocalAgentAdapter(Exe, 1, (info, text, _) =>
        {
            calls.Add(info.ArgumentList.ToArray());
            return Task.FromResult(text is null ? Ready : new Result(0, Events("完成"), ""));
        }, effort, fast);
        Assert.Equal("完成", await adapter.TranslateAsync("Done", "en", "zh-CN", default));
        Assert.Equal(2, calls.Count);
        Assert.DoesNotContain("--effort", calls[0]);
        Assert.DoesNotContain("--service-tier", calls[0]);
        var args = calls[1];
        Assert.Contains("--ignore-user-config", args);
        Assert.Single(args, arg => arg == "--effort");
        Assert.Equal(effort, args[Array.IndexOf(args, "--effort") + 1]);
        Assert.Equal("--disable", args[Array.IndexOf(args, "ultrafast_mode") - 1]);
        Assert.Equal(fast ? "--enable" : "--disable", args[Array.IndexOf(args, "fast_mode") - 1]);
        if (fast)
        {
            Assert.Single(args, arg => arg == "--service-tier");
            Assert.Equal("fast", args[Array.IndexOf(args, "--service-tier") + 1]);
        }
        else
        {
            Assert.DoesNotContain("--service-tier", args);
            Assert.DoesNotContain("fast", args);
            Assert.DoesNotContain(args, arg => arg.StartsWith("service_tier=", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("high --service-tier fast")]
    [InlineData("unsupported")]
    public void RejectsUnknownEffortBeforeLaunchingCli(string effort) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new LocalAgentAdapter(Exe, 1, effort));

    [Theory]
    [InlineData("Unsupported reasoning_effort synthetic-private")]
    [InlineData("Invalid service tier synthetic-private")]
    public async Task UnsupportedSettingIsRedactedAndNeverTriggersAnotherAttempt(string detail)
    {
        var attempts = 0;
        var adapter = new LocalAgentAdapter(Exe, 2, (_, text, _) =>
        {
            if (text is null) return Task.FromResult(Ready);
            attempts++;
            return Task.FromResult(new Result(1, "", detail));
        }, "xhigh", true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.TranslateAsync("Done", "en", "zh-CN", default));
        Assert.Contains("effort or speed", error.Message);
        Assert.DoesNotContain("synthetic-private", error.Message);
        Assert.Equal(1, attempts);
        Assert.Equal(1, adapter.RemainingRequests);
    }

    [Fact]
    public async Task ConcurrentLoginChecksCannotOverspendOrUnderflowTheLimit()
    {
        var gate = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var adapter = new LocalAgentAdapter(Exe, 3, (_, text, _) =>
        {
            if (text is null) return gate.Task;
            Interlocked.Increment(ref attempts);
            return Task.FromResult(new Result(0, Events("完成"), ""));
        });
        async Task<bool> TrySend()
        {
            try { return await adapter.TranslateAsync("Done", "en", "zh-CN", default) == "完成"; }
            catch (InvalidOperationException e) when (e.Message.Contains("request limit", StringComparison.Ordinal)) { return false; }
        }
        var pending = Enumerable.Range(0, 10).Select(_ => TrySend()).ToArray();
        Assert.Equal(3, adapter.RemainingRequests);
        gate.SetResult(Ready);
        Assert.Equal(3, (await Task.WhenAll(pending)).Count(sent => sent));
        Assert.Equal(3, attempts);
        Assert.Equal(0, adapter.RemainingRequests);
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
