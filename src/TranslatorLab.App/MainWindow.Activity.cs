using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace TranslatorLab.App;

public sealed class ActivityRow : INotifyPropertyChanged
{
    private string? _displayBody;
    public event PropertyChangedEventHandler? PropertyChanged;
    // Body remains complete for searching/copying and for the service panel.
    public string DisplayBody => _displayBody ?? Body;
    internal void SetDisplayBody(string text)
    {
        if (DisplayBody == text) return;
        _displayBody = text;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayBody)));
    }
    public string Key { get; init; } = string.Empty;
    public string Time { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Body { get; init; } = string.Empty;
    public string Metadata { get; init; } = string.Empty;
    public string Event { get; init; } = string.Empty;
    public string Provider { get; init; } = string.Empty;
    public string SummaryMetadata { get; init; } = string.Empty;
    public bool IsServiceActivity => Event.StartsWith("provider_", StringComparison.Ordinal) || Category is "Request" or "FastTranslation" or "Refinement";
    public string Category { get; init; } = string.Empty;
    public string Glyph { get; init; } = "\uE946";
    internal string? TimelineSessionKey { get; init; }
    internal long? TimelineSequence { get; init; }
    internal DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    internal string? ObservationKey { get; init; }
    public Visibility BodyVisibility => Body.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility MetadataVisibility => Metadata.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    internal static ActivityRow FromEntry(TranslationActivityEntry entry)
    {
        var body = entry.Translation is not null
            ? entry.Translation + (entry.Text is not null && entry.Text != entry.Translation ? "\n原文  " + entry.Text : string.Empty)
            : entry.Text ?? entry.Detail ?? string.Empty;
        if (body.Length > 6_000) body = Clip(body, 6_000) + "\n…更多内容见时间线文件";
        var category = entry.Event == "translation_ack" && entry.Outcome == "failed"
            ? TranslationActivityCategory.Failure : entry.Category;
        var title = entry.Event == "translation_ack" ? entry.Outcome switch
        {
            "applied" => "游戏已应用译文",
            "unbound" => "游戏控件已离场或未绑定",
            "failed" => "游戏应用译文失败",
            _ => entry.Title,
        } : entry.Title;
        var sessionKey = CompactKey(entry.SessionId);
        var metadata = new List<string>
        {
            entry.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Clip(entry.Event, 128),
        };
        if (!string.IsNullOrWhiteSpace(entry.Provider)) metadata.Add(Clip(entry.Provider, 192));
        if (!string.IsNullOrWhiteSpace(entry.Quality)) metadata.Add(Clip(entry.Quality, 48));
        if (!string.IsNullOrWhiteSpace(entry.Outcome)) metadata.Add("结果 " + Clip(entry.Outcome, 128));
        if (entry.BatchNumber is not null) metadata.Add("batch #" + entry.BatchNumber);
        if (entry.DurationMs is not null) metadata.Add(DurationLabel(entry.Event) + " " + entry.DurationMs + " ms");
        if (entry.TraceId is not null) metadata.Add("trace " + entry.TraceId[..Math.Min(12, entry.TraceId.Length)]);
        if (!string.IsNullOrWhiteSpace(entry.Detail) && entry.Detail != body) metadata.Add(Clip(entry.Detail, 768));
        return new ActivityRow
        {
            Key = sessionKey + ":" + entry.Sequence.ToString(CultureInfo.InvariantCulture),
            Time = entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff"),
            Title = Clip(title, 256),
            Body = body,
            Metadata = Clip(string.Join("  ·  ", metadata), 1_600),
            Event = entry.Event,
            Provider = entry.Provider ?? string.Empty,
            SummaryMetadata = string.Join("  ·  ", new[] { entry.Provider, entry.DurationMs is null ? null : DurationLabel(entry.Event) + " " + entry.DurationMs + " ms" }.Where(value => !string.IsNullOrEmpty(value))),
            Category = category.ToString(),
            TimelineSessionKey = sessionKey,
            TimelineSequence = entry.Sequence,
            TimestampUtc = entry.TimestampUtc,
            ObservationKey = ObservationKeyFor(entry),
            Glyph = category switch
            {
                TranslationActivityCategory.FastTranslation => "\uE945",
                TranslationActivityCategory.Refinement => "\uE73E",
                TranslationActivityCategory.Request => "\uE768",
                TranslationActivityCategory.Failure => "\uE7BA",
                TranslationActivityCategory.Cache => "\uE8B7",
                TranslationActivityCategory.Capture => "\uE8F2",
                TranslationActivityCategory.Delivery => "\uE72A",
                _ => "\uE946",
            },
        };
    }

    private static string? ObservationKeyFor(TranslationActivityEntry entry)
    {
        if (entry.Event is not ("capture" or "request_received" or "cache_hit" or "queue_joined" or "translation_ack")
            || entry.Outcome == "failed") return null;
        // Ignore changing trace IDs and timestamps while preserving actual source,
        // context and result changes. Only observational repeats are coalesced.
        string?[] fields = [entry.Event, entry.Kind, entry.Context, entry.Text, entry.Translation, entry.Provider, entry.Outcome];
        var identity = string.Concat(fields.Select(value => (value?.Length ?? 0).ToString(CultureInfo.InvariantCulture) + ":" + value));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static string DurationLabel(string eventName) => eventName switch
    {
        "provider_item_result" => "批次起算",
        "provider_request_complete" or "provider_progress" => "本次尝试",
        "cache_publish" => "接收起算",
        "translation_sent" => "接收至发送",
        "translation_ack" => "发送至回执",
        _ => "记录耗时",
    };

    // Timeline rows normally have short generated IDs. Hash unusually large
    // IDs without losing stable deduplication or retaining the whole raw field.
    internal static string CompactKey(string value) => value.Length <= 160 ? value
        : "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string Clip(string value, int limit)
    {
        if (value.Length <= limit) return value;
        if (char.IsHighSurrogate(value[limit - 1])) limit--;
        return value[..limit] + "…";
    }
}

public partial class MainWindow
{
    private const int MaximumActivityRows = TranslationTimeline.DefaultMaximumEntries;
    private const int MaximumRememberedProjects = 6;
    private const int MaximumRememberedSessions = 64;
    private sealed class ActivityBuffer
    {
        public List<ActivityRow> Rows { get; } = [];
        public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> LastSequences { get; } = new(StringComparer.Ordinal);
        public Queue<string> SessionOrder { get; } = new();
        public HashSet<string> ObservationKeys { get; } = new(StringComparer.Ordinal);
        public Queue<string> ObservationOrder { get; } = new();
        public DateTime LastViewed { get; set; } = DateTime.UtcNow;
    }

    private readonly ObservableCollection<ActivityRow> _visibleActivity = [];
    private readonly Dictionary<string, ActivityBuffer> _projectActivity = new(StringComparer.Ordinal);
    private DispatcherTimer? _activityTimer;
    private TranslationActivityReader? _activityReader;
    private CancellationTokenSource? _activityReadCancellation;
    private Task _activityReaderCleanup = Task.CompletedTask;
    private long _activityViewGeneration;
    private bool _activityPollBusy;
    private LogViewportFollower? _activityViewportFollower;
    private PointerEventHandler? _activityScrollbarHandler;
    private PointerEventHandler? _activityWheelHandler;
    private KeyEventHandler? _activityKeyHandler;
    private bool _activityReady;
    private bool _activityTruncated;
    private int _activitySkippedLines;

    private void InitializeActivityWorkspace()
    {
        GroupProgressList.SizeChanged += (_, _) => ResizeComparison();
        GroupProgressList.ItemsSource = _chapterRows;
        ActivityList.ItemsSource = _visibleActivity;
        _activityViewportFollower = new LogViewportFollower(ActivityList,
            () => _activityReady && !_windowClosed && !_closingRequested
                && FollowLogToggle.IsChecked == true && _visibleActivity.Count > 0);
        _activityTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _activityTimer.Tick += ActivityTimerTick;
        _activityWheelHandler = ActivityPointerWheelChanged;
        _activityKeyHandler = ActivityKeyDown;
        ActivityList.AddHandler(UIElement.PointerWheelChangedEvent, _activityWheelHandler, true);
        ActivityList.AddHandler(UIElement.KeyDownEvent, _activityKeyHandler, true);
        _activityScrollbarHandler = ActivityScrollbarPressed;
        ActivityList.AddHandler(UIElement.PointerPressedEvent, _activityScrollbarHandler, true);
        _activityReady = true;
        InitializeRuntimeUi();
        InitializeActivityStreaming();
        InitializeServiceWorkspace();
        InitializeLogRetention();
    }

    private ActivityBuffer ActivityFor(string projectId)
    {
        if (_projectActivity.TryGetValue(projectId, out var existing)) return existing;
        while (_projectActivity.Count >= MaximumRememberedProjects)
        {
            var removable = _projectActivity.Where(pair => pair.Key != _selectedProject?.Id && pair.Key != _runningProjectId)
                .OrderBy(pair => pair.Value.LastViewed).FirstOrDefault();
            if (removable.Key is null) break;
            _projectActivity.Remove(removable.Key);
        }
        var buffer = new ActivityBuffer();
        _projectActivity.Add(projectId, buffer);
        return buffer;
    }

    private async Task OpenProjectActivityAsync(GameProject project)
    {
        if (!_activityReady || _windowClosed || _closingRequested) return;
        var generation = ++_activityViewGeneration;
        _activityTimer?.Stop();
        var oldReader = _activityReader;
        var oldCancellation = _activityReadCancellation;
        _activityReader = null;
        _activityReadCancellation = null;
        oldCancellation?.Cancel();
        _activityReaderCleanup = Task.WhenAll(_activityReaderCleanup, DisposeActivityReaderAsync(oldReader, oldCancellation));
        ActivityFor(project.Id).LastViewed = DateTime.UtcNow;
        _activityTruncated = false;
        _activitySkippedLines = 0;
        RebuildVisibleActivity();
        ActivityReaderStatusTextBlock.Text = _previewMode
            ? "界面预览 · 示例记录，不连接游戏或翻译服务"
            : "正在读取此项目的最近运行记录…";
        await _activityReaderCleanup;
        if (generation != _activityViewGeneration || _selectedProject?.Id != project.Id || _windowClosed || _closingRequested) return;
        if (_previewMode) return;
        try
        {
            var directory = Path.GetDirectoryName(project.ExecutablePath)
                ?? throw new InvalidOperationException("无法确定游戏项目目录。");
            var activityDirectory = GameLibrary.Current(project.ExecutablePath);
            if (activityDirectory == null && GameLibrary.IsFreshInstallation(project.ExecutablePath))
            {
                ActivityReaderStatusTextBlock.Text = "";
                return;
            }
            activityDirectory ??= Path.Combine(directory, "LiveTranslatorData");
            _activityReader = new TranslationActivityReader(Path.Combine(activityDirectory, "translation-timeline.jsonl"));
            _activityReadCancellation = new CancellationTokenSource();
            _activityTimer?.Start();
            await PollProjectActivityAsync();
        }
        catch (Exception exception)
        {
            if (generation == _activityViewGeneration && !_windowClosed)
                ActivityReaderStatusTextBlock.Text = "无法读取运行记录：" + exception.Message;
        }
    }

    private async void ActivityTimerTick(object? sender, object args) => await PollProjectActivityAsync();

    private async Task PollProjectActivityAsync()
    {
        if (_activityPollBusy || _activityLogCleanupBusy || _activityReader is null || _selectedProject is null || _windowClosed || _closingRequested) return;
        var reader = _activityReader;
        var projectId = _selectedProject.Id;
        var generation = _activityViewGeneration;
        var logGeneration = _activityLogGeneration;
        var token = _activityReadCancellation?.Token ?? CancellationToken.None;
        _activityPollBusy = true;
        try
        {
            var batch = await reader.ReadAvailableAsync(token);
            if (generation != _activityViewGeneration || logGeneration != _activityLogGeneration || !ReferenceEquals(reader, _activityReader)
                || _selectedProject?.Id != projectId || _windowClosed || _closingRequested) return;
            _activityTruncated |= batch.HistoryTruncated;
            _activitySkippedLines = (int)Math.Min(int.MaxValue, (long)_activitySkippedLines + batch.SkippedLines);
            AddProjectActivity(projectId, batch.Entries.Select(ActivityRow.FromEntry));
            var status = batch.Error is not null ? "日志读取暂不可用，将重试：" + batch.Error
                : !batch.FileAvailable ? "此项目暂无时间线。开始翻译后，记录会自动出现在这里。"
                : batch.HasMore ? "正在载入最近记录…"
                : UiText("已显示最近 {0} 条 · 日志每 300 条轮换", ActivityFor(projectId).Rows.Count);
            if (_activityTruncated) status += " · 已从近期位置读取";
            if (_activitySkippedLines > 0) status += " · 有 " + _activitySkippedLines + " 条日志记录未能显示";
            ActivityReaderStatusTextBlock.Text = UiText(status);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception exception)
        {
            if (generation == _activityViewGeneration && logGeneration == _activityLogGeneration && !_windowClosed && !_closingRequested)
                ActivityReaderStatusTextBlock.Text = "读取记录失败，将重试：" + exception.Message;
        }
        finally { _activityPollBusy = false; }
    }

    private void AddProjectActivity(string projectId, IEnumerable<ActivityRow> rows)
    {
        var buffer = ActivityFor(projectId);
        var selected = _selectedProject?.Id == projectId;
        var added = 0;
        foreach (var row in rows)
        {
            if (row.TimestampUtc < _activityLogCutoffUtc) continue;
            if (row.TimelineSessionKey is { } session && row.TimelineSequence is { } sequence)
            {
                if (buffer.LastSequences.TryGetValue(session, out var previous) && sequence <= previous) continue;
                if (!buffer.LastSequences.ContainsKey(session))
                {
                    while (buffer.SessionOrder.Count >= MaximumRememberedSessions)
                        buffer.LastSequences.Remove(buffer.SessionOrder.Dequeue());
                    buffer.SessionOrder.Enqueue(session);
                }
                buffer.LastSequences[session] = sequence;
            }
            if (ProviderHealthPresentation.IsObservationNoise(row.Event, row.Category)) continue;
            if (row.ObservationKey is { } observation)
            {
                if (!buffer.ObservationKeys.Add(observation)) continue;
                buffer.ObservationOrder.Enqueue(observation);
                while (buffer.ObservationOrder.Count > MaximumActivityRows)
                    buffer.ObservationKeys.Remove(buffer.ObservationOrder.Dequeue());
            }
            if (!buffer.Keys.Add(row.Key)) continue;
            buffer.Rows.Add(row);
            if (buffer.Rows.Count > MaximumActivityRows)
            {
                buffer.Keys.Remove(buffer.Rows[0].Key);
                buffer.Rows.RemoveAt(0);
            }
            added++;
        }
        if (!selected || added == 0) return;
        // Keep the bounded log and service panel current without scheduling
        // list animations for the hidden activity tab.
        if (ActivityLogView.Visibility == Visibility.Visible) ScheduleActivityPresentation(added);
        else RefreshServiceActivities();
    }

    private void AppendSessionActivity(string message)
    {
        if (!_activityReady || _previewMode) return;
        var projectId = _runningProjectId ?? _selectedProject?.Id;
        if (projectId is null) return;
        AddProjectActivity(projectId, [new ActivityRow
        {
            Key = "ui:" + Guid.NewGuid().ToString("N"),
            Time = DateTimeOffset.Now.ToString("HH:mm:ss.fff"),
            Title = message.Contains("失败", StringComparison.Ordinal) ? "会话异常" : "会话状态",
            Body = message.Length > 6_000 ? message[..6_000] : message,
            Category = message.Contains("失败", StringComparison.Ordinal) ? "Failure" : "Lifecycle",
            Metadata = "session_status",
        }]);
    }

    private bool MatchesActivityFilter(ActivityRow row)
    {
        if (ProviderHealthPresentation.IsObservationNoise(row.Event, row.Category)) return false;
        var filter = SelectedTag(ActivityFilterComboBox, "all");
        if (filter == "error" && row.Category != "Failure") return false;
        if (filter == "translation" && row.Category is not ("Capture" or "Request" or "FastTranslation" or "Refinement")) return false;
        var query = ActivitySearchTextBox.Text.Trim();
        return query.Length == 0 || row.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.Body.Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.Metadata.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void ActivityFilterChanged(object sender, object args)
    {
        if (_activityReady) RebuildVisibleActivity();
    }

    private void RebuildVisibleActivity()
    {
        CompleteActivityReveals();
        _activityRowsDirty = false;
        _visibleActivity.Clear();
        if (_selectedProject is not null && _projectActivity.TryGetValue(_selectedProject.Id, out var buffer))
            foreach (var row in buffer.Rows.Where(MatchesActivityFilter))
            {
                row.SetDisplayBody(row.Body);
                _visibleActivity.Add(row);
            }
        UpdateActivityEmptyState();
        RefreshServiceActivities();
        FollowLatestActivity();
    }

    private void UpdateActivityEmptyState()
    {
        EmptyActivityPanel.Visibility = _visibleActivity.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyActivityTitle.Text = UiText(_selectedProject is null ? "从一个游戏开始" : "等待新的记录");
        EmptyActivityDescription.Text = UiText(_selectedProject is null
            ? "添加游戏项目后，原文、HY 译文与缓冲记录会按时间出现在这里。"
            : ActivitySearchTextBox.Text.Length > 0 || SelectedTag(ActivityFilterComboBox, "all") != "all"
                ? "当前筛选没有匹配记录。可以修改关键词或切换为全部记录。"
                : "此处显示最近 300 条活动；日志按条数轮换并保留上一段，译文与进度保留。");
    }

    private void ActivityListLoaded(object sender, RoutedEventArgs args) => FollowLatestActivity();
    private void FollowLogChanged(object sender, RoutedEventArgs args)
    {
        if (_activityReady)
        {
            if (FollowLogToggle.IsChecked != true) CompleteActivityReveals();
            FollowLatestActivity();
        }
    }
    private void ActivityPointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (args.GetCurrentPoint(ActivityList).Properties.MouseWheelDelta > 0) FollowLogToggle.IsChecked = false;
    }
    private void ActivityKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.Home or Windows.System.VirtualKey.Up)
            FollowLogToggle.IsChecked = false;
    }

    private void ActivityScrollbarPressed(object sender, PointerRoutedEventArgs args)
    {
        if (IsLogScrollbar(args.OriginalSource, ActivityList)) FollowLogToggle.IsChecked = false;
    }

    private static bool IsLogScrollbar(object source, ListView list)
    {
        for (var current = source as DependencyObject; current is not null && !ReferenceEquals(current, list);
            current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
            if (current is Microsoft.UI.Xaml.Controls.Primitives.ScrollBar) return true;
        return false;
    }

    private void FollowLatestActivity()
    {
        _activityViewportFollower?.RequestFollow();
    }

    private static async Task DisposeActivityReaderAsync(TranslationActivityReader? reader, CancellationTokenSource? cancellation)
    {
        try { if (reader is not null) await reader.DisposeAsync(); }
        finally { cancellation?.Dispose(); }
    }

    private async Task ShutdownActivityAsync()
    {
        _activityReady = false;
        _serviceReady = false;
        _activityViewportFollower?.Dispose();
        _serviceViewportFollower?.Dispose();
        StopLogRetention();
        StopRuntimeUi();
        StopActivityStreaming();
        _serviceStateTimer?.Stop();
        if (_serviceStateTimer is not null) _serviceStateTimer.Tick -= ServiceStateTick;
        _activityTimer?.Stop();
        if (_activityTimer is not null) _activityTimer.Tick -= ActivityTimerTick;
        if (_activityWheelHandler is not null)
            ActivityList.RemoveHandler(UIElement.PointerWheelChangedEvent, _activityWheelHandler);
        if (_activityKeyHandler is not null)
            ActivityList.RemoveHandler(UIElement.KeyDownEvent, _activityKeyHandler);
        if (_activityScrollbarHandler is not null)
            ActivityList.RemoveHandler(UIElement.PointerPressedEvent, _activityScrollbarHandler);
        if (_serviceWheelHandler is not null)
            ServiceActivityList.RemoveHandler(UIElement.PointerWheelChangedEvent, _serviceWheelHandler);
        if (_serviceKeyHandler is not null)
            ServiceActivityList.RemoveHandler(UIElement.KeyDownEvent, _serviceKeyHandler);
        if (_serviceScrollbarHandler is not null)
            ServiceActivityList.RemoveHandler(UIElement.PointerPressedEvent, _serviceScrollbarHandler);
        ++_activityViewGeneration;
        _activityReadCancellation?.Cancel();
        var reader = _activityReader;
        var cancellation = _activityReadCancellation;
        _activityReader = null;
        _activityReadCancellation = null;
        await Task.WhenAll(_activityReaderCleanup, DisposeActivityReaderAsync(reader, cancellation));
    }
}
