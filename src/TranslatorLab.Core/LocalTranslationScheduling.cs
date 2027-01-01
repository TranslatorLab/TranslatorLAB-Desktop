namespace TranslatorLab.App;

/// <summary>Local inference shares normal admission, with a deeper route and shorter delivery cycle.</summary>
internal static class LocalTranslationScheduling
{
    internal const int Ahead = 120;
    internal const int FocusedCapacity = 32; // Leave half the runtime slots available for the visible screen.
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(50);
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    internal static readonly TimeSpan CacheSaveDelay = TimeSpan.FromMilliseconds(60);
    internal static bool IsLocal(AppSettings settings) => settings.SessionAdapter == null && settings.PrimaryTranslationEngine == "offline";
    internal static int TextHorizon(AppSettings settings) => IsLocal(settings) ? Ahead : RuntimeRouteBufferWindow.MaximumAhead;

    // Only unstructured UI queues use this limit. Story requests bypass
    // these queues and submit the complete script unit to the model.
    internal static int BatchSize(AppSettings settings, TranslationCoordinator.RequestPriority priority) =>
        priority == TranslationCoordinator.RequestPriority.Lookahead ? 4 : 30;
}
