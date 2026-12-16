using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class Dlss5RuntimeSupportTests
{
    private static string Result(int protocol = 1, bool supported = true, int feature = 18,
        int frames = 1, int width = 512, int height = 288, string message = "probe detail") => JsonSerializer.Serialize(new
        {
            protocolVersion = protocol, supported, featureId = feature, framesProcessed = frames, width, height, message,
            reasonCode = "ready", gpu = "fixture GPU", evidenceScope = "native-worker-session",
            evidence = new[] { "DLSSNR 310.8.0 D3D12 runtime initialized", "feature 18 created", "feature 18 evaluation succeeded" },
        });

    [Fact]
    public void VerifiedProbeRetainsExplicitRuntimeDirectory()
    {
        var result = Dlss5RuntimeSupport.ParseProbeResult(Result(), @"D:\private runtime", 0);
        Assert.True(result.IsSupported);
        Assert.Equal(@"D:\private runtime", result.RuntimeDirectory);
    }

    [Theory]
    [InlineData(0, 18, 1, 512, 288, 0)]
    [InlineData(2, 18, 1, 512, 288, 0)]
    [InlineData(1, 1, 1, 512, 288, 0)]
    [InlineData(1, 18, 0, 512, 288, 0)]
    [InlineData(1, 18, -1, 512, 288, 0)]
    [InlineData(1, 18, 1, 0, 288, 0)]
    [InlineData(1, 18, 1, 512, 1080, 0)]
    [InlineData(1, 18, 1, 512, 288, 2)]
    public void IncompleteOrFailedProbeCannotEnableRendering(int protocol, int feature, int frames, int width, int height, int exitCode)
    {
        var result = Dlss5RuntimeSupport.ParseProbeResult(Result(protocol, true, feature, frames, width, height), "runtime", exitCode);
        Assert.False(result.IsSupported);
        Assert.Null(result.RuntimeDirectory);
        Assert.StartsWith("系统暂时不支持。", result.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"supported\":true}")]
    [InlineData("{\"protocolVersion\":\"1\"}")]
    [InlineData("{\"protocolVersion\":true}")]
    [InlineData("{\"supported\":false,\"supported\":true}")]
    [InlineData("not json")]
    public void MissingProbeEvidenceIsUnsupported(string json)
        => Assert.False(Dlss5RuntimeSupport.ParseProbeResult(json, "runtime", 0).IsSupported);

    [Fact]
    public void ProbeFailureProvidesBoundedUserReason()
    {
        var result = Dlss5RuntimeSupport.ParseProbeResult(Result(supported: false, message: new string('x', 4000)), "runtime", 0);
        Assert.False(result.IsSupported);
        Assert.True(result.Message.Length < 260);
    }

    [Fact]
    public void HelperUsesExplicitArgumentsAndHiddenWindowWithoutShell()
    {
        var start = Dlss5RuntimeSupport.CreateStartInfo(@"D:\runtime\python.exe", @"D:\scripts\probe.py", @"D:\Chinese path\组件", @"D:\session test");
        Assert.False(start.UseShellExecute);
        Assert.True(start.CreateNoWindow);
        Assert.Equal(System.Diagnostics.ProcessWindowStyle.Hidden, start.WindowStyle);
        Assert.Contains(@"D:\Chinese path\组件", start.ArgumentList);
        Assert.Contains(@"D:\session test", start.ArgumentList);
        Assert.True(start.RedirectStandardOutput);
        Assert.True(start.RedirectStandardError);
        Assert.True(start.RedirectStandardInput);
        Assert.Contains("-B", start.ArgumentList);
        Assert.Contains("utf8", start.ArgumentList);
    }

    [Theory]
    [InlineData("\"ready\"", "\"runtime_initialization_failed\"")]
    [InlineData("\"fixture GPU\"", "\"\"")]
    [InlineData("feature 18 evaluation succeeded", "carrier only")]
    [InlineData("native-worker-session", "old-log-file")]
    public void NumericSuccessFieldsWithoutFreshNrEvidenceCannotEnableRendering(string before, string after)
        => Assert.False(Dlss5RuntimeSupport.ParseProbeResult(Result().Replace(before, after, StringComparison.Ordinal), "runtime", 0).IsSupported);

    [Theory]
    [InlineData("frame", true, 1, true)]
    [InlineData("presented", true, 1, true)]
    [InlineData("frame", false, 1, false)]
    [InlineData("presented", false, 1, false)]
    [InlineData("presented", true, 0, false)]
    [InlineData("failed", true, 1, false)]
    public void HostRenderingStateRequiresMatchingEventAndVerifiedFeature18(string eventName, bool feature18Verified, int processedFrames, bool accepted)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
            { protocolVersion = 1, @event = eventName, feature18Verified, processedFrames }));
        var expected = eventName == "frame" ? "frame" : "presented";
        Assert.Equal(accepted, Dlss5GameSession.IsVerifiedFrameEvent(document.RootElement, expected));
    }

    [Theory]
    [InlineData("{\"protocolVersion\":1,\"event\":\"presented\",\"processedFrames\":\"1\",\"feature18Verified\":true}")]
    [InlineData("{\"protocolVersion\":\"1\",\"event\":\"presented\",\"processedFrames\":1,\"feature18Verified\":true}")]
    [InlineData("{\"protocolVersion\":1,\"event\":42,\"processedFrames\":1,\"feature18Verified\":true}")]
    [InlineData("[]")]
    public void MalformedHostTypesDoNotBecomeRenderingSuccess(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.False(Dlss5GameSession.IsVerifiedFrameEvent(document.RootElement, "presented"));
    }

    [Fact]
    public async Task NoisyHelperOutputIsFullyDrainedButRetainedTextIsBounded()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(new string('x', 100_000)));
        using var reader = new StreamReader(stream);
        Assert.Equal(100, (await Dlss5RuntimeSupport.DrainBoundedAsync(reader, 100)).Length);
        Assert.True(reader.EndOfStream);
    }

    [Fact]
    public void SessionCleanupRemovesOnlyOwnedWorkloadAndRetainsBridgeAndEvidence()
    {
        using var fixture = new CleanupFixture();
        File.WriteAllText(Path.Combine(fixture.Session, "runtime", "host", "ReShade.log"), "current session log");
        Assert.True(Dlss5RuntimeSupport.CleanupSessionWorkload(fixture.Session, fixture.Root));
        foreach (var name in new[] { "runtime", "jobs", "outputs" }) Assert.False(Directory.Exists(Path.Combine(fixture.Session, name)));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(fixture.Session, "result.json")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(fixture.Session, "bridge", "dlss5.rpy")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(fixture.Session, "logs", "worker.log")));
        Assert.Equal("current session log", File.ReadAllText(Path.Combine(fixture.Session, "logs", "ReShade.log")));
        Assert.True(Dlss5RuntimeSupport.CleanupSessionWorkload(fixture.Session, fixture.Root));
    }

    [Fact]
    public void SessionCleanupRejectsOutsideOrUnrecordedDirectory()
    {
        using var fixture = new CleanupFixture();
        Assert.False(Dlss5RuntimeSupport.CleanupSessionWorkload(fixture.Session, Path.Combine(fixture.Root, "other")));
        Assert.False(Dlss5RuntimeSupport.CleanupSessionWorkload(fixture.Root, Path.GetDirectoryName(fixture.Root)!));
        Assert.True(File.Exists(Path.Combine(fixture.Session, "runtime", "host", "model.dll")));
    }

    [Fact]
    public void LockedRuntimeDoesNotPreventReclaimingOtherWorkloads()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new CleanupFixture();
        using (var busyFile = new FileStream(Path.Combine(fixture.Session, "runtime", "host", "model.dll"),
            FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(Dlss5RuntimeSupport.CleanupSessionWorkload(fixture.Session, fixture.Root));
            Assert.False(Directory.Exists(Path.Combine(fixture.Session, "jobs")));
            Assert.False(Directory.Exists(Path.Combine(fixture.Session, "outputs")));
            Assert.True(File.Exists(Path.Combine(fixture.Session, "logs", "worker.log")));
        }
    }

    [Fact]
    public void SessionCleanupRejectsJunctionBeforeDeletingAnyWorkload()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new CleanupFixture();
        var external = Path.Combine(fixture.Root, "external");
        Directory.CreateDirectory(external);
        File.WriteAllText(Path.Combine(external, "keep.txt"), "keep");
        var link = Path.Combine(fixture.Session, "jobs", "linked");
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, external }) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        try
        {
            Assert.False(Dlss5RuntimeSupport.CleanupSessionWorkload(fixture.Session, fixture.Root));
            Assert.True(File.Exists(Path.Combine(fixture.Session, "runtime", "host", "model.dll")));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(external, "keep.txt")));
        }
        finally { Directory.Delete(link); } // Remove the link itself, never its target recursively.
    }

    private sealed class CleanupFixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "dlss5-cleanup-" + Guid.NewGuid().ToString("N"));
        internal string Session { get; }
        internal CleanupFixture()
        {
            Session = Path.Combine(Root, "game-" + Guid.NewGuid().ToString("N"));
            foreach (var name in new[] { "runtime/host", "jobs", "outputs", "logs", "bridge" }) Directory.CreateDirectory(Path.Combine(Session, name));
            foreach (var name in new[] { "result.json", "runtime/host/model.dll", "jobs/frame.tmp", "outputs/frame.tmp", "logs/worker.log", "bridge/dlss5.rpy" })
                File.WriteAllText(Path.Combine(Session, name), "keep");
        }
        public void Dispose()
        {
            var actual = Path.GetFullPath(Root);
            if (Path.GetDirectoryName(actual) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                || !Path.GetFileName(actual).StartsWith("dlss5-cleanup-", StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing fixture cleanup outside the test temporary directory.");
            if (Directory.Exists(actual)) Directory.Delete(actual, recursive: true);
        }
    }
}
