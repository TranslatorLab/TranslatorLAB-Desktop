using System.Text.Json;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class Dlss5DisplayStateTests
{
    private static Dlss5DisplayAcknowledgement Ack(long revision, bool paused, bool applied = true, string reason = "")
        => new(revision, paused, applied, "image", reason);

    [Fact]
    public void RequestDoesNotBecomeAppliedUntilMatchingGameAcknowledgement()
    {
        var store = new Dlss5DisplayStateStore(true);
        Assert.True(store.Toggle((paused, revision) => paused && revision == 1));
        Assert.False(store.Snapshot.IsPaused);
        Assert.True(store.Snapshot.IsPending);
        store.Acknowledge(Ack(1, true));
        Assert.True(store.Snapshot.IsPaused);
        Assert.False(store.Snapshot.IsPending);
        Assert.Empty(store.Snapshot.FailureReason);
    }

    [Fact]
    public void RapidTogglesInvertDesiredStateAndOnlyLastRequestCanApply()
    {
        var store = new Dlss5DisplayStateStore(true);
        var writes = new List<(bool, long)>();
        bool Send(bool paused, long revision) { writes.Add((paused, revision)); return true; }
        Assert.True(store.Toggle(Send));
        Assert.True(store.Toggle(Send));
        Assert.True(store.Toggle(Send));
        Assert.Equal(new[] { (true, 1L), (false, 2L), (true, 3L) }, writes);
        store.Acknowledge(Ack(1, true));
        store.Acknowledge(Ack(2, false));
        store.Acknowledge(Ack(3, false));
        Assert.True(store.Snapshot.IsPending);
        Assert.False(store.Snapshot.IsPaused);
        store.Acknowledge(Ack(3, true));
        Assert.True(store.Snapshot.IsPaused);
        Assert.False(store.Snapshot.IsPending);
    }

    [Fact]
    public void DuplicateOrFutureAcknowledgementsCannotProduceExtraToast()
    {
        var store = new Dlss5DisplayStateStore(true);
        var changes = new List<Dlss5DisplaySnapshot>();
        store.Changed += changes.Add;
        store.Toggle((_, _) => true);
        store.Acknowledge(Ack(2, true));
        store.Acknowledge(Ack(1, true));
        store.Acknowledge(Ack(1, true));
        Assert.Equal(2, changes.Count);
        Assert.Single(changes.Where(item => !item.IsPending));
    }

    [Fact]
    public void FailedSwitchKeepsActualStateAndCanRetrySameDesiredState()
    {
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        store.Acknowledge(Ack(1, true, false, "video_seek_unsupported"));
        Assert.False(store.Snapshot.IsPaused);
        Assert.False(store.Snapshot.IsPending);
        Assert.Equal("当前视频暂不支持在播放中切换。", store.Snapshot.FailureReason);
        Assert.True(store.Toggle((paused, revision) => paused && revision == 2));
    }

    [Fact]
    public void PendingBridgeNoticeDoesNotConsumeFinalAcknowledgement()
    {
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        var before = store.Snapshot;
        store.Acknowledge(Ack(1, true, false, "pending"));
        Assert.Same(before, store.Snapshot);
        store.Acknowledge(Ack(1, true));
        Assert.True(store.Snapshot.IsPaused);
    }

    [Fact]
    public void IoFailureDoesNotAdvanceRevisionOrDesiredState()
    {
        var store = new Dlss5DisplayStateStore(true);
        Assert.False(store.Toggle((_, _) => throw new IOException("private path")));
        Assert.Equal(0, store.Snapshot.ControlRevision);
        Assert.False(store.Snapshot.IsPaused);
        Assert.False(store.Snapshot.IsPending);
        Assert.Equal("无法发送 DLSS5 画面切换请求。", store.Snapshot.FailureReason);
        Assert.True(store.Toggle((paused, revision) => paused && revision == 1));
    }

    [Fact]
    public void IoFailureDuringPendingRequestPreservesThatRequestsAcknowledgement()
    {
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        Assert.False(store.Toggle((_, _) => false));
        Assert.Equal(1, store.Snapshot.ControlRevision);
        store.Acknowledge(Ack(1, true));
        Assert.True(store.Snapshot.IsPaused);
        Assert.Empty(store.Snapshot.FailureReason);
    }

    [Fact]
    public void StopAndDisabledStateBlockCommandsAndLateAcks()
    {
        var disabled = new Dlss5DisplayStateStore(false);
        Assert.False(disabled.Toggle((_, _) => throw new InvalidOperationException("must not publish")));
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        store.Stop();
        var stopped = store.Snapshot;
        store.Acknowledge(Ack(1, true));
        Assert.False(store.Toggle((_, _) => throw new InvalidOperationException("must not publish")));
        Assert.True(store.Snapshot.IsStopped);
        Assert.False(store.Snapshot.IsPending);
        Assert.Same(stopped, store.Snapshot);
    }

    [Fact]
    public void TimeoutEndsWaitingWithoutClaimingTheRequestedStateReachedTheGame()
    {
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        store.ExpirePending(1);
        var expired = store.Snapshot;
        Assert.False(expired.IsPending);
        Assert.False(expired.IsPaused);
        Assert.Equal("未收到游戏画面切换确认，请重试。", expired.FailureReason);
        store.ExpirePending(1);
        Assert.Same(expired, store.Snapshot);
    }

    [Fact]
    public void AcknowledgementAfterTimeoutStillCorrectsTheSameRevisionsActualState()
    {
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        store.ExpirePending(1);
        store.Acknowledge(Ack(1, true));
        Assert.True(store.Snapshot.IsPaused);
        Assert.False(store.Snapshot.IsPending);
        Assert.Empty(store.Snapshot.FailureReason);
        Assert.True(store.Toggle((paused, revision) => !paused && revision == 2));
        store.Stop();
    }

    [Fact]
    public void ToggleAfterTimeoutInvertsUnconfirmedDesiredAndRejectsOlderAckAndDeadline()
    {
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        store.ExpirePending(1);
        Assert.True(store.Toggle((paused, revision) => !paused && revision == 2));
        var pending = store.Snapshot;
        store.Acknowledge(Ack(1, true));
        store.ExpirePending(1);
        Assert.Same(pending, store.Snapshot);
        store.Acknowledge(Ack(2, false));
        Assert.False(store.Snapshot.IsPaused);
        Assert.False(store.Snapshot.IsPending);
    }

    [Fact]
    public void ExplicitFailureAfterTimeoutMakesTheOriginalStateKnownAgain()
    {
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        store.ExpirePending(1);
        store.Acknowledge(Ack(1, true, false, "display_unsupported"));
        Assert.True(store.Toggle((paused, revision) => paused && revision == 2));
        store.Stop();
    }

    [Fact]
    public void DeadlineAfterStopCannotGenerateANotification()
    {
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        store.Stop();
        var stopped = store.Snapshot;
        store.ExpirePending(1);
        Assert.Same(stopped, store.Snapshot);
    }

    [Theory]
    [InlineData("image")]
    [InlineData("video")]
    [InlineData("mixed")]
    [InlineData("empty")]
    [InlineData("frame")]
    public void HostAcknowledgementRequiresTypedFieldsAndKnownScope(string scope)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            protocolVersion = 2, @event = "display_state", controlRevision = 9, displayPaused = true, applied = true, scope,
        }));
        Assert.True(Dlss5DisplayAcknowledgement.TryParse(json.RootElement, out var result));
        Assert.Equal(9, result.ControlRevision);
        Assert.True(result.DisplayPaused);
        Assert.True(result.Applied);
    }

    [Theory]
    [InlineData("\"controlRevision\":1", "\"controlRevision\":0")]
    [InlineData("\"controlRevision\":1", "\"controlRevision\":\"1\"")]
    [InlineData("\"controlRevision\":1", "\"controlRevision\":1.5")]
    [InlineData("\"displayPaused\":true", "\"displayPaused\":1")]
    [InlineData("\"applied\":true", "\"applied\":\"true\"")]
    [InlineData("\"scope\":\"image\"", "\"scope\":\"unknown\"")]
    [InlineData("\"event\":\"display_state\"", "\"event\":\"presented\"")]
    [InlineData("\"applied\":true", "\"applied\":false,\"applied\":true")]
    public void MalformedAcknowledgementsAreIgnored(string before, string after)
    {
        const string valid = "{\"protocolVersion\":2,\"event\":\"display_state\",\"controlRevision\":1,\"displayPaused\":true,\"applied\":true,\"scope\":\"image\"}";
        using var json = JsonDocument.Parse(valid.Replace(before, after, StringComparison.Ordinal));
        Assert.False(Dlss5DisplayAcknowledgement.TryParse(json.RootElement, out _));
    }

    [Fact]
    public void FailedAcknowledgementCannotExposeRawErrorDetails()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            protocolVersion = 2, @event = "display_state", controlRevision = 1, displayPaused = true,
            applied = false, scope = "image", reason = "C:\\private\\token=SECRET Traceback",
        }));
        Assert.True(Dlss5DisplayAcknowledgement.TryParse(json.RootElement, out var result));
        var store = new Dlss5DisplayStateStore(true);
        store.Toggle((_, _) => true);
        store.Acknowledge(result);
        Assert.Equal("DLSS5 画面切换失败。", store.Snapshot.FailureReason);
    }

    [Fact]
    public void DisplayControlsDoNotReplaceStoryHorizonOrGeneration()
    {
        using var directory = new PlanDirectory();
        var writer = new Dlss5BufferPlanWriter(directory.Path);
        var anchor = new BridgeRuntimeTextObservation("capture", "dialogue", "Line", "", "game/story.rpy:1",
            "game/story.rpy:1", "current", true, "connection");
        RouteMediaEntry[] media = [new("image:images/scene.png", "images/scene.png", "image", "node", "current", 1)];
        writer.Update(7, anchor, false, media);
        Assert.True(writer.SetDisplayPaused(true, 1));
        Assert.False(writer.SetDisplayPaused(false, 1));
        using (var paused = JsonDocument.Parse(File.ReadAllText(writer.PlanPath)))
        {
            Assert.True(paused.RootElement.GetProperty("displayPaused").GetBoolean());
            Assert.False(paused.RootElement.GetProperty("paused").GetBoolean());
            Assert.Equal(7, paused.RootElement.GetProperty("generation").GetInt32());
            Assert.Equal("capture", paused.RootElement.GetProperty("anchorId").GetString());
            Assert.Equal("image:images/scene.png", paused.RootElement.GetProperty("media")[0].GetProperty("assetKey").GetString());
        }
        writer.Update(8, null, true, []);
        Assert.True(writer.SetDisplayPaused(false, 2));
        using var resumed = JsonDocument.Parse(File.ReadAllText(writer.PlanPath));
        Assert.True(resumed.RootElement.GetProperty("paused").GetBoolean());
        Assert.False(resumed.RootElement.GetProperty("displayPaused").GetBoolean());
        Assert.Equal(8, resumed.RootElement.GetProperty("generation").GetInt32());
        Assert.Equal(2, resumed.RootElement.GetProperty("controlRevision").GetInt32());
        writer.Close();
        Assert.False(writer.SetDisplayPaused(false, 3));
    }

    private sealed class PlanDirectory : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "dlss-display-" + Guid.NewGuid().ToString("N"));
        internal PlanDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, true);
    }
}
