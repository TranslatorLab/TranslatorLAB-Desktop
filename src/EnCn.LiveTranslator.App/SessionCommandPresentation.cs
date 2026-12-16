namespace EnCn.LiveTranslator.App;

/// <summary>Command availability for one owned session, independent of WinUI or model execution.</summary>
internal sealed record SessionCommandPresentation(
    bool LaunchVisible, bool LaunchEnabled, bool StopVisible, bool OfflineEnabled, string OfflineLabel)
{
    internal static SessionCommandPresentation Create(bool hasProject, bool idle, bool starting,
        bool stopping, bool offlineOnly, bool offlineEnabled, bool attachingLive,
        bool sameProject, bool offlineStartup, bool blocked)
    {
        var launchVisible = idle || offlineOnly;
        return new(launchVisible,
            hasProject && !blocked && !attachingLive && (idle || offlineOnly && sameProject),
            !idle && !offlineStartup,
            !blocked && !stopping && !attachingLive && (idle && hasProject || offlineStartup || !starting && !idle && sameProject),
            offlineStartup ? "取消离线启动" : offlineEnabled ? "暂停离线" : "离线翻译");
    }
}
