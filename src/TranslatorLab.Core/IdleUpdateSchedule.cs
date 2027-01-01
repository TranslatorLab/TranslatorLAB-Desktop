namespace TranslatorLab.App;

// Called on the UI thread with monotonic elapsed time. Polling the local
// activity flags is cheap. Network and component refreshes have separate clocks.
internal sealed class IdleUpdateSchedule
{
    internal static readonly TimeSpan ActivityPoll = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Period = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MinimumSpacing = TimeSpan.FromSeconds(30);
    private TimeSpan nextRelease, nextComponents, earliestIdleCheck;
    private bool reconsiderSeen;

    internal readonly record struct Check(bool RefreshComponents, bool ReconsiderSeen);

    internal void Request(bool justEnabledInstall = false)
    {
        nextRelease = TimeSpan.Zero;
        reconsiderSeen |= justEnabledInstall;
    }

    internal Check? Poll(TimeSpan now, bool enabled, bool idle)
    {
        if (!enabled)
        {
            nextRelease = TimeSpan.Zero;
            reconsiderSeen = false;
            return null;
        }
        if (!idle)
        {
            // A busy tick must never consume a scheduled check. Limit quick
            // busy/idle transitions (e.g. file pickers) to one request per 30s.
            if (nextRelease > earliestIdleCheck) nextRelease = earliestIdleCheck;
            return null;
        }
        if (now < nextRelease) return null;

        var check = new Check(now >= nextComponents, reconsiderSeen);
        reconsiderSeen = false;
        earliestIdleCheck = now + MinimumSpacing;
        nextRelease = now + Period;
        if (check.RefreshComponents)
            nextComponents = now + TimeSpan.FromMinutes(Random.Shared.Next(30, 61));
        return check;
    }

    internal static bool AllowsAutomaticInstall(bool checksEnabled, bool installEnabled, bool idle,
        bool seen, bool reconsider, bool rolledBack) =>
        checksEnabled && installEnabled && idle && (!seen || reconsider) && !rolledBack;
}
