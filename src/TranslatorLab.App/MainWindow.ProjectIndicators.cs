using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TranslatorLab.App;

internal enum ProjectIndicatorState
{
    Ready,
    Translating,
    Paused,
    Stopped,
    Failed,
    Completed,
    Waiting,
}

public sealed class GameProjectViewItem : INotifyPropertyChanged
{
    private GameProject _project;
    private ProjectIndicatorState _indicatorState;

    internal GameProjectViewItem(GameProject project) => _project = project;

    internal GameProject Project => _project;
    public string DisplayName => _project.Title;
    public string EngineLabel { get; private set; } = "…";
    public string EngineDescription { get; private set; } = "";
    public SolidColorBrush? EngineBackground { get; private set; }

    internal void UpdateEngine(string label, string description, SolidColorBrush brush)
    {
        if (EngineLabel == label && EngineDescription == description && EngineBackground == brush) return;
        EngineLabel = label;
        EngineDescription = description;
        EngineBackground = brush;
        Notify(nameof(EngineLabel));
        Notify(nameof(EngineDescription));
        Notify(nameof(EngineBackground));
        Notify(nameof(AccessibleName));
        Notify(nameof(ToolTipText));
    }
    public string Subtitle => DescribeLanguage(_project.SourceLanguage) + " → " + DescribeLanguage(_project.TargetLanguage);
    public string ToolTipText => DisplayName + " · " + EngineDescription + "\n" + _project.ExecutablePath + "\n" + Subtitle + "\n" + StatusText;
    public string AccessibleName => DisplayName + "，" + EngineDescription + "，" + StatusText;
    public bool IsTranslating => _indicatorState == ProjectIndicatorState.Translating;
    public bool CanRemove { get; private set; }
    public string RemoveHint { get; private set; } = "";
    internal void UpdateRemoval(bool enabled, string hint)
    {
        if (CanRemove != enabled) { CanRemove = enabled; Notify(nameof(CanRemove)); }
        if (RemoveHint != hint) { RemoveHint = hint; Notify(nameof(RemoveHint)); }
    }
    public Visibility ProgressVisibility => IsTranslating ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PauseVisibility => _indicatorState == ProjectIndicatorState.Paused ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StopVisibility => _indicatorState is ProjectIndicatorState.Stopped or ProjectIndicatorState.Failed
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CompletedVisibility => _indicatorState == ProjectIndicatorState.Completed
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IndicatorVisibility => _indicatorState is ProjectIndicatorState.Ready or ProjectIndicatorState.Waiting
        ? Visibility.Collapsed : Visibility.Visible;

    private string StatusText => _indicatorState switch
    {
        ProjectIndicatorState.Translating => "正在翻译",
        ProjectIndicatorState.Paused => "离线已暂停",
        ProjectIndicatorState.Stopped => "已停止",
        ProjectIndicatorState.Failed => "翻译异常",
        ProjectIndicatorState.Completed => "已完成",
        ProjectIndicatorState.Waiting => "等待新文本",
        _ => "尚未开始",
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void UpdateProject(GameProject project)
    {
        if (!string.Equals(project.Id, _project.Id, StringComparison.Ordinal))
        {
            throw new ArgumentException("项目行的稳定 ID 不能更改。", nameof(project));
        }

        var nameChanged = project.Title != _project.Title;
        var languageChanged = project.SourceLanguage != _project.SourceLanguage
                              || project.TargetLanguage != _project.TargetLanguage;
        var pathChanged = project.ExecutablePath != _project.ExecutablePath;
        _project = project;
        if (nameChanged)
        {
            Notify(nameof(DisplayName));
            Notify(nameof(AccessibleName));
        }
        if (languageChanged) Notify(nameof(Subtitle));
        if (nameChanged || languageChanged || pathChanged) Notify(nameof(ToolTipText));
    }

    internal void UpdateIndicator(ProjectIndicatorState state)
    {
        if (_indicatorState == state) return;
        _indicatorState = state;
        Notify(nameof(IsTranslating));
        Notify(nameof(ProgressVisibility));
        Notify(nameof(PauseVisibility));
        Notify(nameof(StopVisibility));
        Notify(nameof(CompletedVisibility));
        Notify(nameof(IndicatorVisibility));
        Notify(nameof(ToolTipText));
        Notify(nameof(AccessibleName));
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static string DescribeLanguage(string language) => language.ToLowerInvariant() switch
    {
        "en" => "英语",
        "ja" => "日语",
        "ru" => "俄语",
        "ko" => "韩语",
        "zh-cn" or "zh-hans" => "简体中文",
        "auto" => "自动识别",
        _ => language,
    };
}

public partial class MainWindow
{
    private readonly ObservableCollection<GameProjectViewItem> _visibleProjectItems = new();
    private readonly Dictionary<string, GameProjectViewItem> _projectViewItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProjectIndicatorState> _projectIndicators = new(StringComparer.Ordinal);

    // The caller supplies the actual, generation-checked runtime state. This
    // method neither infers completion from text nor rebuilds the item source.
    private void SetProjectIndicator(string? projectId, ProjectIndicatorState state)
    {
        if (string.IsNullOrWhiteSpace(projectId) || _windowClosed || _allowClose) return;
        if (!_uiDispatcherQueue.HasThreadAccess)
        {
            TryQueueUi(() => SetProjectIndicator(projectId, state));
            return;
        }
        if (!_projects.Any(project => project.Id == projectId)) return;

        _projectIndicators[projectId] = state;
        if (_projectViewItems.TryGetValue(projectId, out var item)) item.UpdateIndicator(state);
    }

    private void RefreshProjectIndicators()
    {
        if (_windowClosed || _allowClose) return;
        if (!_uiDispatcherQueue.HasThreadAccess)
        {
            TryQueueUi(RefreshProjectIndicators);
            return;
        }
        foreach (var pair in _projectViewItems)
        {
            pair.Value.UpdateIndicator(_projectIndicators.GetValueOrDefault(pair.Key, ProjectIndicatorState.Ready));
        }
    }

    private GameProjectViewItem GetProjectViewItem(GameProject project)
    {
        if (!_projectViewItems.TryGetValue(project.Id, out var item))
        {
            item = new GameProjectViewItem(project);
            _projectViewItems.Add(project.Id, item);
        }
        else
        {
            item.UpdateProject(project);
        }
        UpdateEngineBadge(item);
        item.UpdateIndicator(_projectIndicators.GetValueOrDefault(project.Id, ProjectIndicatorState.Ready));
        UpdateRemovalButton(item);
        return item;
    }
}
