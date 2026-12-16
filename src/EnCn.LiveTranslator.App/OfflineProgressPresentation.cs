namespace EnCn.LiveTranslator.App;

internal sealed record OfflineProgressPresentation(bool Enabled, bool IsScanning,
    bool PrioritizingLiveText, int RemainingLines, bool OfflineOnly)
{
    internal string? Phase => !Enabled && OfflineOnly ? "离线已暂停" : IsScanning ? "离线扫描中" : !Enabled
        ? null
        : PrioritizingLiveText ? "当前游戏优先" : OfflineOnly ? "后台连续翻译" : "当前位置续译";

    internal string Hint => !Enabled && OfflineOnly ? "离线翻译已暂停；已有译文保留，可恢复或启动游戏。"
        : IsScanning ? OfflineOnly ? "正在扫描全项目文本；已有译文优先载入，不启动游戏。"
            : "正在扫描全项目文本；当前游戏文本优先处理。"
        : !OfflineOnly ? "当前游戏片段优先，按当前位置接着续译；退出游戏后继续全项目翻译。"
        : "后台持续翻译剩余 {0:N0} 行；可随时启动游戏，当前文本将优先。";
}
