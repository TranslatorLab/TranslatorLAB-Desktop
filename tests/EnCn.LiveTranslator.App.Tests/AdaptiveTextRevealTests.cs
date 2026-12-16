using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class AdaptiveTextRevealTests
{
    [Fact]
    public void EveryVisiblePrefixEndsAtACompleteUnicodeTextElement()
    {
        string[] elements = ["中", "A\u0301", "👩🏽‍💻", "👨‍👩‍👧‍👦", "🇨🇳", "\r\n", "文"];
        var full = string.Concat(elements);
        var allowedLengths = new HashSet<int> { 0 };
        var length = 0;
        foreach (var element in elements) allowedLengths.Add(length += element.Length);
        var reveal = new AdaptiveTextReveal(full);
        Assert.Equal("中", reveal.VisibleText);

        for (var milliseconds = 0; milliseconds <= 800; milliseconds += 7)
        {
            reveal.Advance(TimeSpan.FromMilliseconds(milliseconds));
            Assert.Contains(reveal.VisibleText.Length, allowedLengths);
            Assert.StartsWith(reveal.VisibleText, full, StringComparison.Ordinal);
        }

        Assert.True(reveal.IsComplete);
        Assert.Same(full, reveal.FullText);
        Assert.Same(full, reveal.VisibleText);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(30)]
    [InlineData(100)]
    public void OrdinaryRowsCompleteByTheHardDelayLimit(int length)
    {
        var reveal = new AdaptiveTextReveal(new string('文', length));
        Assert.False(reveal.IsComplete);
        reveal.Advance(TimeSpan.FromMilliseconds(10));
        Assert.False(reveal.IsComplete);

        reveal.Advance(TimeSpan.FromMilliseconds(800));

        Assert.True(reveal.IsComplete);
        Assert.Equal(reveal.FullText, reveal.VisibleText);
    }

    [Fact]
    public void BacklogAcceleratesDisplayWithoutChangingOriginalText()
    {
        var text = new string('译', 100);
        var ordinary = new AdaptiveTextReveal(text);
        var busy = new AdaptiveTextReveal(text);

        ordinary.Advance(TimeSpan.FromMilliseconds(200));
        busy.Advance(TimeSpan.FromMilliseconds(200), backlog: 6);

        Assert.False(ordinary.IsComplete);
        Assert.True(busy.IsComplete);
        Assert.Same(text, busy.FullText);
    }

    [Fact]
    public void RecentActivityCanAccelerateAnOtherwiseEmptyQueue()
    {
        var ordinary = new AdaptiveTextReveal(new string('x', 100));
        var active = new AdaptiveTextReveal(ordinary.FullText);

        ordinary.Advance(TimeSpan.FromMilliseconds(100));
        active.Advance(TimeSpan.FromMilliseconds(100), activityPerSecond: 16);

        Assert.True(active.VisibleText.Length > ordinary.VisibleText.Length);
        Assert.False(ordinary.IsComplete);
    }

    [Theory]
    [InlineData(12, 0)]
    [InlineData(int.MaxValue, 0)]
    [InlineData(0, 30)]
    public void BurstsSkipAnimationImmediately(int backlog, double activity)
    {
        var reveal = new AdaptiveTextReveal(new string('x', 100));

        Assert.True(reveal.Advance(TimeSpan.Zero, backlog, activity));

        Assert.True(reveal.IsComplete);
        Assert.Equal(reveal.FullText, reveal.VisibleText);
    }

    [Fact]
    public void ClearingPressureDoesNotLengthenAnAlreadyAcceleratedRow()
    {
        var reveal = new AdaptiveTextReveal(new string('x', 100));
        reveal.Advance(TimeSpan.FromMilliseconds(100), backlog: 4);
        var before = reveal.VisibleText;

        reveal.Advance(TimeSpan.FromMilliseconds(110));

        Assert.StartsWith(before, reveal.VisibleText, StringComparison.Ordinal);
        reveal.Advance(TimeSpan.FromMilliseconds(250));
        Assert.True(reveal.IsComplete);
    }

    [Fact]
    public void OutOfOrderOrNegativeElapsedTimeCannotRetractText()
    {
        var reveal = new AdaptiveTextReveal(new string('x', 100));
        reveal.Advance(TimeSpan.FromMilliseconds(300));
        var before = reveal.VisibleText;

        Assert.False(reveal.Advance(TimeSpan.FromMilliseconds(50)));
        Assert.False(reveal.Advance(TimeSpan.FromMilliseconds(-20)));
        Assert.Equal(before, reveal.VisibleText);
    }

    [Fact]
    public void ReturningAfterALongFrameCompletesInsteadOfReplayingMissedSteps()
    {
        var reveal = new AdaptiveTextReveal(new string('x', 100));

        reveal.Advance(TimeSpan.MaxValue);

        Assert.True(reveal.IsComplete);
        Assert.Equal(reveal.FullText, reveal.VisibleText);
    }

    [Fact]
    public void LargeRowsDoNotHoldUpTheDisplayQueue()
    {
        var longRow = new AdaptiveTextReveal(new string('x', 320));
        longRow.Advance(TimeSpan.FromMilliseconds(200));
        Assert.True(longRow.IsComplete);

        var veryLong = new AdaptiveTextReveal(new string('文', 1200));
        Assert.True(veryLong.IsComplete);
        var huge = new AdaptiveTextReveal(new string('x', 100_000));
        Assert.True(huge.IsComplete);
        Assert.Same(huge.FullText, huge.VisibleText);
    }

    [Fact]
    public void ExplicitCompletionPreservesWhitespaceAndLineEndingsAndIsIdempotent()
    {
        var full = "  原文\r\n译文\tA\u0301👩🏽‍💻  ";
        var reveal = new AdaptiveTextReveal(full);

        Assert.True(reveal.Complete());
        Assert.False(reveal.Complete());
        Assert.False(reveal.Advance(TimeSpan.Zero));
        Assert.Same(full, reveal.VisibleText);
    }

    [Fact]
    public void ChangeFlagOnlyReportsAnActualPrefixChange()
    {
        var reveal = new AdaptiveTextReveal(new string('x', 100));
        Assert.False(reveal.Advance(TimeSpan.Zero));
        Assert.True(reveal.Advance(TimeSpan.FromMilliseconds(400)));
        Assert.False(reveal.Advance(TimeSpan.FromMilliseconds(400)));
        Assert.True(reveal.Complete());
        Assert.False(reveal.Advance(TimeSpan.FromMilliseconds(900)));
    }

    [Fact]
    public void DurationParameterCanShortenButCannotExceedTheHardLimit()
    {
        var faster = new AdaptiveTextReveal(new string('x', 100), TimeSpan.FromMilliseconds(100));
        faster.Advance(TimeSpan.FromMilliseconds(100));
        Assert.True(faster.IsComplete);

        var bounded = new AdaptiveTextReveal(new string('x', 100), TimeSpan.FromSeconds(10));
        bounded.Advance(TimeSpan.FromMilliseconds(800));
        Assert.True(bounded.IsComplete);

        var immediate = new AdaptiveTextReveal("完整文字", TimeSpan.Zero);
        Assert.True(immediate.IsComplete);
    }

    [Fact]
    public void InvalidPressureDoesNotStallAndInfinitePositivePressureCatchesUp()
    {
        var ordinary = new AdaptiveTextReveal(new string('x', 100));
        var invalid = new AdaptiveTextReveal(ordinary.FullText);
        ordinary.Advance(TimeSpan.FromMilliseconds(100));
        invalid.Advance(TimeSpan.FromMilliseconds(100), -100, double.NaN);
        Assert.Equal(ordinary.VisibleText, invalid.VisibleText);

        invalid.Advance(TimeSpan.FromMilliseconds(110), activityPerSecond: double.PositiveInfinity);
        Assert.True(invalid.IsComplete);

        var negative = new AdaptiveTextReveal(ordinary.FullText);
        negative.Advance(TimeSpan.FromMilliseconds(800), activityPerSecond: double.NegativeInfinity);
        Assert.True(negative.IsComplete);
    }

    [Fact]
    public void EmptyAndSingleTextElementNeedNoArtificialWait()
    {
        var empty = new AdaptiveTextReveal(string.Empty);
        Assert.True(empty.IsComplete);
        Assert.False(empty.Complete());
        var emoji = new AdaptiveTextReveal("👩🏽‍💻");
        Assert.True(emoji.IsComplete);
        Assert.Equal("👩🏽‍💻", emoji.VisibleText);
    }

    [Fact]
    public void NullTextAndNegativeDurationAreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => new AdaptiveTextReveal(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AdaptiveTextReveal("text", TimeSpan.FromTicks(-1)));
    }
}
