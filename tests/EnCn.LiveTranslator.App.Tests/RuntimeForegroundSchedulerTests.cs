using System.Text;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class RuntimeForegroundSchedulerTests
{
    [Fact]
    public void ForwardJumpAtTenRequiresANewFocusGeneration()
    {
        var batch = Batch("game/story.rpy", 30);
        var settled = new TranslationRuntime.RuntimeFocusCursor(
            batch.Source,
            Ordinal: 0,
            IsReachable: true);

        Assert.False(TranslationRuntime.RequiresNewFocusGeneration(
            settled,
            new CatalogSourceAnchor(batch, 9, SourceResolvedFromLocation: true)));
        Assert.True(TranslationRuntime.RequiresNewFocusGeneration(
            settled,
            new CatalogSourceAnchor(batch, 10, SourceResolvedFromLocation: true)));
    }

    [Fact]
    public void TranslationFrontierLagAtTenReanchorsEvenAfterSlowStepwiseProgress()
    {
        var batch = Batch("game/story.rpy", 30);
        var lastObserved = new TranslationRuntime.RuntimeFocusCursor(
            batch.Source,
            Ordinal: 9,
            IsReachable: true);

        Assert.False(TranslationRuntime.RequiresNewFocusGeneration(
            lastObserved,
            new CatalogSourceAnchor(batch, 10, SourceResolvedFromLocation: true),
            translationFrontierOrdinal: 1));
        Assert.True(TranslationRuntime.RequiresNewFocusGeneration(
            lastObserved,
            new CatalogSourceAnchor(batch, 10, SourceResolvedFromLocation: true),
            translationFrontierOrdinal: 0));
    }

    [Fact]
    public void BackwardProgressAndLoadRequireANewFocusGeneration()
    {
        var batch = Batch("game/story.rpy", 30);
        var settled = new TranslationRuntime.RuntimeFocusCursor(
            batch.Source,
            Ordinal: 20,
            IsReachable: true);

        Assert.True(TranslationRuntime.RequiresNewFocusGeneration(
            settled,
            new CatalogSourceAnchor(batch, 19, SourceResolvedFromLocation: true)));
    }

    [Fact]
    public void SourceChangeAndUnreachablePositionRequireANewFocusGeneration()
    {
        var story = Batch("game/story.rpy", 20);
        var other = Batch("game/other.rpy", 20);
        var settled = new TranslationRuntime.RuntimeFocusCursor(
            story.Source,
            Ordinal: 5,
            IsReachable: true);

        Assert.True(TranslationRuntime.RequiresNewFocusGeneration(
            settled,
            new CatalogSourceAnchor(other, 5, SourceResolvedFromLocation: true)));
        Assert.True(TranslationRuntime.RequiresNewFocusGeneration(settled, latestAnchor: null));
    }

    [Fact]
    public void ContinuousFastForwardBatchUsesOnlyTheLatestPlaybackHead()
    {
        var batch = Batch("game/story.rpy", 40);
        var observations = new[]
        {
            Resolved("dialogue", "Skipped 1", batch, 1, 0),
            Resolved("dialogue", "Skipped 11", batch, 11, 1),
            Resolved("dialogue", "Current 25", batch, 25, 2),
        };

        var selected = TranslationRuntime.SelectForegroundAnchor(
            observations,
            batch.Source,
            currentPlanCompleted: false);
        var current = TranslationRuntime.SelectCurrentScreenProgress(observations);

        Assert.Equal(25, selected!.Ordinal);
        Assert.Equal("Current 25", Assert.Single(current).Observation.Text);
    }

    [Fact]
    public void FastForwardSettlerCoalescesSeveralPollsToTheLatestAnchor()
    {
        var batch = Batch("game/story.rpy", 40);
        var start = DateTimeOffset.UtcNow;
        var settler = new TranslationRuntime.RuntimeFocusSettler(
            TimeSpan.FromMilliseconds(350));
        var first = FocusUpdate(batch, 10, "Skipped 10");
        var latest = FocusUpdate(batch, 27, "Current 27");

        settler.Replace(first, start);
        settler.Replace(latest, start + TimeSpan.FromMilliseconds(200));

        Assert.False(settler.TryTakeSettled(
            start + TimeSpan.FromMilliseconds(549),
            out _));
        Assert.True(settler.TryTakeSettled(
            start + TimeSpan.FromMilliseconds(550),
            out var settled));
        Assert.Equal(27, settled.Anchor!.Ordinal);
        Assert.Equal(
            "Current 27",
            Assert.Single(settled.CurrentScreen).Observation.Text);
        Assert.False(settler.HasPending);
    }

    [Fact]
    public void RepeatedSameFocusDoesNotPostponeQuietDeadline()
    {
        var batch = Batch("game/story.rpy", 20);
        var start = DateTimeOffset.UtcNow;
        var settler = new TranslationRuntime.RuntimeFocusSettler(
            TimeSpan.FromMilliseconds(350));
        var update = FocusUpdate(batch, 7, "Current 7");

        settler.Replace(update, start);
        settler.Replace(update, start + TimeSpan.FromMilliseconds(250));

        Assert.True(settler.TryTakeSettled(
            start + TimeSpan.FromMilliseconds(350),
            out var settled));
        Assert.Equal(7, settled.Anchor!.Ordinal);
    }

    [Fact]
    public void ContinuousChangingFocusWaitsForQuietAfterLatestPosition()
    {
        var batch = Batch("game/story.rpy", 40);
        var start = DateTimeOffset.UtcNow;
        var settler = new TranslationRuntime.RuntimeFocusSettler(
            TimeSpan.FromMilliseconds(500));

        settler.Replace(FocusUpdate(batch, 10, "Skipped 10"), start);
        settler.Replace(
            FocusUpdate(batch, 20, "Skipped 20"),
            start + TimeSpan.FromMilliseconds(400));
        settler.Replace(
            FocusUpdate(batch, 30, "Current 30"),
            start + TimeSpan.FromMilliseconds(800));

        Assert.False(settler.TryTakeSettled(
            start + TimeSpan.FromMilliseconds(999),
            out _));
        Assert.False(settler.TryTakeSettled(
            start + TimeSpan.FromSeconds(1),
            out _));
        Assert.True(settler.TryTakeSettled(
            start + TimeSpan.FromMilliseconds(1300),
            out var settled));
        Assert.Equal(30, settled.Anchor!.Ordinal);
    }

    [Fact]
    public void FileProgressWinsOverDelayedDirectFallbackInSamePoll()
    {
        var file = new[]
        {
            new TranslationRuntime.RuntimeProgressEntry(
                "dialogue", "Newer B", "", "game/story.rpy:20"),
        };
        var delayedDirect = new[]
        {
            new TranslationRuntime.RuntimeProgressEntry(
                "dialogue", "Older A", "", "game/story.rpy:10"),
        };

        var selected = TranslationRuntime.SelectAuthoritativeRuntimeProgress(
            file,
            delayedDirect);

        Assert.Equal("Newer B", Assert.Single(selected).Text);
    }

    [Fact]
    public void FileAndDirectDuplicateIsCollapsedWhileDirectOnlyStaysOnCurrentScreen()
    {
        var batch = Batch("game/phone.rpy", 4);
        var durable = new TranslationRuntime.RuntimeProgressEntry(
            "ui", "Messages", "screen", batch.Source);
        var directOnly = new TranslationRuntime.RuntimeProgressEntry(
            "ui", "Unread badge", "screen", batch.Source);
        var direct = new[]
        {
            durable with { },
            directOnly,
            directOnly with { },
        };

        var fallbacks = TranslationRuntime.SelectDirectRuntimeFallbacks(
            [durable],
            direct);

        Assert.Equal(["Unread badge"], fallbacks.Select(value => value.Text).ToArray());

        var current = TranslationRuntime.MergeCurrentScreenProgress(
            [
                new TranslationRuntime.RuntimeResolvedProgressEntry(
                    durable,
                    new CatalogSourceAnchor(batch, 0, SourceResolvedFromLocation: true),
                    Sequence: 10),
            ],
            [
                new TranslationRuntime.RuntimeResolvedProgressEntry(
                    Assert.Single(fallbacks),
                    new CatalogSourceAnchor(batch, 1, SourceResolvedFromLocation: true),
                    Sequence: 11),
            ]);

        Assert.Equal(
            ["Messages", "Unread badge"],
            current.Select(value => value.Observation.Text).ToArray());
    }

    [Fact]
    public void RepeatedStillVisibleProgressCanBeTakenWhenSettlerDeadlineExpires()
    {
        var batch = Batch("game/story.rpy", 4);
        var start = DateTimeOffset.UtcNow;
        var settler = new TranslationRuntime.RuntimeFocusSettler(
            TimeSpan.FromMilliseconds(350));
        var observation = Resolved("dialogue", "Still visible", batch, 2, sequence: 8);
        var first = new TranslationRuntime.RuntimeFocusUpdate(
            observation.Anchor,
            [observation]);
        var repeated = new TranslationRuntime.RuntimeFocusUpdate(
            observation.Anchor,
            TranslationRuntime.MergeCurrentScreenProgress(
                [observation],
                []));

        settler.Replace(first, start);
        settler.Replace(repeated, start + TimeSpan.FromMilliseconds(300));

        Assert.False(settler.TryTakeSettled(
            start + TimeSpan.FromMilliseconds(349),
            out _));
        Assert.True(settler.TryTakeSettled(
            start + TimeSpan.FromMilliseconds(350),
            out var settled));
        Assert.Equal("Still visible", Assert.Single(settled.CurrentScreen).Observation.Text);
    }

    [Fact]
    public void TenDistinctUntrustedScreensTriggerButRepeatedScreenDoesNotAdvanceBurst()
    {
        var start = DateTimeOffset.UtcNow;
        var detector = new TranslationRuntime.RuntimeUntrustedProgressBurstDetector(
            TimeSpan.FromSeconds(2),
            TranslationRuntime.UntrustedFastForwardScreenThreshold);
        var cursor = new TranslationRuntime.RuntimeFocusCursor(
            Source: null,
            Ordinal: -1,
            IsReachable: false);

        IReadOnlyList<TranslationRuntime.RuntimeResolvedProgressEntry> Screen(int index) =>
            [Unresolved("dialogue", "Screen " + index, "renpy-visible-dialogue", index)];

        detector.Reset(cursor, Screen(0), start);
        Assert.False(detector.Observe(
            cursor,
            Screen(0),
            start + TimeSpan.FromMilliseconds(10)));
        for (var index = 1; index < 10; index++)
        {
            var observedAt = start + TimeSpan.FromMilliseconds(index * 100);
            Assert.False(detector.Observe(cursor, Screen(index), observedAt));
            Assert.False(detector.Observe(
                cursor,
                Screen(index),
                observedAt + TimeSpan.FromMilliseconds(1)));
        }

        Assert.True(detector.Observe(
            cursor,
            Screen(10),
            start + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void ImmediateRuntimeMissesSelectNewestSequenceFirst()
    {
        var now = DateTimeOffset.UtcNow;
        var candidates = new[]
        {
            ImmediateCandidate("Old screen", generation: 7, sequence: 2),
            ImmediateCandidate("Newest screen", generation: 7, sequence: 20),
            ImmediateCandidate("Middle screen", generation: 7, sequence: 11),
        };

        var selected = TranslationRuntime.SelectDueRuntimeMissCandidates(
            candidates,
            now,
            requestsInFlight: 0,
            focusedRequestsInFlight: 0,
            focusGeneration: 7);

        Assert.Equal(
            ["Newest screen", "Middle screen", "Old screen"],
            selected.Select(candidate => candidate.SourceText).ToArray());
    }

    [Fact]
    public void RapidProgressAcrossPollsTriggersAtAccumulatedTenRows()
    {
        var batch = Batch("game/story.rpy", 30);
        var start = DateTimeOffset.UtcNow;
        var detector = new TranslationRuntime.RuntimeProgressBurstDetector(
            TimeSpan.FromMilliseconds(1250),
            resetThreshold: 10);
        var first = new TranslationRuntime.RuntimeFocusCursor(
            batch.Source,
            Ordinal: 1,
            IsReachable: true);
        detector.Reset(first, start);

        Assert.False(detector.Observe(
            first,
            new CatalogSourceAnchor(batch, 6, SourceResolvedFromLocation: true),
            start + TimeSpan.FromMilliseconds(300)));
        Assert.True(detector.Observe(
            first with { Ordinal = 6 },
            new CatalogSourceAnchor(batch, 11, SourceResolvedFromLocation: true),
            start + TimeSpan.FromMilliseconds(700)));
    }

    [Fact]
    public void SlowReadingDoesNotAccumulateIntoAFastForwardBurst()
    {
        var batch = Batch("game/story.rpy", 30);
        var start = DateTimeOffset.UtcNow;
        var detector = new TranslationRuntime.RuntimeProgressBurstDetector(
            TimeSpan.FromMilliseconds(1250),
            resetThreshold: 10);
        var first = new TranslationRuntime.RuntimeFocusCursor(
            batch.Source,
            Ordinal: 1,
            IsReachable: true);
        detector.Reset(first, start);

        Assert.False(detector.Observe(
            first,
            new CatalogSourceAnchor(batch, 6, SourceResolvedFromLocation: true),
            start + TimeSpan.FromSeconds(2)));
        Assert.False(detector.Observe(
            first with { Ordinal = 6 },
            new CatalogSourceAnchor(batch, 11, SourceResolvedFromLocation: true),
            start + TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void ForegroundBufferRollsForwardAtTheLowWatermark()
    {
        Assert.Equal(
            10,
            TranslationRuntime.MaximumCatalogRequestsWhilePlaybackActive);
        Assert.Equal(
            31,
            TranslationRuntime.ForegroundBufferedUniqueTextCount);
        Assert.Equal(26, TranslationRuntime.ForegroundRefillLowWatermark);
        Assert.False(TranslationRuntime.ShouldTopUpForegroundPlan(
            TranslationRuntime.ForegroundRefillLowWatermark + 1,
            completed: false));
        Assert.True(TranslationRuntime.ShouldTopUpForegroundPlan(
            TranslationRuntime.ForegroundRefillLowWatermark,
            completed: false));
        Assert.False(TranslationRuntime.ShouldTopUpForegroundPlan(
            focusedWorkCount: 0,
            completed: true));
    }

    [Fact]
    public void UnityLookaheadRequiresALocationVerifiedAnchor()
    {
        var batch = Batch("GameAssembly.dll", 2);

        Assert.False(TranslationRuntime.CanUseAnchorForLookahead(
            GameEngineKind.UnityMono,
            new CatalogSourceAnchor(batch, 0, SourceResolvedFromLocation: false)));
        Assert.True(TranslationRuntime.CanUseAnchorForLookahead(
            GameEngineKind.UnityMono,
            new CatalogSourceAnchor(batch, 0, SourceResolvedFromLocation: true)));
        Assert.True(TranslationRuntime.CanUseAnchorForLookahead(
            GameEngineKind.RenPy,
            new CatalogSourceAnchor(batch, 0, SourceResolvedFromLocation: false)));
    }

    [Theory]
    [InlineData((int)GameEngineKind.RpgMakerMv)]
    [InlineData((int)GameEngineKind.RpgMakerMz)]
    public void RpgMakerLookaheadRequiresALocationVerifiedAnchor(int engine)
    {
        var batch = Batch("www/data/Map001.json", 2);
        Assert.False(TranslationRuntime.CanUseAnchorForLookahead((GameEngineKind)engine,
            new CatalogSourceAnchor(batch, 0, SourceResolvedFromLocation: false)));
        Assert.True(TranslationRuntime.CanUseAnchorForLookahead((GameEngineKind)engine,
            new CatalogSourceAnchor(batch, 0, SourceResolvedFromLocation: true)));
    }

    [Fact]
    public void SameScreenUiGroupUsesEarliestVisibleOrdinalInsteadOfLookingLikeASkip()
    {
        var batch = Batch("game/phone.rpy", 20);
        var observations = Enumerable.Range(0, 12)
            .Select(index => Resolved("ui", "Button " + index, batch, index, index))
            .ToArray();

        var selected = TranslationRuntime.SelectForegroundAnchor(
            observations,
            batch.Source,
            currentPlanCompleted: false);

        Assert.NotNull(selected);
        Assert.Equal(0, selected.Ordinal);
        Assert.False(TranslationRuntime.ShouldResetForegroundPlan(
            selected.Ordinal,
            activeWindowStartOrdinal: 0));
    }

    [Fact]
    public void SingleNewUiObservationReplacesAnIncompleteOlderPlan()
    {
        var active = Batch("game/story.rpy", 3);
        var other = Batch("game/overlay.rpy", 3);
        var one = new[] { Resolved("ui", "Overlay", other, 0, 0) };
        var two = new[]
        {
            Resolved("ui", "Overlay", other, 0, 0),
            Resolved("ui", "Close", other, 1, 1),
        };

        Assert.Equal(
            other.Source,
            TranslationRuntime.SelectForegroundAnchor(
                one,
                active.Source,
                currentPlanCompleted: false)!.Batch.Source);
        Assert.Equal(
            other.Source,
            TranslationRuntime.SelectForegroundAnchor(
                two,
                active.Source,
                currentPlanCompleted: false)!.Batch.Source);
    }

    [Fact]
    public void SingleUiAfterDialogueBecomesCurrentWithoutWaitingForARepeat()
    {
        var story = Batch("game/story.rpy", 4);
        var phone = Batch("game/phone.rpy", 4);
        var observations = new[]
        {
            Resolved("dialogue", "Old story line", story, 1, 0),
            Resolved("ui", "Phone home", phone, 3, 1),
        };

        var selected = TranslationRuntime.SelectForegroundAnchor(
            observations,
            story.Source,
            currentPlanCompleted: false);
        var current = TranslationRuntime.SelectCurrentScreenProgress(observations);

        Assert.Equal(phone.Source, selected!.Batch.Source);
        Assert.Equal(3, selected.Ordinal);
        Assert.DoesNotContain(current, value => value.Observation.Text == "Old story line");
        Assert.Contains(current, value => value.Observation.Text == "Phone home");
    }

    [Fact]
    public void MenuAndUiAfterDialogueFormOneCurrentScreenGroup()
    {
        var story = Batch("game/story.rpy", 10);
        var phone = Batch("game/phone.rpy", 10);
        var observations = new[]
        {
            Resolved("dialogue", "Old story line", story, 1, 0),
            Resolved("menu", "Open messages", phone, 8, 1),
            Resolved("ui", "Unread badge", phone, 2, 2),
        };

        var selected = TranslationRuntime.SelectForegroundAnchor(
            observations,
            story.Source,
            currentPlanCompleted: false);
        var current = TranslationRuntime.SelectCurrentScreenProgress(observations);

        Assert.Equal(phone.Source, selected!.Batch.Source);
        Assert.Equal(2, selected.Ordinal);
        Assert.Equal(
            ["Open messages", "Unread badge"],
            current.Select(value => value.Observation.Text).ToArray());
    }

    [Fact]
    public void UnresolvedLatestUiNeverFallsBackToAnOlderDialogueAnchor()
    {
        var story = Batch("game/story.rpy", 3);
        var observations = new[]
        {
            Resolved("dialogue", "Older anchored dialogue", story, 1, 0),
            Unresolved("ui", "Dynamic phone clock", "phone-runtime", 1),
        };

        Assert.Null(TranslationRuntime.SelectForegroundAnchor(
            observations,
            story.Source,
            currentPlanCompleted: false));
        Assert.Equal(
            ["Dynamic phone clock"],
            TranslationRuntime.SelectCurrentScreenProgress(observations)
                .Select(value => value.Observation.Text)
                .ToArray());
    }

    [Fact]
    public void UnresolvedLatestDialogueNeverFallsBackToAnOlderUiAnchor()
    {
        var phone = Batch("game/phone.rpy", 3);
        var observations = new[]
        {
            Resolved("ui", "Older anchored UI", phone, 1, 0),
            Unresolved("dialogue", "Dynamic current dialogue", "story-runtime", 1),
        };

        Assert.Null(TranslationRuntime.SelectForegroundAnchor(
            observations,
            phone.Source,
            currentPlanCompleted: false));
        Assert.Contains(
            TranslationRuntime.SelectCurrentScreenProgress(observations),
            value => value.Observation.Text == "Dynamic current dialogue");
    }

    [Fact]
    public void LatestDialogueDrivesPlanAndOlderDialogueIsNotMarkedCurrent()
    {
        var oldBatch = Batch("game/old.rpy", 3);
        var currentBatch = Batch("game/current.rpy", 3);
        var observations = new[]
        {
            Resolved("dialogue", "Old", oldBatch, 1, 0),
            Resolved("ui", "Status", currentBatch, 0, 1),
            Resolved("dialogue", "Current", currentBatch, 2, 2),
        };

        var selected = TranslationRuntime.SelectForegroundAnchor(
            observations,
            oldBatch.Source,
            currentPlanCompleted: false);
        var current = TranslationRuntime.SelectCurrentScreenProgress(observations);

        Assert.Equal(currentBatch.Source, selected!.Batch.Source);
        Assert.Equal(2, selected.Ordinal);
        Assert.DoesNotContain(current, value => value.Observation.Text == "Old");
        Assert.Contains(current, value => value.Observation.Text == "Status");
        Assert.Contains(current, value => value.Observation.Text == "Current");
    }

    [Fact]
    public void InitialProgressReadKeepsMostRecentElevenUniqueRows()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "runtime-progress.tsv");
        File.WriteAllLines(
            path,
            Enumerable.Range(1, 13)
                .Select(index => ProgressRow(
                    "ui",
                    "Visible " + index,
                    "screen",
                    "game/ui.rpy:" + index)),
            new UTF8Encoding(false));

        var initial = TranslationRuntime.ReadRuntimeProgressUpdates(
            path,
            new TranslationRuntime.RuntimeProgressTailState());

        Assert.Equal(11, initial.Count);
        Assert.Equal("Visible 3", initial[0].Text);
        Assert.Equal("Visible 13", initial[^1].Text);
    }

    [Fact]
    public void ReplacedProgressFileWithLongerContentIsReadFromItsBeginning()
    {
        using var temporary = new TemporaryDirectory();
        var path = Path.Combine(temporary.Path, "runtime-progress.tsv");
        var state = new TranslationRuntime.RuntimeProgressTailState();
        File.WriteAllText(
            path,
            ProgressRow("dialogue", "First", "", "game/story.rpy:1") + "\n",
            new UTF8Encoding(false));
        Assert.Equal(
            "First",
            Assert.Single(TranslationRuntime.ReadRuntimeProgressUpdates(path, state)).Text);

        var replacement = "Replacement " + new string('x', 256);
        File.WriteAllText(
            path,
            ProgressRow("dialogue", replacement, "", "game/story.rpy:2") + "\n",
            new UTF8Encoding(false));

        Assert.Equal(
            replacement,
            Assert.Single(TranslationRuntime.ReadRuntimeProgressUpdates(path, state)).Text);
    }

    [Fact]
    public void RuntimeDedupKeepsDistinctNonEmptyContextsAndSinkKindsSeparate()
    {
        Assert.Equal(
            TranslationRuntime.RuntimeDedupKey("dialogue", "route-a", "Same"),
            TranslationRuntime.RuntimeDedupKey("dialogue", "route-a", "Same"));
        Assert.NotEqual(
            TranslationRuntime.RuntimeDedupKey("dialogue", "route-a", "Same"),
            TranslationRuntime.RuntimeDedupKey("dialogue", "route-b", "Same"));
        Assert.NotEqual(
            TranslationRuntime.RuntimeDedupKey("dialogue", "route-a", "Same"),
            TranslationRuntime.RuntimeDedupKey("ui", "route-a", "Same"));
        Assert.Equal(
            TranslationRuntime.RuntimeDedupKey("name", "route-a", "Anna"),
            TranslationRuntime.RuntimeDedupKey("name", "route-b", "Anna"));
    }

    [Fact]
    public void ContextCompatibilityMergesOnlyWhenAtLeastOneContextIsEmpty()
    {
        var contextFree = ContextCandidate(string.Empty);
        var routeA = ContextCandidate("route-a");

        Assert.Same(
            contextFree,
            TranslationRuntime.FindContextCompatibleCandidate(
                [contextFree],
                generation: 3,
                "dialogue",
                "Same",
                "route-b"));
        Assert.Null(TranslationRuntime.FindContextCompatibleCandidate(
            [routeA],
            generation: 3,
            "dialogue",
            "Same",
            "route-b"));
    }

    private static TranslationRuntime.RuntimeResolvedProgressEntry Resolved(
        string kind,
        string text,
        CatalogSourceBatch batch,
        int ordinal,
        int sequence) => new(
        new TranslationRuntime.RuntimeProgressEntry(kind, text, "screen", batch.Source),
        new CatalogSourceAnchor(batch, ordinal, SourceResolvedFromLocation: true),
        sequence);

    private static TranslationRuntime.RuntimeResolvedProgressEntry Unresolved(
        string kind,
        string text,
        string location,
        int sequence) => new(
        new TranslationRuntime.RuntimeProgressEntry(kind, text, "screen", location),
        Anchor: null,
        sequence);

    private static TranslationRuntime.RuntimeFocusUpdate FocusUpdate(
        CatalogSourceBatch batch,
        int ordinal,
        string text)
    {
        var resolved = Resolved("dialogue", text, batch, ordinal, sequence: 0);
        return new TranslationRuntime.RuntimeFocusUpdate(
            resolved.Anchor,
            [resolved]);
    }

    private static CatalogSourceBatch Batch(string source, int count) => new(
        source,
        Enumerable.Range(0, count)
            .Select(index => new CatalogPositionedEntry(
                index,
                new CatalogEntry(
                    "ui",
                    "Text " + index,
                    string.Empty,
                    source,
                    "line:" + (index + 1))))
            .ToArray());

    private static TranslationRuntime.RuntimeMissCandidate ContextCandidate(string context) => new(
        "candidate-" + context,
        TranslationRuntime.RuntimeDedupKey("dialogue", context, "Same"),
        "dialogue",
        "Same",
        context,
        "source",
        "node",
        DateTimeOffset.MinValue,
        TranslationRuntime.RuntimeMissWorkPriority.Focused,
        generation: 3,
        ordinal: 0,
        sequence: 0);

    private static TranslationRuntime.RuntimeMissCandidate ImmediateCandidate(
        string text,
        long generation,
        long sequence) => new(
        "immediate-" + sequence,
        TranslationRuntime.RuntimeDedupKey("dialogue", string.Empty, text),
        "dialogue",
        text,
        string.Empty,
        "current-screen",
        "renpy-visible-dialogue",
        DateTimeOffset.MinValue,
        TranslationRuntime.RuntimeMissWorkPriority.Immediate,
        generation,
        ordinal: -1,
        sequence);

    private static string ProgressRow(
        string kind,
        string text,
        string context,
        string location) => string.Join(
        '\t',
        "v1",
        Encode(text),
        Encode(context),
        Encode(location))
        .Insert(3, kind + "\t");

    private static string Encode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "en-cn-runtime-scheduler-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
            }
        }
    }
}
