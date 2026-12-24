using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TranslatorLab.App;

public sealed class TranslationGroupItem(TranslationGroupRow row) : INotifyPropertyChanged
{
    public TranslationGroupRow Row { get; private set; } = row;
    public Visibility DetailVisibility => Row.Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RetryVisibility => Row.RetryLabel.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    private bool _expanded;
    public string Chevron => Row.Group == ProgressGroup.Chapter ? "\uE76C" : _expanded ? "\uE70E" : "\uE70D";
    internal void Expand(bool value)
    {
        if (_expanded == value) return;
        _expanded = value;
        PropertyChanged?.Invoke(this, new(nameof(Chevron)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Update(TranslationGroupRow next)
    {
        if (next == Row) return;
        var oldVisibility = DetailVisibility;
        var retryVisibility = RetryVisibility;
        Row = next;
        if (retryVisibility != RetryVisibility) PropertyChanged?.Invoke(this, new(nameof(RetryVisibility)));
        PropertyChanged?.Invoke(this, new(nameof(Row)));
        if (oldVisibility != DetailVisibility) PropertyChanged?.Invoke(this, new(nameof(DetailVisibility)));
    }
}

public partial class MainWindow
{
    private readonly ObservableCollection<TranslationGroupItem> _groupRows = [];
    private readonly ObservableCollection<TranslationGroupItem> _chapterRows = [];
    private string? _groupViewOwner;

    private void WorkspaceViewChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_activityReady || _windowClosed || sender.SelectedItem == null) return;
        UpdateCurrentWorkAndServices();
        if (sender.SelectedItem == ActivityTab) RebuildVisibleActivity();
    }

    private void UpdateGroupWorkspace()
    {
        var queueAvailable = AllOfflineActive && !_manualQueue;
        if (!queueAvailable && WorkspaceViews.SelectedItem == QueueGroupsTab)
            WorkspaceViews.SelectedItem = GroupsTab;
        QueueGroupsTab.Visibility = queueAvailable ? Visibility.Visible : Visibility.Collapsed;
        var queue = queueAvailable && WorkspaceViews.SelectedItem == QueueGroupsTab;
        var logs = WorkspaceViews.SelectedItem == ActivityTab || !queue && _selectedProject == null;
        WorkspaceViews.Visibility = _selectedProject != null || queue ? Visibility.Visible : Visibility.Collapsed;
        if (logs) GroupProgressList.Visibility = Visibility.Collapsed;
        ActivityReaderStatusTextBlock.Visibility = ActivityLogView.Visibility = logs ? Visibility.Visible : Visibility.Collapsed;
        if (logs)
        {
            ClearDetails();
            return;
        }

        // Browsing an idle project while another is running must not borrow
        // its counts. Only the explicit queue tab follows the changing head.
        var project = queue ? _queuedProject : _selectedProject;
        var source = queue ? project?.SourceLanguage : SelectedTag(SourceLanguageComboBox, "en");
        var target = queue ? project?.TargetLanguage : SelectedTag(TargetLanguageComboBox, "zh-CN");
        var key = project is null ? null : project.Id + "|" + source + "|" + target;
        if (_groupViewOwner != key)
        {
            _groupViewOwner = key;
            FindScrollViewer(GroupProgressList)?.ChangeView(null, 0, null, disableAnimation: true);
        }

        TranslationRuntime? owner = null;
        if (project != null && source != null && target != null)
        {
            if (_runningProjectId == project.Id && _runtime?.MatchesPair(source, target) == true)
                owner = _runtime;
            else if (_queuedProject?.Id == project.Id && _queuedSession is { OwnerStopping: false } session
                && session.Runtime.MatchesPair(source, target))
                owner = session.Runtime;
        }
        var opening = queue || project != null && (_queuedProject?.Id == project.Id && _queuedSession == null
            || _runningProjectId == project.Id && _uiState == RuntimeUiState.Starting);
        var history = owner == null && !opening;
        var remembered = key != null && _progressHistory.TryGetValue(key, out var last) ? last.Groups : null;
        var groups = history ? remembered : owner == null ? null
            : owner == _runtime && _progressOwnerKey == key && remembered != null ? remembered : owner.TranslationGroups;
        var paused = owner?.SessionMode == TranslationSessionMode.OfflineOnly && !owner.OfflineTranslationEnabled;
        if (queue) CurrentWorkTextBlock.Text = _allOfflineLabel;
        else if (!_previewMode && history)
            CurrentWorkTextBlock.Text = remembered == null ? UiText("待开始") : UiText("上次翻译进度");
        else if (paused) CurrentWorkTextBlock.Text = UiText("离线已暂停");
        else if (_queuedProject?.Id == project?.Id && owner != _runtime) CurrentWorkTextBlock.Text = _allOfflineLabel;
        RenderTranslationGroups(groups, history, paused);
        var details = owner?.TranslationDetails ?? (history && key != null && _progressHistory.TryGetValue(key, out var entry)
            ? entry.Details : null);
        BindDetails(key, project, owner, details, paused);
        GroupProgressList.Visibility = Visibility.Visible;
    }

    private void RenderTranslationGroups(TranslationGroupsSnapshot? groups, bool history, bool paused)
    {
        groups ??= TranslationGroupsSnapshot.Empty;
        ApplyRows(_groupRows, TranslationGroupPresentation.Summary(groups, _effectiveUiLanguage));
        SyncSummary();
        ApplyRows(_chapterRows, TranslationGroupPresentation.Chapters(groups, _effectiveUiLanguage, history, paused));
        var active = history ? 0 : groups.ActiveChapters.Count;
        var note = !groups.IsCatalogInitialized
            ? history ? "开始翻译后，这里会显示各组的完成数量和进度。" : "正在扫描文本并核对已有译文…"
            : groups.Chapters.Total == 0 ? "未识别到独立章节，按文本类型统计。"
            : _chapterRows.Count == 0 && groups.Chapters.Completed == groups.Chapters.Total ? "全部章节已完成"
            : "";
        if (_retryMessageKey == _groupViewOwner && _retryMessage.Length != 0) note = _retryMessage;
        GroupProgressNote.Text = UiText(note);
        GroupProgressNote.Visibility = note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ChapterDetailHeader.Visibility = _chapterRows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ChapterDetailCount.Text = active == 0 ? UiText("最近处理") : paused ? UiText("离线已暂停")
            : UiText("正在翻译 {0:N0} 章", active);
        AutomationProperties.SetName(GroupProgressList, UiText("翻译分组"));
    }

    private static void ApplyRows(ObservableCollection<TranslationGroupItem> target, IEnumerable<TranslationGroupRow> rows)
    {
        // Reuse containers while workers fill slots so updates do not reset
        // scroll position or animate every progress bar from zero.
        int index = 0;
        foreach (var row in rows)
        {
            if (index < target.Count) target[index].Update(row);
            else target.Add(new(row));
            index++;
        }
        while (target.Count > index) target.RemoveAt(target.Count - 1);
    }
}
