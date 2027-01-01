namespace TranslatorLab.App;

internal sealed record OfflineProgressPresentation(bool Enabled, bool IsScanning,
    bool PrioritizingLiveText, int RemainingLines, bool OfflineOnly, bool IsFinished = true)
{
    // Counts may reach the total before the final cache flush has settled.
    internal bool CanShowCompletion => !OfflineOnly || Enabled && IsFinished;

    // A manual queue can grow when another game is prioritized. Show only a
    // category in the sidebar. The exception may contain a user's local path.
    internal static string? SingleOpenFailureLabel(bool manual, int total, OfflineProjectResult[] results)
    {
        if (!manual || total != 1 || results is not [{ Outcome: OfflineProjectOutcome.Failed } result])
            return null;
        return result.FaultStage switch
        {
            OfflineFaultStage.Open => "无法打开游戏项目",
            OfflineFaultStage.MissingGame or OfflineFaultStage.LiveOnly or OfflineFaultStage.UnityCrashHandler
                => FaultLabel(result.FaultStage),
            _ => null
        };
    }

    internal static string FaultLabel(OfflineFaultStage? stage) => stage switch
    {
        OfflineFaultStage.MissingGame => "找不到已登记的游戏文件，请检查项目路径",
        OfflineFaultStage.LiveOnly => "当前版本或语言仅支持游戏内翻译",
        OfflineFaultStage.UnityCrashHandler => "选中的是 Unity 崩溃报告工具，请选择游戏主程序",
        OfflineFaultStage.Scan => "离线文本扫描失败",
        OfflineFaultStage.Translate => "离线翻译失败",
        OfflineFaultStage.Save => "离线译文保存失败",
        _ => "需要处理"
    };

    internal string? Phase => !Enabled && OfflineOnly ? "离线已暂停" : IsScanning ? "离线扫描中" : !Enabled
        ? null
        : PrioritizingLiveText ? "当前游戏优先" : OfflineOnly ? "后台连续翻译" : "当前位置续译";

    internal string Hint => !Enabled && OfflineOnly ? "离线翻译已暂停；已有译文保留，可恢复或启动游戏。"
        : IsScanning ? OfflineOnly ? "正在扫描全项目文本；已有译文优先载入，不启动游戏。"
            : "正在扫描全项目文本；当前游戏文本优先处理。"
        : !OfflineOnly ? "当前游戏片段优先，按当前位置接着续译；退出游戏后继续全项目翻译。"
        : "后台持续翻译剩余 {0:N0} 行；可随时启动游戏，当前文本将优先。";
}

internal sealed record ProgressPanelMemory(TranslationProgressSnapshot Progress,
    OfflineFailureSummary? Failure = null, bool Retried = false,
    TranslationGroupsSnapshot? Groups = null, TranslationGroupDetails? Details = null,
    OfflineFaultStage? FaultStage = null);

// Counts, bounded chapter previews and failure summaries are small. Keep them
// for a full library pass even after the much larger line readers are evicted.
// UI-thread only. Refreshing a project makes its details most recent.
internal sealed class ProgressPanelHistory
{
    private const int DetailLimit = 16;
    private const long DetailBudget = 128L * 1024 * 1024;
    private readonly Dictionary<string, ProgressPanelMemory> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _recent = new();

    internal IEnumerable<string> Keys => _entries.Keys;
    internal bool TryGetValue(string key, out ProgressPanelMemory value) => _entries.TryGetValue(key, out value!);

    internal void Remove(string key)
    {
        if (_entries.Remove(key)) _recent.Remove(key);
    }

    internal void Remember(string key, ProgressPanelMemory value, string? foreground = null)
    {
        if (_entries.ContainsKey(key)) _recent.Remove(key);
        _entries[key] = value;
        _recent.AddFirst(key);
        if (_recent.Count > GameProjectStore.MaximumProjects)
        {
            var oldest = _recent.Last!;
            Remove(oldest.Value == foreground ? oldest.Previous!.Value : oldest.Value);
        }

        // Readers for the active owner and current item remain usable even
        // when a single catalog itself exceeds the retained history budget.
        long bytes = 0;
        int count = 0;
        void Reserve(TranslationGroupDetails? reader)
        {
            if (reader == null) return;
            bytes += reader.EstimatedBytes;
            count++;
        }
        Reserve(value.Details);
        if (foreground != null && foreground != key && _entries.TryGetValue(foreground, out var active))
            Reserve(active.Details);
        foreach (var id in _recent)
        {
            if (id == key || id == foreground || _entries[id].Details is not { } details) continue;
            if (count >= DetailLimit || details.EstimatedBytes > DetailBudget - bytes)
                _entries[id] = _entries[id] with { Details = null };
            else Reserve(details);
        }
    }
}
