using System.Text.Json;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Windows.Graphics;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private sealed record OfflinePreviewStep(string Name, RuntimeUiState State, bool OfflineOnly,
        bool Enabled, bool Scanning = false, bool Priority = false);

    private async Task PreviewGroupPagesAsync(string directory, int width)
    {
        TranslationLineDetail[] names =
        [
            new(1,"name","Mira","米拉",TranslationDetailStatus.Cached) { CanCorrect = true, IsCorrected = true },
            new(2,"name","Mira’s Thoughts","米拉的心声",TranslationDetailStatus.Completed) { CanCorrect = true },
            new(3,"name","Man","男人",TranslationDetailStatus.Completed) { CanCorrect = true },
            new(4,"name","Women","女人们",TranslationDetailStatus.Completed) { CanCorrect = true }
        ];
        (string Source, string Target)[] sample =
        [
            ("Did you hear that?", "你听到了吗？"), ("Wait.", "等等。"),
            ("I thought the last train had already left.", "我还以为末班车已经开走了。"),
            ("The station clock says [time].", "车站的钟显示现在是 [time]。"),
            ("{i}Is that really her?{/i}", "{i}真的是她吗？{/i}"),
            ("Over here!", "这边！"), ("Wait.", "等等。"), ("Mira?", "米拉？")
        ];
        var story = Enumerable.Range(1,60).Select(i => new TranslationLineDetail(i,"dialogue",
            sample[(i-1)%8].Source,i <= 58 ? sample[(i-1)%8].Target : "",
            i <= 58 ? TranslationDetailStatus.Completed : i == 59 ? TranslationDetailStatus.Failed : TranslationDetailStatus.Pending)
            { CanCorrect = true }).ToArray();
        RenderTranslationGroups(new(new(4,4,1,0),new(28,24,20,0), new(0,0,0,0),
            new(60,58,0,1),new(3,1,0,1),[],[],true) { Choices = new(3,3,1,0) },false,false);
        BindDetails(SelectedProgressKey(),_selectedProject,null,TranslationGroupDetails.Preview(names,[],[],story,
            [new(1,58,58,58,false,TranslationDetailStatus.Completed),
             new(2,1,0,0,false,TranslationDetailStatus.Failed),
             new(3,1,0,0,false,TranslationDetailStatus.Pending)],
            [new(1,"menu","Ask Mira to wait","请米拉等一下",TranslationDetailStatus.Cached) { CanCorrect = true },
             new(2,"menu","Take the last train","乘末班车",TranslationDetailStatus.Completed) { CanCorrect = true },
             new(3,"menu","Stay at the station","留在车站",TranslationDetailStatus.Completed) { CanCorrect = true }]),false);
        async Task Shot(string name)
        {
            await _detailRead!;
            await SettlePreviewLayoutAsync();
            await SavePreviewBitmapAsync(directory, $"groups-{name}-{width}.png", RootGrid, _ => { });
        }
        ExpandGroup(_groupRows.Single(x => x.Row.Group == ProgressGroup.Names).Row);
        await Shot("names");
        AssertPreview($"names-{width}", _lines.Count == 4 && _lines[3].Translation == "女人们", "Names and translations stay paired.");
        AssertPreview($"review-{width}", _lines[0].EditVisibility == Visibility.Visible && _lines[0].Status == UiText("已校对")
            && GroupProgressList.Visibility == Visibility.Visible && ComparisonPanel.Visibility == Visibility.Visible,
            "Corrections are visible inline with group progress.");
        ExpandGroup(_groupRows[0].Row);
        AssertPreview($"collapse-{width}", _section == null && ComparisonPanel.Visibility == Visibility.Collapsed,
            "Clicking an open group closes it.");
        ExpandGroup(_groupRows[2].Row);
        await Shot("choices");
        AssertPreview($"choices-{width}", _section==ProgressGroup.Choices && _lines.Count==3
            && _lines[1].Translation=="乘末班车" && _lines[1].EditVisibility==Visibility.Visible,
            "Dialogue choices expand separately after names and menus.");
        ExpandGroup(_groupRows.Single(x => x.Row.Group == ProgressGroup.Chapters).Row);
        await Shot("directory");
        AssertPreview($"directory-{width}", _directory.Count == 3 && _directory.Count(r => r.Row.Failed) == 1 &&
            _directory[1].Row.Failed, "Only failed chapters offer retry.");
        ExpandGroup(_directory[0].Row);
        await Shot("chapter");
        AssertPreview($"lines-{width}", _lines.Count == PageSize && _lines[1].Source == _lines[6].Source,
            "Repeated dialogue retains both positions.");
        DetailPage.Value = 2;
        await _detailRead!;
        AssertPreview($"paging-{width}", _lines.Count == 8 && _lines[0].Number == "51", "The last page is bounded to this chapter.");
        DetailBackClicked(this,new RoutedEventArgs());
        OnlyFailed.IsChecked = true;
        FailedFilterClicked(this,new RoutedEventArgs());
        await _detailRead!;
        AssertPreview($"filter-{width}", _directory.Count == 1 && _directory[0].Row.ChapterNumber == 2,
            "Failure filter preserves chapter numbering.");
        CollapseDetailsClicked(this,new RoutedEventArgs());
        ClearDetails();
    }

    private async Task CaptureOfflineCommandPreviewsAsync(string directory)
    {
        if (!_previewMode || _runtime is not null || _startupTask is not null || _liveAttachmentTask is not null)
            throw new InvalidOperationException("Offline command previews require an isolated window without a runtime.");
        OfflinePreviewStep[] steps =
        [
            new("IdleOffline", RuntimeUiState.Idle, false, false),
            new("ScanningOffline", RuntimeUiState.Starting, true, true, Scanning: true),
            new("RunningOffline", RuntimeUiState.Running, true, true),
            new("PausedOffline", RuntimeUiState.Running, true, false),
            new("LiveOffline", RuntimeUiState.Running, false, true),
            new("CurrentGamePriority", RuntimeUiState.Running, false, true, Priority: true),
        ];
        var oldState = _uiState;
        var captures = new List<object>();
        var sample = new TranslationProgressSnapshot(TotalKnownLines: 400, TranslatedLines: 132,
            SessionNewlyTranslatedLines: 32, SessionElapsedSeconds: 20, AverageLinesPerSecond: 1.6,
            IsCatalogInitialized: true);
        try
        {
            AssertPreview("groups-default", WorkspaceViews.SelectedItem == GroupsTab
                && GroupProgressList.Visibility == Visibility.Visible, "The main workspace opens on translation groups.");
            WorkspaceViews.SelectedItem = ActivityTab;
            AssertPreview("logs-available", ActivityLogView.Visibility == Visibility.Visible
                && GroupProgressList.Visibility == Visibility.Collapsed && ActivityReaderStatusTextBlock.Visibility == Visibility.Visible,
                "The searchable timeline is still available separately.");
            WorkspaceViews.SelectedItem = GroupsTab;
            var sampleGroups = new TranslationGroupsSnapshot(new(12, 12, 12, 0), new(28, 24, 20, 0),
                new(0, 0, 0, 0), new(360, 96, 68, 0), new(10, 2, 1, 0),
                [new(3, 44, 12, 32, false), new(4, 28, 10, 15, false), new(5, 56, 0, 9, false)],
                [new(2, 31, 31, 31, false), new(1, 43, 43, 43, false)], true) { Choices = new(12,9,3,0) };
            // Project and language history must be isolated even when the global
            // progress bar belongs to a different session.
            var key = SelectedProgressKey()!;
            _progressHistory.Remember(key, new(sample, Groups: sampleGroups));
            UpdateGroupWorkspace();
            AssertPreview("groups-history", _groupRows[0].Row.Ratio == 100 && _chapterRows.Count == 2,
                "Stopped projects show validated counts and recent results, without live slots.");
            var oldLanguage = SelectedTag(TargetLanguageComboBox, "zh-CN");
            SelectByTag(TargetLanguageComboBox, oldLanguage == "ru" ? "zh-CN" : "ru", oldLanguage);
            UpdateGroupWorkspace();
            AssertPreview("groups-history-language", _groupRows[0].Row.Count == "—" && _chapterRows.Count == 0,
                "Changing target language invalidates the visible rows immediately.");
            SelectByTag(TargetLanguageComboBox, oldLanguage, oldLanguage);
            using (var offlineQueue = new CancellationTokenSource())
            {
                try
                {
                    _allOfflineCancellation = offlineQueue;
                    _queuedProject = _projects.Single(p => p.Id == PreviewNorthboundId);
                    _allOfflineLabel = "1/3 · Northbound";
                    UpdateGroupWorkspace();
                    WorkspaceViews.SelectedItem = QueueGroupsTab;
                    AssertPreview("groups-follow-queue", QueueGroupsTab.Visibility == Visibility.Visible
                        && CurrentWorkTextBlock.Text == _allOfflineLabel && _groupRows[0].Row.Count == "—",
                        "The queue tab follows the opening game without showing another project's totals.");
                    await SelectPreviewProjectAsync(PreviewMoonlitId);
                    AssertPreview("groups-selected-project", WorkspaceViews.SelectedItem == GroupsTab
                        && _groupRows[0].Row.Count == "—" && _chapterRows.Count == 0,
                        "Selecting another project leaves queue tracking and clears previous counts.");
                }
                finally
                {
                    _allOfflineCancellation = null;
                    _queuedProject = null;
                    _allOfflineLabel = "";
                }
            }
            await SelectPreviewProjectAsync(PreviewAuroraId);
            AssertPreview("groups-return", _groupRows[0].Row.Ratio == 100 && QueueGroupsTab.Visibility == Visibility.Collapsed,
                "Switching back restores the exact project and language history.");
            _progressHistory.Remove(key);
            UpdateGroupWorkspace();
            AssertPreview("groups-cleared", _groupRows[0].Row.Count == "—" && _chapterRows.Count == 0,
                "Clearing a project removes both its counters and its chapter list.");
            QuickLanguageFlyout.Hide();
            QuickSettingsFlyout.Hide();
            foreach (var language in new[] { "zh-Hans", "en", "zh-Hant" })
            foreach (var width in new[] { 1280, 960 })
            {
                InitializeLocalization(language);
                var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1;
                var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id,
                    Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
                AppWindow.Resize(new SizeInt32(Math.Min((int)Math.Ceiling(width * scale), area.Width),
                    Math.Min((int)Math.Ceiling(860 * scale), area.Height)));
                foreach (var step in steps)
                {
                    _uiState = step.State;
                    _offlinePreviewCommands = SessionCommandPresentation.Create(true,
                        step.State == RuntimeUiState.Idle, step.State == RuntimeUiState.Starting, false,
                        step.OfflineOnly && step.State == RuntimeUiState.Running, step.Enabled, false,
                        true, step.Scanning, false);
                    StopButton.IsEnabled = step.State != RuntimeUiState.Idle;
                    SourceLanguageComboBox.IsEnabled = TargetLanguageComboBox.IsEnabled = step.State == RuntimeUiState.Idle;
                    UpdateTranslationEngineUi();
                    UpdateShellSummary();
                    var offline = step.State == RuntimeUiState.Idle ? null
                        : new OfflineProgressPresentation(step.Enabled, step.Scanning, step.Priority, 268, step.OfflineOnly);
                    RenderTranslationProgress(step.Scanning ? null : sample, null, step.State, offline);
                    var running = step.State == RuntimeUiState.Running;
                    var previewGroups = !running ? null : !step.Priority ? sampleGroups : sampleGroups with
                    {
                        ActiveChapters = sampleGroups.ActiveChapters.Select(c => c with { IsFocused = c.Chapter == 4 }).ToArray()
                    };
                    RenderTranslationGroups(previewGroups, step.State == RuntimeUiState.Idle, running && !step.Enabled);
                    CurrentWorkTextBlock.Text = UiText(offline?.Phase ?? "待开始");
                    SessionStateTextBlock.Text = UiText(offline?.Phase ?? "准备就绪") + " · Aurora Tale";
                    await SettlePreviewLayoutAsync();
                    var prefix = $"offline-{language}-{width}-{step.Name}";
                    AssertPreview(prefix + "-groups", GroupProgressList.Visibility == Visibility.Visible
                        && ActivityLogView.Visibility == Visibility.Collapsed && ActivityReaderStatusTextBlock.Visibility == Visibility.Collapsed
                        && GroupSummaryRows.ActualWidth > 200 && GroupSummaryRows.ActualHeight > 100 && _groupRows.Count == 5
                        && _groupRows[1].Row.Label == UiText("菜单与界面") && _groupRows[0].Row.Label == UiText("角色名") && _groupRows[2].Row.Label == UiText("对话选项") && _groupRows[4].Row.Label == UiText("章内段落")
                        && _groupRows[4].Row.Ratio == (running ? 26.6 : 0) && _chapterRows.Count == (running ? 5 : 0)
                        && (!step.Priority || _chapterRows[0].Row.Label == UiText("第 {0:N0} 章", 4)),
                        "Project groups precede individual chapters. Priority affects the ordering, not verified totals.");
                    var offlineBounds = OfflinePreviewBounds(OfflineTranslationButton);
                    var serviceBounds = OfflinePreviewBounds(QuickServiceButton);
                    var languageBounds = OfflinePreviewBounds(QuickLanguageButton);
                    var addBounds = OfflinePreviewBounds(CommandBarAddButton);
                    AssertPreview(prefix + "-placement", addBounds.Right <= languageBounds.Left
                        && languageBounds.Right <= offlineBounds.Left && offlineBounds.Right <= serviceBounds.Left
                        && Math.Abs(offlineBounds.Y - serviceBounds.Y) < 1
                        && Math.Abs(offlineBounds.Height - 36) < 1,
                        "Offline translation is a 36px button directly before the model selector; footer controls do not overlap.");
                    var expectedLaunch = step.State == RuntimeUiState.Idle || step.OfflineOnly && step.State == RuntimeUiState.Running;
                    AssertPreview(prefix + "-commands", (LaunchButton.Visibility == Visibility.Visible) == expectedLaunch
                        && (StopButton.Visibility == Visibility.Visible) == (step.State != RuntimeUiState.Idle && !step.Scanning)
                        && OfflineTranslationLabel.Text == UiText(step.Scanning ? "取消离线启动" : step.Enabled ? "暂停离线" : "离线翻译"),
                        "Offline startup owns cancellation; an owned offline session retains game launch and whole-session stop.");
                    AssertPreview(prefix + "-settings", QuickDeviceComboBox.IsEnabled == (step.State == RuntimeUiState.Idle)
                        && QuickSourceLanguageComboBox.IsEnabled == (step.State == RuntimeUiState.Idle),
                        "An active offline or live session keeps its language and compute device fixed.");
                    if (step.Name == "PausedOffline")
                        AssertPreview(prefix + "-paused", !PrimaryProgressRing.IsActive && PrimaryProgressBar.ShowPaused,
                            "Paused offline work retains progress without showing active inference.");
                    if (step.Priority)
                        AssertPreview(prefix + "-priority", PrimaryProgressPhase.Text == UiText("当前游戏优先"),
                            "The original progress lane explicitly explains current-game priority.");
                    await SavePreviewBitmapAsync(directory, prefix + ".png", RootGrid, _ => { });
                    if (step.Priority && language == "zh-Hans")
                        await PreviewGroupPagesAsync(directory, width);
                    captures.Add(new { name = prefix, language, width, state = step.Name, offlineBounds, serviceBounds,
                        phase = PrimaryProgressPhase.Text, hint = SessionHintTextBlock.Text });
                }
            }
        }
        finally
        {
            _offlinePreviewCommands = null;
            _uiState = oldState;
            SourceLanguageComboBox.IsEnabled = TargetLanguageComboBox.IsEnabled = oldState == RuntimeUiState.Idle;
            UpdateTranslationEngineUi();
            UpdateShellSummary();
            await File.WriteAllTextAsync(Path.Combine(directory, "offline-preview-results.json"), JsonSerializer.Serialize(new
            {
                scope = "Synthetic UI state and progress only; no runtime, game, model, real settings or project file is used.",
                expectedSnapshots = 36, actualSnapshots = captures.Count, captures,
                assertions = _previewAssertions.Where(item => item.Name.StartsWith("offline-", StringComparison.Ordinal)),
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private Rect OfflinePreviewBounds(FrameworkElement element)
    {
        var position = element.TransformToVisual(CommandBarContainer).TransformPoint(new Point(0, 0));
        return new Rect(position.X, position.Y, element.ActualWidth, element.ActualHeight);
    }
}
