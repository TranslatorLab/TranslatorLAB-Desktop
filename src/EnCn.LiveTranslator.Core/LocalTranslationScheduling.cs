namespace EnCn.LiveTranslator.App;

/// <summary>Local inference shares normal admission, with a deeper route and shorter delivery cycle.</summary>
internal static class LocalTranslationScheduling
{
    internal const int Ahead = 120;
    internal const int FocusedCapacity = 32; // Leave half the runtime slots available for the visible screen.
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(50);
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    internal static readonly TimeSpan CacheSaveDelay = TimeSpan.FromMilliseconds(60);
    internal static bool IsLocal(AppSettings settings) => settings.PrimaryTranslationEngine == "offline";
    internal static int TextHorizon(AppSettings settings) => IsLocal(settings) ? Ahead : RuntimeRouteBufferWindow.MaximumAhead;

    // HY already keeps four native slots busy. Short batches bound the time a new
    // visible sentence waits behind prediction.
    internal static int BatchSize(AppSettings settings, TranslationCoordinator.RequestPriority priority) =>
        4;
}
