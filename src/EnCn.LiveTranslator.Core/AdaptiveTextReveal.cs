using System.Globalization;

namespace EnCn.LiveTranslator.App;

/// <summary>
/// Reveals an already complete display string. The caller supplies cumulative
/// elapsed time and display pressure; this object does no scheduling or I/O.
/// Keep it with its UI row, independently of translation delivery or persistence.
/// </summary>
internal sealed class AdaptiveTextReveal
{
    private const int ImmediateUtf16Length = 4096;
    private const int ImmediateTextElements = 900;
    private const int LongTextElements = 280;
    private const int ImmediateBacklog = 12;
    private const double ImmediateActivityPerSecond = 30;
    private static readonly long HardMaximumTicks = TimeSpan.FromMilliseconds(800).Ticks;
    private static readonly long MinimumUsefulAnimationTicks = TimeSpan.FromMilliseconds(40).Ticks;
    private readonly int[] _elementStarts;
    private readonly long _baseDurationTicks;
    private long _durationTicks;
    private long _greatestElapsedTicks;
    private int _visibleElements;

    public AdaptiveTextReveal(string fullText, TimeSpan? maximumDuration = null)
    {
        ArgumentNullException.ThrowIfNull(fullText);
        if (maximumDuration is { Ticks: < 0 }) throw new ArgumentOutOfRangeException(nameof(maximumDuration));
        FullText = fullText;
        VisibleText = string.Empty;
        var maximumTicks = Math.Min(maximumDuration?.Ticks ?? HardMaximumTicks, HardMaximumTicks);

        // Very large log entries bypass segmentation and copying altogether.
        if (fullText.Length == 0 || fullText.Length >= ImmediateUtf16Length || maximumTicks == 0)
        {
            _elementStarts = [];
            Complete();
            return;
        }

        _elementStarts = StringInfo.ParseCombiningCharacters(fullText);
        var count = _elementStarts.Length;
        var seconds = count >= LongTextElements ? .2 : Math.Clamp(.16 + count / 100d, .2, .8);
        _baseDurationTicks = _durationTicks = Math.Min(TimeSpan.FromSeconds(seconds).Ticks, maximumTicks);
        if (count >= ImmediateTextElements || _durationTicks <= MinimumUsefulAnimationTicks)
        {
            Complete();
            return;
        }

        // Show one complete text element immediately instead of flashing an empty row.
        RevealElements(1);
    }

    public string FullText { get; }
    public string VisibleText { get; private set; }
    public bool IsComplete { get; private set; }

    /// <summary>
    /// elapsedSinceStart is cumulative time since this row began appearing,
    /// backlog counts other rows awaiting display, and activityPerSecond is the
    /// recent incoming display-event rate. Returns whether VisibleText changed.
    /// Decreasing/negative time cannot retract text; pressure only shortens delay.
    /// </summary>
    public bool Advance(TimeSpan elapsedSinceStart, int backlog = 0, double activityPerSecond = 0)
    {
        if (IsComplete) return false;
        _greatestElapsedTicks = Math.Max(_greatestElapsedTicks, Math.Max(0, elapsedSinceStart.Ticks));
        backlog = Math.Max(0, backlog);
        if (backlog >= ImmediateBacklog || activityPerSecond >= ImmediateActivityPerSecond)
            return Complete();
        if (!double.IsFinite(activityPerSecond) || activityPerSecond < 0) activityPerSecond = 0;

        var pressure = Math.Max(backlog * .6, Math.Max(0, activityPerSecond - 2) / 4);
        var acceleratedTicks = (long)(_baseDurationTicks / (1 + pressure));
        _durationTicks = Math.Min(_durationTicks, acceleratedTicks);
        if (_durationTicks <= MinimumUsefulAnimationTicks || _greatestElapsedTicks >= _durationTicks)
            return Complete();

        var progress = _greatestElapsedTicks / (double)_durationTicks;
        var visible = 1 + (int)Math.Floor((_elementStarts.Length - 1) * progress);
        return RevealElements(Math.Max(_visibleElements, visible));
    }

    /// <summary>Immediately exposes the original complete string; safe to repeat.</summary>
    public bool Complete()
    {
        var changed = !string.Equals(VisibleText, FullText, StringComparison.Ordinal);
        VisibleText = FullText;
        _visibleElements = _elementStarts.Length;
        IsComplete = true;
        return changed;
    }

    private bool RevealElements(int count)
    {
        if (count >= _elementStarts.Length) return Complete();
        if (count <= _visibleElements) return false;
        _visibleElements = count;
        VisibleText = FullText[.._elementStarts[count]];
        return true;
    }
}
