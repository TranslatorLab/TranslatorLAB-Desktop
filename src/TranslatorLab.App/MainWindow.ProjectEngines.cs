using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private readonly Dictionary<string, ProjectEngine> _projectEngines = new(StringComparer.Ordinal);
    private readonly HashSet<string> _engineReads = new(StringComparer.Ordinal);
    private readonly Dictionary<ProjectEngine, SolidColorBrush> _engineColors = new();
    private ProjectEngine? _engineFilter;
    private ProjectListFilter ListFilter => new(_engineFilter, ProjectSearchTextBox?.Text.Trim() ?? "");
    private bool IdentifyingEngines => _engineReads.Count != 0;
    private double SidebarWidth => Math.Clamp(RootGrid.ActualWidth - 780, 242, 294);

    private string EngineName(ProjectEngine? engine) => engine switch
    {
        null => UiText("全部引擎"),
        ProjectEngine.RenPy => "Ren'Py",
        ProjectEngine.Unity => "Unity",
        ProjectEngine.RpgMaker => "RPGM",
        ProjectEngine.Godot => "Godot",
        ProjectEngine.Unreal => "Unreal",
        ProjectEngine.Html => "HTML",
        _ => UiText("未知"),
    };

    private SolidColorBrush BadgeColor(ProjectEngine engine)
    {
        if (_engineColors.TryGetValue(engine, out var brush)) return brush;
        int rgb = engine switch
        {
            ProjectEngine.RenPy => 0x9340D0,
            ProjectEngine.Unity => 0xC34300,
            ProjectEngine.RpgMaker => 0x076EB7,
            ProjectEngine.Godot => 0x08776F,
            ProjectEngine.Unreal => 0x10499A,
            ProjectEngine.Html => 0x50782A,
            _ => 0x62646A,
        };
        return _engineColors[engine] = new SolidColorBrush(Windows.UI.Color.FromArgb(
            255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }

    private void UpdateEngineBadge(GameProjectViewItem item)
    {
        var known = _projectEngines.TryGetValue(item.Project.Id, out var kind);
        var label = known ? EngineName(kind) : "…";
        var detail = !known ? UiText("正在识别引擎…") : kind switch
        {
            ProjectEngine.RpgMaker => "RPG Maker",
            ProjectEngine.Unreal => "Unreal Engine",
            ProjectEngine.Unknown => UiText("尚未识别"),
            _ => label,
        };
        item.UpdateEngine(label, detail, BadgeColor(kind));
    }

    // Classification is presentation data. Do not change the project registry,
    // initialize a translation runtime, or touch disks on the UI thread.
    private async Task ReadProjectEnginesAsync(IEnumerable<GameProject> projects)
    {
        if (_windowClosed || _closingRequested || _previewMode) return;
        var pending = projects.Where(p => !_projectEngines.ContainsKey(p.Id) && _engineReads.Add(p.Id)).ToArray();
        if (pending.Length == 0) return;
        SyncEngineFilter();
        try
        {
            var detected = await Task.Run(() => pending.Select(p =>
                (Project: p, Kind: ProjectEngineClassifier.Detect(p.ExecutablePath))).ToArray());
            if (_windowClosed || _closingRequested) return;
            var current = _projects.ToDictionary(p => p.Id, StringComparer.Ordinal);
            foreach (var (snapshot, kind) in detected)
                if (current.TryGetValue(snapshot.Id, out var latest)
                    && string.Equals(latest.ExecutablePath, snapshot.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    _projectEngines.TryAdd(snapshot.Id, kind);
        }
        finally
        {
            foreach (var p in pending) _engineReads.Remove(p.Id);
            if (!_windowClosed && !_closingRequested) RefreshProjectList();
        }
    }

    private void SyncEngineFilter()
    {
        if (!_projectsInitialized || EngineFilterButton == null) return;
        var label = EngineName(_engineFilter);
        EngineFilterLabel.Text = label;
        EngineFilterDot.Visibility = _engineFilter.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (_engineFilter is { } kind) EngineFilterDot.Fill = BadgeColor(kind);
        RecentProjectCount.Text = _visibleProjectItems.Count.ToString("N0");
        EngineFilterButton.IsEnabled = !IdentifyingEngines;
        var hint = IdentifyingEngines ? UiText("正在识别引擎…") : UiText("按游戏引擎筛选") + " · " + label;
        AutomationProperties.SetName(EngineFilterButton, hint);
        ToolTipService.SetToolTip(EngineFilterButton, hint);
        EmptyEngineList.Visibility = _projects.Count > 0 && _visibleProjectItems.Count == 0 && !IdentifyingEngines
            ? Visibility.Visible : Visibility.Collapsed;
        SyncAllOfflineButton();
    }

    private void SelectEngineFilter(ProjectEngine? engine)
    {
        _engineFilter = engine;
        RefreshProjectList();
        if (_visibleProjectItems.Count > 0)
            ProjectList.ScrollIntoView(_visibleProjectItems[0]);
    }

    private void OpenEngineFilter(object sender, RoutedEventArgs args)
    {
        if (IdentifyingEngines || _windowClosed || _closingRequested) return;
        var menu = new MenuFlyout();
        var candidates = _projects.Where(ListFilter.MatchesText).ToArray();
        void Add(ProjectEngine? kind, int count)
        {
            var label = kind == ProjectEngine.Unreal ? "Unreal Engine" : EngineName(kind);
            var item = new MenuFlyoutItem { Text = $"{label}  ·  {count:N0}" };
            if (kind == _engineFilter) item.Icon = new FontIcon { Glyph = "\uE73E", FontSize = 14 };
            else if (kind.HasValue)
                item.Icon = new FontIcon { Glyph = "\uE91F", FontSize = 12, Foreground = BadgeColor(kind.Value) };
            item.Click += (_, _) => SelectEngineFilter(kind);
            menu.Items.Add(item);
        }
        Add(null, candidates.Length);
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var kind in new[] { ProjectEngine.RenPy, ProjectEngine.Unity, ProjectEngine.RpgMaker,
                     ProjectEngine.Godot, ProjectEngine.Unreal, ProjectEngine.Html, ProjectEngine.Unknown })
        {
            int count = candidates.Count(p => _projectEngines.TryGetValue(p.Id, out var engine) && engine == kind);
            if (kind == _engineFilter || _projectEngines.ContainsValue(kind)) Add(kind, count);
        }
        menu.ShowAt(EngineFilterButton);
    }
}
