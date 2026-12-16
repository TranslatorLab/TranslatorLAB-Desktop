namespace EnCn.LiveTranslator.App.Tests;

public sealed class PlaybackBufferPolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 7, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void StopAllowsLiveImmediatelyButFutureRequiresFiveHundredQuietMilliseconds()
    {
        var gate = new RuntimePlaybackBufferGate();
        gate.ObserveState(new(true, true, 1, Start));
        gate.ObserveFocus(Focus(10), Start);
        Assert.True(gate.BlocksLive(Start.AddSeconds(2)));
        Assert.False(gate.CanPrefetch(Start.AddSeconds(2)));
        gate.ObserveState(new(true, false, 1, Start.AddSeconds(2)));
        Assert.False(gate.BlocksLive(Start.AddSeconds(2)));
        Assert.False(gate.CanPrefetch(Start.AddMilliseconds(2499)));
        Assert.True(gate.CanPrefetch(Start.AddMilliseconds(2500)));
    }

    [Fact]
    public void ContinuousChangingFocusHasNoDefaultOneSecondHardDeadline()
    {
        var settler = new TranslationRuntime.RuntimeFocusSettler(TimeSpan.FromMilliseconds(500));
        for (var index = 0; index < 20; index++)
        {
            var now = Start.AddMilliseconds(index * 300);
            settler.Replace(Focus(index), now);
            Assert.False(settler.TryTakeSettled(now.AddMilliseconds(299), out _));
        }
        Assert.False(settler.TryTakeSettled(Start.AddMilliseconds(6199), out _));
        Assert.True(settler.TryTakeSettled(Start.AddMilliseconds(6200), out var final));
        Assert.Equal("Line 19", final.CurrentScreen[0].Observation.Text);
    }

    [Fact]
    public void RepeatedStateAndFocusHeartbeatsDoNotRestartWindowOrIncrementGeneration()
    {
        var state = new RuntimePlaybackState();
        Assert.True(state.Observe(new(true, "connection"), Start));
        Assert.False(state.Observe(new(true, "connection"), Start.AddSeconds(1)));
        Assert.Equal(1, state.Snapshot.StartedRevision);
        Assert.True(state.Observe(new(false, "connection"), Start.AddSeconds(2)));
        Assert.False(state.Observe(new(false, "connection"), Start.AddMilliseconds(2400)));
        var gate = new RuntimePlaybackBufferGate();
        gate.ObserveState(state.Snapshot);
        gate.ObserveFocus(Focus(10), Start.AddSeconds(2));
        gate.ObserveFocus(Focus(10), Start.AddMilliseconds(2400));
        Assert.True(gate.CanPrefetch(Start.AddMilliseconds(2500)));
        Assert.Equal(1, state.Snapshot.StartedRevision);
    }

    [Fact]
    public void StartAndStopWithinOneDrainStillRetainCancellationEdge()
    {
        var state = new RuntimePlaybackState();
        state.Observe(new(false, "connection"), Start);
        state.Observe(new(true, "connection"), Start.AddMilliseconds(10));
        state.Observe(new(false, "connection"), Start.AddMilliseconds(20));
        Assert.False(state.Snapshot.IsSkipping);
        Assert.Equal(1, state.Snapshot.StartedRevision);
    }

    [Fact]
    public void OldBridgeReconnectClearsStaleSkippingAndOldConnectionCannotOverrideNewFocus()
    {
        var state = new RuntimePlaybackState();
        state.ObserveConnection(new("old", true), Start);
        state.Observe(new(true, "old"), Start.AddMilliseconds(10));
        state.ObserveConnection(new("old", false), Start.AddMilliseconds(20));
        Assert.True(state.Snapshot.Disconnected);
        state.ObserveConnection(new("new-old-bridge", true), Start.AddMilliseconds(30));
        Assert.False(state.Snapshot.Known);
        Assert.False(state.Snapshot.IsSkipping);
        Assert.False(state.Snapshot.Disconnected);
        Assert.False(state.Observe(new(true, "old"), Start.AddMilliseconds(40)));
        Assert.False(state.ObserveConnection(new("old", false), Start.AddMilliseconds(50)));
        Assert.False(state.AcceptsConnection("old"));
        Assert.True(state.AcceptsConnection("new-old-bridge"));
        var gate = new RuntimePlaybackBufferGate();
        gate.ObserveState(state.Snapshot);
        gate.ObserveFocus(Focus(9), Start.AddMilliseconds(30));
        Assert.True(gate.CanPrefetch(Start.AddMilliseconds(530)));
    }

    [Fact]
    public void OldBridgeRapidDialogueMovementUsesQuietLatestAnchorFallback()
    {
        var gate = new RuntimePlaybackBufferGate();
        Assert.False(gate.ObserveFocus(Focus(0), Start));
        Assert.True(gate.ObserveFocus(Focus(1), Start.AddMilliseconds(100)));
        Assert.False(gate.ObserveFocus(Focus(2), Start.AddMilliseconds(200)));
        Assert.True(gate.BlocksLive(Start.AddMilliseconds(699)));
        Assert.False(gate.BlocksLive(Start.AddMilliseconds(700)));
        Assert.True(gate.CanPrefetch(Start.AddMilliseconds(700)));
    }

    [Fact]
    public void ExplicitNormalReadingDoesNotBecomeFastForwardFromTwoQuickCaptures()
    {
        var gate = new RuntimePlaybackBufferGate();
        gate.ObserveState(new(true, false, 0, Start));
        Assert.False(gate.ObserveFocus(Focus(0), Start));
        Assert.False(gate.ObserveFocus(Focus(1), Start.AddMilliseconds(100)));
        Assert.False(gate.BlocksLive(Start.AddMilliseconds(100)));
        Assert.False(gate.CanPrefetch(Start.AddMilliseconds(599)));
        Assert.True(gate.CanPrefetch(Start.AddMilliseconds(600)));
    }

    [Fact]
    public void AcceptedRouteRefillsAtFifthPositionAndCapsEveryWindowAtThirty()
    {
        var window = new RuntimeRouteBufferWindow();
        window.Accept(Prediction(0, 33));
        for (var index = 0; index < 5; index++) Assert.False(window.NeedsRefill(Anchor(index)));
        Assert.True(window.NeedsRefill(Anchor(5)));
        Assert.False(window.Contains(Anchor(31)));
        window.Accept(Prediction(5, 33));
        Assert.True(window.Contains(Anchor(35)));
        Assert.False(window.Contains(Anchor(36)));
        Assert.False(window.NeedsRefill(Anchor(5)));
        Assert.False(window.NeedsRefill(Anchor(9)));
        Assert.True(window.NeedsRefill(Anchor(10)));
    }

    [Fact]
    public void RouteBranchesAndReconnectCannotReuseAnUnrelatedBuffer()
    {
        var window = new RuntimeRouteBufferWindow();
        window.Accept(Prediction(0, 30));
        Assert.False(window.Contains(Anchor(40)));
        Assert.True(window.NeedsRefill(Anchor(40)));
        Assert.False(window.Contains(Anchor(1) with { ConnectionId = "other" }));
        Assert.True(window.NeedsRefill(Anchor(1) with { ConnectionId = "other" }));
        window.Reset();
        Assert.True(window.NeedsRefill(Anchor(1)));
    }

    [Fact]
    public void ShortSafeRouteMayRefillWhenItsLastKnownPositionIsReached()
    {
        var window = new RuntimeRouteBufferWindow();
        window.Accept(Prediction(0, 2));
        Assert.False(window.NeedsRefill(Anchor(1)));
        Assert.True(window.NeedsRefill(Anchor(2)));
    }

    [Fact]
    public void ConfirmedNormalAdvanceDoesNotPostponeRefillButStopDeadlineRemains()
    {
        var gate = new RuntimePlaybackBufferGate();
        gate.ObserveState(new(true, false, 0, Start));
        gate.ObserveFocus(Focus(0), Start);
        gate.ObserveFocus(Focus(1), Start.AddMilliseconds(600), followsPrediction: true);
        Assert.True(gate.CanPrefetch(Start.AddMilliseconds(600)));
        gate.ObserveState(new(true, true, 1, Start.AddMilliseconds(700)));
        gate.ObserveState(new(true, false, 1, Start.AddMilliseconds(800)));
        gate.ObserveFocus(Focus(2), Start.AddMilliseconds(900), followsPrediction: true);
        Assert.False(gate.CanPrefetch(Start.AddMilliseconds(1299)));
        Assert.True(gate.CanPrefetch(Start.AddMilliseconds(1300)));
    }

    [Fact]
    public void EnteringCandidateImmediatelyRequestsANewActualHorizon()
    {
        var window = new RuntimeRouteBufferWindow();
        var prediction = Prediction(0, 6);
        window.Accept(prediction with { Entries = prediction.Entries.Select(item => item with { Confidence = "candidate" }).ToArray() });
        Assert.True(window.NeedsRefill(Anchor(1)));
    }

    private static TranslationRuntime.RuntimeFocusUpdate Focus(int index) => new(null,
        [new(new("dialogue", "Line " + index, "", "game/story.rpy:" + index), null, 0)]);
    private static BridgeRuntimeTextObservation Anchor(int index) => new(index.ToString(), "dialogue", "Line " + index,
        "", "game/story.rpy:" + index, "game/story.rpy:" + index, "route", true, "connection");
    private static BridgeRoutePrediction Prediction(int anchor, int count) => new(Anchor(anchor),
        Enumerable.Range(anchor + 1, count).Select(index => new RoutePredictionEntry("dialogue", "Line " + index, "", "game/story.rpy:" + index)).ToArray(), false, "complete");
}
