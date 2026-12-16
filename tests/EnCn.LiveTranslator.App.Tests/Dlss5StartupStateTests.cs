using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class Dlss5StartupStateTests
{
    private static Dlss5SessionSignal? Send(Dlss5SessionEvidence evidence, string eventName,
        bool verified = true, long frames = 1, string reason = "")
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            protocolVersion = 2, @event = eventName, feature18Verified = verified, processedFrames = frames, reason,
        }));
        return evidence.Observe(json.RootElement);
    }

    [Fact]
    public void ReadyAndAuthenticatedAttachmentAreNotGamePresentation()
    {
        var evidence = new Dlss5SessionEvidence();
        Assert.Null(Send(evidence, "warm"));
        Assert.Null(Send(evidence, "ready"));
        Assert.Null(Send(evidence, "attached"));
        Assert.Null(Send(evidence, "presented"));
        Assert.Equal(Dlss5SessionSignalKind.Prepared, Send(evidence, "frame")!.Kind);
        Assert.Equal(Dlss5SessionSignalKind.Presented, Send(evidence, "presented")!.Kind);
    }

    [Fact]
    public void OnlyVerifiedProcessingAndPresentationCount()
    {
        var evidence = new Dlss5SessionEvidence();
        Assert.Null(Send(evidence, "frame", verified: false));
        Assert.Null(Send(evidence, "frame", frames: 0));
        Assert.Null(Send(evidence, "presented"));
        Assert.Equal(Dlss5SessionSignalKind.Prepared, Send(evidence, "frame")!.Kind);
        Assert.Null(Send(evidence, "presented", verified: false));
        Assert.Null(Send(evidence, "presented", frames: 0));
        Assert.Equal(Dlss5SessionSignalKind.Presented, Send(evidence, "presented")!.Kind);
    }

    [Fact]
    public void SessionEmitsEachResultOnceAndNeverSucceedsAfterFailure()
    {
        var evidence = new Dlss5SessionEvidence();
        Assert.NotNull(Send(evidence, "frame"));
        Assert.Null(Send(evidence, "frame"));
        Assert.NotNull(Send(evidence, "presented"));
        Assert.Null(Send(evidence, "presented"));
        var failure = Send(evidence, "failed", reason: "renderer_unsupported");
        Assert.Equal(Dlss5SessionSignalKind.Failed, failure!.Kind);
        Assert.Equal("renderer_unsupported", failure.ReasonCode);
        Assert.Null(Send(evidence, "failed", reason: "bridge_disconnected"));
        Assert.Null(evidence.Fail("helper_exited"));
        Assert.Null(Send(evidence, "frame"));
        Assert.Null(Send(evidence, "presented"));
    }

    [Fact]
    public void FailureBeforeFirstFrameIsTerminalAndAssetFailureIsNot()
    {
        var evidence = new Dlss5SessionEvidence();
        Assert.Null(Send(evidence, "asset_failed", reason: "asset_dimensions"));
        Assert.NotNull(Send(evidence, "frame"));
        Assert.NotNull(Send(evidence, "presented"));

        evidence = new Dlss5SessionEvidence();
        Assert.NotNull(Send(evidence, "failed", reason: "runtime_initialization_failed"));
        Assert.Null(Send(evidence, "frame"));
        Assert.Null(Send(evidence, "presented"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"protocolVersion\":3,\"event\":\"failed\"}")]
    [InlineData("{\"protocolVersion\":2,\"event\":\"frame\",\"feature18Verified\":true,\"processedFrames\":1,\"processedFrames\":2}")]
    [InlineData("{\"protocolVersion\":2,\"event\":\"failed\",\"event\":\"failed\"}")]
    public void InvalidOrAmbiguousProtocolDoesNotProduceAResult(string text)
    {
        using var json = JsonDocument.Parse(text);
        Assert.Null(new Dlss5SessionEvidence().Observe(json.RootElement));
    }

    [Fact]
    public void DisabledFeatureCannotShowAnyToast()
    {
        var store = new Dlss5StartupStateStore(enabled: false);
        var changes = new List<Dlss5StartupSnapshot>();
        store.Changed += changes.Add;
        store.Succeed();
        store.Fail("helper_exited");
        store.Stop();
        Assert.Empty(changes);
        Assert.Equal(Dlss5StartupState.Disabled, store.Snapshot.State);
        Assert.Equal(0, store.Snapshot.Sequence);
    }

    [Fact]
    public void FailedStartupIsAvailableWhenUiSubscribesAfterStartReturns()
    {
        var store = new Dlss5StartupStateStore(enabled: true);
        store.Fail("runtime_missing");
        var changes = new List<Dlss5StartupSnapshot>();
        store.Changed += changes.Add;
        var replay = store.Snapshot;
        Assert.Empty(changes);
        Assert.Equal(1, replay.Sequence);
        Assert.Equal(Dlss5StartupState.Failed, replay.State);
        Assert.Equal("DLSS5 运行组件缺失或不完整。", replay.FailureReason);
    }

    [Fact]
    public void SubscribeThenSnapshotCanBeDeduplicatedWithoutMissingNewResult()
    {
        var store = new Dlss5StartupStateStore(enabled: true);
        var seen = new List<Dlss5StartupSnapshot>();
        long last = 0;
        void Read(Dlss5StartupSnapshot snapshot)
        {
            if (snapshot.Sequence <= last) return;
            last = snapshot.Sequence;
            seen.Add(snapshot);
        }
        store.Changed += Read;
        store.Succeed();
        Read(store.Snapshot);
        store.Fail("nr_processing_failed");
        Read(store.Snapshot);
        Assert.Equal(new[] { Dlss5StartupState.Succeeded, Dlss5StartupState.Failed }, seen.Select(item => item.State));
        Assert.Equal(new long[] { 1, 2 }, seen.Select(item => item.Sequence));
    }

    [Fact]
    public void SuccessThenFailureEachNotifyOnceAndKeepFirstSpecificReason()
    {
        var store = new Dlss5StartupStateStore(enabled: true);
        var changes = new List<Dlss5StartupSnapshot>();
        store.Changed += changes.Add;
        store.Succeed();
        store.Succeed();
        store.Fail("nr_processing_failed");
        store.Fail("helper_exited");
        store.Succeed();
        Assert.Equal(2, changes.Count);
        Assert.Equal("DLSS5 画面处理失败。", store.Snapshot.FailureReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelOrNormalStopSuppressesQueuedLateResults(bool presented)
    {
        var store = new Dlss5StartupStateStore(enabled: true);
        if (presented) store.Succeed();
        store.Stop();
        var stop = store.Snapshot;
        store.Succeed();
        store.Fail("bridge_disconnected");
        store.Stop();
        Assert.Same(stop, store.Snapshot);
        Assert.Equal(Dlss5StartupState.Stopped, store.Snapshot.State);
        Assert.Empty(store.Snapshot.FailureReason);
    }

    [Fact]
    public async Task DisconnectBeforeNormalGameExitDoesNotShowFailure()
    {
        var store = new Dlss5StartupStateStore(enabled: true);
        var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = false;
        var pending = store.FailAfterExitGraceAsync("bridge_disconnected", grace.Task, () => exited);
        Assert.False(pending.IsCompleted);
        exited = true;
        store.Stop();
        grace.SetResult();
        await pending;
        Assert.Equal(Dlss5StartupState.Stopped, store.Snapshot.State);
        Assert.Equal(1, store.Snapshot.Sequence);
    }

    [Fact]
    public async Task HelperExitWhileGameLivesShowsFailureAfterGrace()
    {
        var store = new Dlss5StartupStateStore(enabled: true);
        var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = store.FailAfterExitGraceAsync("helper_exited", grace.Task, () => false);
        Assert.Equal(Dlss5StartupState.WaitingForPresentation, store.Snapshot.State);
        grace.SetResult();
        await pending;
        Assert.Equal(Dlss5StartupState.Failed, store.Snapshot.State);
        Assert.Equal("DLSS5 渲染进程意外退出。", store.Snapshot.FailureReason);
    }

    [Fact]
    public async Task ShutdownDuringExitGraceCannotGenerateAFailure()
    {
        var store = new Dlss5StartupStateStore(enabled: true);
        var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = store.FailAfterExitGraceAsync("helper_exited", grace.Task, () => false);
        store.Stop();
        grace.SetResult();
        await pending;
        Assert.Equal(Dlss5StartupState.Stopped, store.Snapshot.State);
    }

    [Fact]
    public void GameHandoffUpdatesMonitorTargetWithoutRepeatingAToast()
    {
        var store = new Dlss5StartupStateStore(enabled: true);
        store.SetGameProcessId(100);
        store.Succeed();
        var sequence = store.Snapshot.Sequence;
        store.SetGameProcessId(200);
        Assert.Equal(sequence, store.Snapshot.Sequence);
        Assert.Equal(200, store.Snapshot.GameProcessId);
        store.Stop();
        store.SetGameProcessId(300);
        Assert.Equal(200, store.Snapshot.GameProcessId);
    }

    [Theory]
    [InlineData("renderer_unsupported", "当前游戏渲染器暂不支持。")]
    [InlineData("bridge_timeout", "游戏画面桥连接超时。")]
    [InlineData("gpu_unsupported", "未找到兼容的 RTX 显卡。")]
    [InlineData("timeout", "DLSS5 实际试渲染超时。")]
    [InlineData("runtime_initialization_failed", "DLSS5 渲染组件初始化失败。")]
    public void KnownFailureCodesHaveUsefulShortReasons(string code, string expected)
        => Assert.Equal(expected, Dlss5FailureReason.Describe(code));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("C:\\Users\\private\\token=SECRET\nTraceback at function")]
    [InlineData("https://host/?token=SECRET")]
    public void ArbitraryExternalDetailsNeverAppearInToast(string? code)
    {
        var store = new Dlss5StartupStateStore(enabled: true);
        store.Fail(code);
        Assert.Equal("DLSS5 渲染组件发生错误。", store.Snapshot.FailureReason);
        Assert.Equal("render_failed", Dlss5FailureReason.NormalizeCode(code));
    }

    [Fact]
    public void ProbeReasonIsStructuredAndNeverDerivedFromRawMessage()
    {
        var probe = Dlss5RuntimeSupport.ParseProbeResult(
            "{\"supported\":false,\"reasonCode\":\"gpu_unsupported\",\"message\":\"C:\\\\private\\\\token=SECRET\"}", "runtime", 1);
        Assert.Equal("gpu_unsupported", probe.ReasonCode);
        var store = new Dlss5StartupStateStore(true);
        store.Fail(probe.ReasonCode);
        Assert.Equal("未找到兼容的 RTX 显卡。", store.Snapshot.FailureReason);
    }

    [Fact]
    public void HelperExceptionCarriesCauseAcrossStartAsyncWithoutSensitiveExceptionText()
    {
        var error = new Dlss5StartupException("renderer_unsupported");
        Assert.Equal("renderer_unsupported", Dlss5FailureReason.FromException(error));
        Assert.Equal("startup_timeout", Dlss5FailureReason.FromException(new TimeoutException("secret")));
        Assert.Equal("runtime_missing", Dlss5FailureReason.FromException(new FileNotFoundException("secret")));
        Assert.Equal("render_failed", Dlss5FailureReason.FromException(new Exception("secret")));
    }
}
