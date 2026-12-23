namespace TranslatorLab.App;

// The viewport and window coordinates are device pixels. Only the WinUI
// measurements use DIPs. Keep them separate on high-DPI portrait displays.
internal readonly record struct Dlss5ToastLayout(int Width, int Inset, int AvailableHeight, double Scale)
{
    internal const int HoldMs = 2500;
    internal const int ErrorHoldMs = 5500;
    private double Growth => Math.Clamp((Width / Scale - 165) / 65, 0, 1);
    internal double Stripe => Growth < .4 ? 2 : 3;
    internal double IconWidth => Math.Round(18 + 10 * Growth);
    internal double IconColumn => Math.Round(32 + 20 * Growth);
    internal double TitleSize => Math.Round(11 + 4 * Growth);
    internal double ReasonSize => Math.Round(10.5 + 2 * Growth, 1);
    internal double RightPadding => Math.Round(7 + 8 * Growth);
    internal double Padding => Math.Round(6 + 4 * Growth);
    internal double TextWidth => Math.Max(1, Math.Floor(Width / Scale) - Stripe - IconColumn - RightPadding - 1);
    internal double Spacing => Math.Round(2 + 2 * Growth);
    internal double MinimumHeight => Math.Round(32 + 20 * Growth);

    internal static Dlss5ToastLayout ForViewport(int width, int height, double scale)
    {
        scale = double.IsFinite(scale) ? Math.Clamp(scale, .5, 8) : 1;
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var shorter = Math.Min(width, height);
        var inset = (int)Math.Round(Math.Min(20 * scale, shorter * .02));
        var limit = width * (width < height ? .44 : .32);
        var preferred = Math.Clamp(Math.Min(limit, shorter * .46), 125 * scale, 230 * scale);
        var pixels = Math.Max(1, Math.Min(width - 2 * inset, (int)Math.Floor(preferred)));
        return new(pixels, inset, Math.Max(1, height - 2 * inset), scale);
    }

    internal int Height(double contentHeight)
    {
        var desired = double.IsFinite(contentHeight) ? contentHeight : MinimumHeight;
        return Math.Min(AvailableHeight, (int)Math.Ceiling(Math.Clamp(desired, MinimumHeight, 280) * Scale));
    }
}

// Reveal is the visible fraction of the window, measured from the right.
// Band is the accent fill above the fixed left stripe. Only icon/text fade.
internal readonly record struct Dlss5ToastFrame(double Reveal, double Band, double Opacity)
{
    internal static readonly Dlss5ToastFrame Hidden = new(0, 1, 0);
    internal static readonly Dlss5ToastFrame Shown = new(1, 0, 1);
    internal const int ExitMs = 390;

    // A replacement can reverse an exit at any point. Resume from the current
    // frame, skipping completed stages and keeping their visual state.
    private double RevealMs => 140 * (1 - Reveal);
    private double UncoverMs => 250 * Band;
    private double FadeMs => 170 * (1 - Opacity);
    private double FadeStartMs => RevealMs + Math.Max(0, UncoverMs - 20);
    internal double EnterMs => Math.Max(RevealMs + UncoverMs, FadeStartMs + FadeMs);

    internal Dlss5ToastFrame Enter(double elapsedMs)
    {
        if (elapsedMs <= 0) return this;
        if (elapsedMs >= EnterMs) return Shown;
        var remaining = 1 - Progress(elapsedMs, RevealMs);
        return new(1 - (1 - Reveal) * remaining * remaining * remaining,
            Band * (1 - Smooth(Progress(elapsedMs - RevealMs, UncoverMs))),
            Opacity + (1 - Opacity) * Smooth(Progress(elapsedMs - FadeStartMs, FadeMs)));
    }

    internal static Dlss5ToastFrame Exit(double elapsedMs)
    {
        var retract = Progress(elapsedMs - 250, ExitMs - 250);
        return new(1 - retract * retract * retract,
            Smooth(Progress(elapsedMs - 70, 180)), 1 - Smooth(Progress(elapsedMs, 70)));
    }

    private static double Progress(double elapsed, double duration) =>
        duration <= 0 ? 1 : Math.Clamp(elapsed / duration, 0, 1);

    private static double Smooth(double t) => t * t * (3 - 2 * t);
}
