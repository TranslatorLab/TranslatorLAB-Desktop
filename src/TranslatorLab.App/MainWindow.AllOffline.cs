using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private CancellationTokenSource? _allOfflineCancellation;
    private Task? _allOfflineTask;
    private bool AllOfflineActive => _allOfflineCancellation != null;
    private readonly OfflineQueueSummary<OfflineProjectResult> _queueSummary = new();
    private readonly HashSet<string> _queueIds = new(StringComparer.OrdinalIgnoreCase);
    private OfflineProjectQueue? _offlineQueue;
    private GameProject? _queuedProject;
    private QueuedSession? _queuedSession;
    private bool _queuedRetry;
    private int _queuedNumber, _queuedTotal;
    private OfflineQueueReport? _queueReport;
    private bool _manualQueue;
    private bool _filteredQueue;
    private bool _manuallyPaused;
    // Keep the device reserved through disposal, including late startup and
    // the timeout path where the queue has already advanced to the next game.
    private int _queueAcceleratorOwners;
    private string _allOfflineLabel = "";
    private string QueueStatus => _manuallyPaused && _allOfflineCancellation?.IsCancellationRequested == false
        ? UiText(_queueOnline == null ? "离线已暂停" : "预翻已暂停") + " · " + _allOfflineLabel : _allOfflineLabel;

    private void SyncAllOfflineButton()
    {
        if (AllOfflineButton == null) return;
        var stopping = _allOfflineCancellation?.IsCancellationRequested == true;
        var filter = ListFilter;
        var visible = _visibleProjectItems.Count;
        var loading = filter.Engine.HasValue && IdentifyingEngines;
        var labelOnly = IsLabelOnly(filter);
        var canStart = !loading && !labelOnly && visible > 0;
        AllOfflineButton.IsEnabled = !_closingRequested && !stopping && (AllOfflineActive || canStart);
        AllOfflineButtonText.Text = stopping ? UiText("正在停止…") : AllOfflineActive ? UiText("停止全部")
            : labelOnly ? UiText("暂不支持离线翻译")
            : loading ? UiText("正在识别引擎…")
            : filter.Engine.HasValue ? UiText("离线翻译 {0} · {1}", EngineName(filter.Engine), visible)
            : filter.Scoped ? UiText("离线翻译筛选结果 · {0}", visible)
            : UiText("全部离线翻译");
        AllOfflineIcon.Glyph = AllOfflineActive ? "\uE71A" : "\uE8B7";
        var hint = _queueOnline != null ? _queueOnline.Name + " · " + UiText("停止在线预翻")
            : AllOfflineActive ? UiText("停止全部离线翻译，保留已有译文。")
            : labelOnly ? UiText("仅识别游戏引擎，当前不支持该引擎的离线翻译。")
            : filter.Scoped ? UiText("仅翻译列表中的 {0} 个项目，启动后切换筛选不会改变队列。", visible)
            : UiText("依次扫描已添加的游戏，跳过已有译文，最后重试未完成项目一次。不会启动游戏。");
        AutomationProperties.SetName(AllOfflineButton, AllOfflineButtonText.Text);
        ToolTipService.SetToolTip(AllOfflineButton, hint);
    }

    private async void AllOfflineClicked(object sender, RoutedEventArgs args)
    {
        if (_previewMode)
        {
            UpdateStatus(UiText("界面预览 · 离线按钮仅作展示，不扫描游戏或加载模型。"));
            return;
        }
        if (AllOfflineActive) { await StopAllOfflineAsync(); return; }
        bool canShare = _uiState == RuntimeUiState.Running && !_windowClosed && !_closingRequested
            && _runtime is { UsesApi: false, SessionMode: TranslationSessionMode.LiveAttached }
            && _liveAttachmentTask == null && _setupCancellation == null && !_filePickerOpen;
        if (!(canShare || CanUpdate && _uiState == RuntimeUiState.Idle) || _preparingHy || _projectStoreBlocked
            || _exportingLanguagePack || _removingProject || _runtimeGate.CurrentCount == 0)
        {
            UpdateStatus(UiText("请先结束当前会话或等待正在进行的操作完成，再开始全部离线翻译。"));
            return;
        }
        if (_projects.Count == 0) { UpdateStatus(UiText("先添加一个游戏项目")); return; }
        if (!CommitSelectedProjectSettings()) return;
        // Search and engine selection share a single snapshot with the visible list.
        var filter = ListFilter;
        if (IsLabelOnly(filter) || filter.Engine.HasValue && IdentifyingEngines) return;
        var projects = filter.Select(_projects, _projectEngines);
        if (filter.Engine == ProjectEngine.Html)
            projects = projects.Where(p => WebGameFiles.IsPage(p.ExecutablePath)).ToArray();
        if (projects.Length == 0) { UpdateStatus(UiText("没有匹配的项目")); return; }
        await StartQueueAsync(projects, manual: false, filtered: filter.Scoped);
    }

    private async Task StartQueueAsync(GameProject[] projects, bool manual, bool filtered = false)
    {
        if (projects.Length == 0 || AllOfflineActive || _closingRequested || _windowClosed) return;
        // A connected service is authorized for one project only. The
        // bulk offline command never acquires a remote provider.
        _queueOnline = TranslatorLab.Adapters.ProjectConnection.ForQueue(_online, manual, projects);
        if (_queueOnline != null) filtered = true;
        _manualQueue = manual;
        _filteredQueue = filtered;
        _manuallyPaused = false;
        _queueSummary.Reset(projects);
        _queueIds.Clear();
        foreach (var p in projects) _queueIds.Add(p.Id);
        _allOfflineCancellation = new();
        if (_runtime is null && !manual && WorkspaceViews.SelectedItem == GroupsTab)
        {
            QueueGroupsTab.Visibility = Visibility.Visible;
            WorkspaceViews.SelectedItem = QueueGroupsTab;
        }
        _allOfflineTask = RunAllOfflineAsync(projects, _allOfflineCancellation);
        SyncCommandBarSettings();
        await _allOfflineTask;
    }

    private async Task StopAllOfflineAsync()
    {
        if (_allOfflineCancellation is not { } cancellation || _allOfflineTask is not { } task) return;
        if (_retryRuntime != null && _queuedSession?.Runtime == _retryRuntime) _chapterRetryCancellation?.Cancel();
        if (!cancellation.IsCancellationRequested)
        {
            _ = cancellation.CancelAsync().ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            _allOfflineLabel = UiText("正在停止…");
            AllOfflineSummary.Text = _allOfflineLabel;
            SyncCommandBarSettings();
        }
        await task;
    }

    private async Task RunAllOfflineAsync(GameProject[] projects, CancellationTokenSource stop)
    {
        await Task.Yield(); // Publish the stop owner before opening any project.
        string? failure = null;
        var report = _queueReport = new OfflineQueueReport(System.IO.Path.Combine(TestUserDataProfile.LocalRoot, "diagnostics"), projects.Length);
        try
        {
            RefreshRemovalButtons();
            _offlineQueue = new OfflineProjectQueue
            {
                RestrictToInitialProjects = _filteredQueue,
                // A project-level restart can cause additional paid requests.
                RetryUnfinished = _queueOnline == null,
                PausedByUser = () => _manuallyPaused,
                ActiveChapterRetry = project => string.Equals(_retryProjectId, project.Id,
                    StringComparison.OrdinalIgnoreCase) ? _chapterRetryTask : null,
                OnProgress = progress =>
                {
                    _queueSummary.Progress(progress);
                    report.Progress(progress, _manuallyPaused);
                    if (_runtime == null) UpdateTranslationProgress(null);
                }
            };
            await _offlineQueue.RunAsync(projects, OpenQueuedProjectAsync,
                (project, retry, number, total) =>
                {
                    report.Start(project, retry);
                    BeginQueuedProject(project, retry, number, total);
                },
                result => { report.End(result); EndQueuedProject(result); }, stop.Token);
        }
        catch (Exception e) { failure = e.Message; }
        finally
        {
            var stopped = stop.IsCancellationRequested;
            report.Finish(stopped || failure != null);
            _allOfflineCancellation = null;
            _allOfflineTask = null;
            stop.Dispose();
            _offlineQueue = null;
            _queueOnline = null;
            _filteredQueue = false;
            _queueReport = null;
            _queuedProject = null;
            _queuedSession = null;
            _manuallyPaused = false;
            RefreshRemovalButtons();
            if (!_closingRequested)
            {
                var final = _queueSummary.Results;
                var done = final.Count(r => r.Outcome == OfflineProjectOutcome.Completed);
                var cached = final.Count(r => r.Outcome == OfflineProjectOutcome.Cached);
                var unresolved = final.Count(r => r.NeedsRetry);
                _allOfflineLabel = UiText(stopped || failure != null ? "已停止" : "队列已结束") + " · "
                    + UiText("完成 {0}，已译跳过 {1}，未完成 {2}，未处理 {3}", done, cached, unresolved,
                        _queueIds.Count - done - cached - unresolved);
                var missing = final.Count(r => r.FaultStage == OfflineFaultStage.MissingGame);
                if (missing > 0) _allOfflineLabel += " · " + UiText("其中 {0} 个项目找不到游戏文件", missing);
                var live = final.Count(r => r.FaultStage == OfflineFaultStage.LiveOnly);
                if (live > 0) _allOfflineLabel += " · " + UiText("仅游戏内翻译 {0}", live);
                if (!stopped && failure == null
                    && OfflineProgressPresentation.SingleOpenFailureLabel(_manualQueue, _queueIds.Count, final) is { } reason)
                    _allOfflineLabel = UiText(reason) + " · " + UiText("点击查看详情");
                if (final.Any(r => r.Retry))
                    _allOfflineLabel += " · " + UiText("队列已重试一次");
                if (failure != null) _allOfflineLabel += " · " + failure;
                AllOfflineSummary.Text = _allOfflineLabel;
                AllOfflineDetails.Visibility = Visibility.Visible;
                if (_runtime == null && _uiState == RuntimeUiState.Idle)
                {
                    UpdateStatus(_allOfflineLabel);
                    UpdateTranslationProgress(null);
                }
                UpdateShellSummary();
            }
        }
    }

    private void BeginQueuedProject(GameProject project, bool retry, int number, int total)
    {
        project = _projects.FirstOrDefault(p => p.Id == project.Id) ?? project;
        _queueSummary.Begin(project);
        _queuedNumber = number;
        _queuedTotal = total;
        _queuedProject = project;
        _queuedRetry = retry;
        _manuallyPaused = false;
        SetProjectIndicator(project.Id,ProjectIndicatorState.Translating);
        AllOfflineDetails.Visibility = Visibility.Visible;
        UpdateQueuedProjectLabel(project);
        UpdateShellSummary();
    }

    private void UpdateQueuedProjectLabel(GameProject project)
    {
        _allOfflineLabel = _queueOnline != null ? _queueOnline.Name + " · " + UiText("在线预翻") + " · " + project.Title
            : UiText(_queuedRetry ? "重试 {0}/{1} · {2}" : "离线 {0}/{1} · {2}",
            _queuedNumber, _queuedTotal, project.Title);
        AllOfflineSummary.Text = QueueStatus;
    }

    private async Task<IOfflineProjectSession> OpenQueuedProjectAsync(GameProject project, CancellationToken token)
    {
        // Probe only the registered path before opening a library or a model.
        // A restored volume or directory can still succeed on the normal retry.
        if (_runningProjectId != project.Id || _runtime is null)
            await Task.Run(() => MissingOfflineGameException.Check(project.ExecutablePath), token);
        token.ThrowIfCancellationRequested();
        // Detect foreground startup BEFORE acquiring the library writer lease.
        while (_preparingHy || _runningProjectId == project.Id && _uiState is RuntimeUiState.Starting or RuntimeUiState.Stopping)
            await Task.Delay(100,token);
        token.ThrowIfCancellationRequested();
        if (_runningProjectId == project.Id && _runtime is { } foreground)
        {
            if (!foreground.UsesAdapter(_queueOnline?.AdapterFor(project))) throw new InvalidOperationException(UiText("需要处理"));
            return new QueuedSession(this,project,foreground,shared:true);
        }
        var settings = ReadSettings();
        settings.GameExecutable = project.ExecutablePath;
        settings.EnableDlss5 = _projects.FirstOrDefault(p=>p.Id==project.Id)?.EnableDlss5 ?? project.EnableDlss5;
        settings.SourceLanguage = project.SourceLanguage;
        settings.TargetLanguage = project.TargetLanguage;
        settings.UseHyTranslation();
        if (_queueOnline != null)
            settings.SessionAdapter = _queueOnline.AdapterFor(project);
        if (_runtime is { CpuOnly: false } || _uiState is RuntimeUiState.Starting or RuntimeUiState.Stopping
            || _stopTask != null || Volatile.Read(ref _queueAcceleratorOwners) != 0)
            settings.OfflineTranslationDevice = "cpu";
        var progress = new Progress<string>(text =>
        {
            if (_queuedProject?.Id == project.Id && _runtime == null && !_closingRequested)
                SessionHintTextBlock.Text = text;
        });
        bool reserve = settings.SessionAdapter == null && !string.Equals(settings.OfflineTranslationDevice, "cpu", StringComparison.OrdinalIgnoreCase);
        if (reserve) Interlocked.Increment(ref _queueAcceleratorOwners);
        try
        {
            if (WebGameFiles.IsPage(project.ExecutablePath))
            {
                var web = await Task.Run(() => WebGameTranslation.Open(settings, token), token);
                try
                {
                    if (settings.SessionAdapter == null && web.Completed < web.Total)
                        await PrepareHyModelAsync(((IProgress<string>)progress).Report,token,HyModels.Read(HyRoot));
                    return new WebOfflineLease(this, project, web, reserved:reserve);
                }
                catch { await web.DisposeAsync(); throw; }
            }
            if (_manualQueue && settings.SessionAdapter == null) await PrepareHyModelAsync(((IProgress<string>)progress).Report,token,HyModels.Read(HyRoot));
            var runtime = await Task.Run(() => TranslationRuntime.StartOfflineAsync(settings, progress, token), token);
            return new QueuedSession(this,project,runtime,reserved:reserve);
        }
        catch
        {
            if (reserve) Interlocked.Decrement(ref _queueAcceleratorOwners);
            throw;
        }
    }

    private sealed class QueuedSession(MainWindow owner, GameProject project, TranslationRuntime runtime,
        bool shared = false, bool reserved = false) : IOfflineProjectSession
    {
        internal TranslationRuntime Runtime => runtime;
        internal bool Foreground { get; set; } = shared;
        public bool OwnerStopping { get; set; }
        private bool _attached;
        public OfflineTranslationSnapshot Progress
        {
            get
            {
                var progress = runtime.OfflineProgressSnapshot;
                return owner._retryRuntime == runtime && owner._chapterRetryTask is { IsCompleted: false }
                    ? progress with { Enabled = true, WasCancelled = false, IsFinished = false, HasError = false } : progress;
            }
        }
        public int CachedLines => runtime.ActivitySnapshot.Catalog.Cached;
        public void Attach()
        {
            runtime.SetSequentialTranslation(owner.SequentialTranslationCheckBox.IsChecked == true);
            runtime.SetQueuedTranslationEnabled(true, sharedRetry: Foreground && owner._queuedRetry);
            if (!Foreground && !runtime.TryStartBackgroundWork()) throw new InvalidOperationException(owner.UiText("需要处理"));
            owner._queuedSession = this;
            _attached = true;
            if (owner._selectedProject?.Id == project.Id)
                _ = owner.OpenSelectedProjectActivityAsync(project, owner._projectSelectionGeneration);
            owner.UpdateShellSummary();
        }
        public void Detach()
        {
            if (!ReferenceEquals(owner._queuedSession,this)) return;
            owner._queuedSession = null;
            owner._manuallyPaused = false;
            if (OwnerStopping) return;
            var key = project.Id+"|"+project.SourceLanguage+"|"+project.TargetLanguage;
            var progress = Progress;
            owner._progressHistory.Remember(key, new(runtime.ProgressSnapshot, progress.Failure, owner._queuedRetry,
                runtime.TranslationGroups, runtime.TranslationDetails, progress.FaultStage),
                owner._runtime == null ? null : owner._progressOwnerKey);
        }
        public async ValueTask DisposeAsync()
        {
            // A foreground lease survives the end of the queue. Releasing its
            // offline producer must not disconnect the active game or bridge.
            try
            {
                if (OwnerStopping) return;
                if (!Foreground) await runtime.DisposeAsync();
                else if (_attached)
                {
                    try { runtime.SetOfflineTranslationEnabled(false); }
                    catch (ObjectDisposedException) { }
                }
            }
            finally
            {
                if (reserved) Interlocked.Decrement(ref owner._queueAcceleratorOwners);
            }
        }
    }

    private void EndQueuedProject(OfflineProjectResult result)
    {
        _queuedProject = null;
        _queueSummary.End(result.Project.Id, result);
        if (_runningProjectId != result.Project.Id)
            SetProjectIndicator(result.Project.Id, result.NeedsRetry ? ProjectIndicatorState.Failed
                : result.Outcome == OfflineProjectOutcome.Stopped ? ProjectIndicatorState.Stopped
                : ProjectIndicatorState.Completed);
    }

    private string DescribeOfflineResult(OfflineProjectResult result)
    {
        var reason = UiText(result.Outcome switch
        {
            OfflineProjectOutcome.Completed => "已完成",
            OfflineProjectOutcome.Cached => "已有完整译文，已跳过",
            OfflineProjectOutcome.Paused => "离线已暂停",
            OfflineProjectOutcome.Stalled => "五分钟无进度，已跳过",
            OfflineProjectOutcome.ReleaseTimeout => "释放超时，后台继续清理",
            OfflineProjectOutcome.Empty => "未找到可离线翻译的文本",
            OfflineProjectOutcome.Stopped => "已停止",
            OfflineProjectOutcome.Incomplete => "仍有未译文本",
            OfflineProjectOutcome.Failed => OfflineProgressPresentation.FaultLabel(result.FaultStage),
            _ => "需要处理"
        });
        return reason
            + (result.Failure is { } failure ? " · " + DescribeOfflineFailure(failure) : "")
            + (string.IsNullOrWhiteSpace(result.Detail) ? "" : " · " + ActivityRow.Clip(result.Detail, 250));
    }

    private async void AllOfflineDetailsClicked(object sender, RoutedEventArgs args)
    {
        var rows = _queueSummary.Snapshot(_projects.Where(project => _queueIds.Contains(project.Id)));
        var running = _allOfflineCancellation?.IsCancellationRequested == false;
        string Describe(OfflineQueueSummary<OfflineProjectResult>.Row row)
        {
            var state = row.Result is { } result
                ? DescribeOfflineResult(result) + (running && !result.Retry && result.NeedsRetry
                    ? " · " + UiText("等待队列重试") : "")
                : row.Attempts == 0 ? UiText(running ? "待处理" : "未处理")
                : UiText(!AllOfflineActive ? "已停止" : !running ? "正在停止…"
                    : _manuallyPaused ? "离线已暂停" : "进行中");
            return row.DisplayName + " · " + state + " · " + UiText("尝试 {0} 次", row.Attempts)
                + (row.Total > 0 ? " · " + UiText("已翻译 {0:N0}/{1:N0} 行", row.Completed, row.Total) : "");
        }
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            Text = QueueStatus + "\n\n" + string.Join("\n", rows.Select(Describe)) };
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot, Title = UiText("全部离线翻译"),
            Content = new ScrollViewer { Content = details, MaxHeight = 380 },
            CloseButtonText = UiText("关闭"), DefaultButton = ContentDialogButton.Close
        };
        try { await dialog.ShowAsync(); }
        catch (System.Runtime.InteropServices.COMException) { }
    }
}
