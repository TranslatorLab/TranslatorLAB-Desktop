using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private CancellationTokenSource? _allOfflineCancellation;
    private Task? _allOfflineTask;
    private bool AllOfflineActive => _allOfflineCancellation != null;
    private readonly List<OfflineProjectResult> _allOfflineResults = [];
    private int _allOfflineTotal;
    private string _allOfflineLabel = "";

    private void SyncAllOfflineButton()
    {
        if (AllOfflineButton == null) return;
        var stopping = _allOfflineCancellation?.IsCancellationRequested == true;
        AllOfflineButton.IsEnabled = !_closingRequested && !stopping;
        AllOfflineButtonText.Text = UiText(stopping ? "正在停止…" : AllOfflineActive ? "停止全部" : "全部离线翻译");
        AllOfflineIcon.Glyph = AllOfflineActive ? "\uE71A" : "\uE8B7";
        var hint = UiText(AllOfflineActive ? "停止全部离线翻译，保留已有译文。"
            : "依次扫描已添加的游戏，跳过已有译文，最后重试未完成项目一次。不会启动游戏。");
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
        if (!CanUpdate || _uiState != RuntimeUiState.Idle || _preparingHy || _projectStoreBlocked
            || _exportingLanguagePack || _removingProject || _runtimeGate.CurrentCount == 0)
        {
            UpdateStatus(UiText("请先结束当前会话或等待正在进行的操作完成，再开始全部离线翻译。"));
            return;
        }
        if (_projects.Count == 0) { UpdateStatus(UiText("先添加一个游戏项目")); return; }
        if (!CommitSelectedProjectSettings()) return;
        // Snapshot all registered projects, independent of filtering and list selection.
        var projects = _projects.OrderByDescending(p => p.LastOpened)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        _allOfflineResults.Clear();
        _allOfflineTotal = projects.Length;
        _allOfflineCancellation = new();
        _uiState = RuntimeUiState.Starting;
        _allOfflineTask = RunAllOfflineAsync(projects, _allOfflineCancellation);
        await _allOfflineTask;
    }

    private async Task StopAllOfflineAsync()
    {
        if (_allOfflineCancellation is not { } cancellation || _allOfflineTask is not { } task) return;
        if (!cancellation.IsCancellationRequested)
        {
            _ = cancellation.CancelAsync().ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            _allOfflineLabel = UiText("正在停止…");
            AllOfflineSummary.Text = _allOfflineLabel;
            SetStoppingState(_allOfflineLabel);
        }
        await task;
    }

    private async Task RunAllOfflineAsync(GameProject[] projects, CancellationTokenSource stop)
    {
        await Task.Yield(); // Publish the stop owner before opening any project.
        string? failure = null;
        var report = new OfflineQueueReport(System.IO.Path.Combine(TestUserDataProfile.LocalRoot, "diagnostics"), projects.Length);
        try
        {
            RefreshRemovalButtons();
            await new OfflineProjectQueue { OnProgress = report.Progress }.RunAsync(projects, OpenQueuedProjectAsync,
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
            _startingOffline = false;
            _uiState = _closingRequested ? RuntimeUiState.Closing : RuntimeUiState.Idle;
            ClearPendingRuntimeUi();
            ClearRunningProject();
            RefreshRemovalButtons();
            if (!_closingRequested)
            {
                var final = _allOfflineResults.GroupBy(r => r.Project.Id).Select(g => g.Last()).ToArray();
                var done = final.Count(r => r.Outcome == OfflineProjectOutcome.Completed);
                var cached = final.Count(r => r.Outcome == OfflineProjectOutcome.Cached);
                var unresolved = final.Count(r => r.NeedsRetry);
                _allOfflineLabel = UiText(stopped || failure != null ? "已停止" : "队列已结束") + " · "
                    + UiText("完成 {0}，已译跳过 {1}，未完成 {2}，未处理 {3}", done, cached, unresolved,
                        _allOfflineTotal - done - cached - unresolved);
                if (failure != null) _allOfflineLabel += " · " + failure;
                AllOfflineSummary.Text = _allOfflineLabel;
                AllOfflineDetails.Visibility = Visibility.Visible;
                StopButton.Content = UiText("停止");
                SetRunningState(false, _allOfflineLabel);
            }
        }
    }

    private void BeginQueuedProject(GameProject project, bool retry, int number, int total)
    {
        _lifecycleGeneration++;
        ClearPendingRuntimeUi();
        _uiState = RuntimeUiState.Starting;
        _startingOffline = true;
        _runningProjectId = project.Id;
        _runningProjectName = project.DisplayName;
        _runningLanguageSummary = project.SourceLanguage + " → " + project.TargetLanguage;
        _progressOwnerKey = project.Id + "|" + project.SourceLanguage + "|" + project.TargetLanguage;
        _progressHistory.Remove(_progressOwnerKey);
        _allOfflineLabel = UiText(retry ? "重试 {0}/{1} · {2}" : "离线 {0}/{1} · {2}", number, total, project.DisplayName);
        AllOfflineDetails.Visibility = Visibility.Visible;
        AllOfflineSummary.Text = _allOfflineLabel;
        SetRunningState(true, _allOfflineLabel);
    }

    private async Task<IOfflineProjectSession> OpenQueuedProjectAsync(GameProject project, CancellationToken token)
    {
        var settings = ReadSettings();
        settings.GameExecutable = project.ExecutablePath;
        settings.SourceLanguage = project.SourceLanguage;
        settings.TargetLanguage = project.TargetLanguage;
        settings.UseHyTranslation();
        var generation = _lifecycleGeneration;
        var progress = new StartupUiProgress(this, generation);
        // Offline preflight checks installed files. Never open setup, download, or start a game here.
        var runtime = await Task.Run(() => TranslationRuntime.StartOfflineAsync(settings, progress, token), token);
        // A delayed startup may outlive the caller. Only the queue's Attach path
        // is allowed to publish a runtime on the UI thread.
        return new QueuedSession(this, project, runtime);
    }

    private sealed class QueuedSession(MainWindow owner, GameProject project, TranslationRuntime runtime)
        : IOfflineProjectSession
    {
        public OfflineTranslationSnapshot Progress => runtime.OfflineProgressSnapshot;
        public int CachedLines => runtime.ActivitySnapshot.Catalog.Cached;
        public void Attach()
        {
            owner._runtime = runtime;
            owner._startingOffline = false;
            owner._uiState = RuntimeUiState.Running;
            if (!runtime.TryStartBackgroundWork()) throw new InvalidOperationException(owner.UiText("需要处理"));
            if (owner._selectedProject?.Id == project.Id)
                _ = owner.OpenSelectedProjectActivityAsync(project, owner._projectSelectionGeneration);
            owner.UpdateShellSummary();
        }
        public void Detach()
        {
            if (!ReferenceEquals(owner._runtime, runtime)) return;
            owner._runtime = null;
            owner._lifecycleGeneration++;
            owner.ClearPendingRuntimeUi();
            owner.RememberTranslationProgress(runtime);
        }
        public async ValueTask DisposeAsync() => await runtime.DisposeAsync();
    }

    private void EndQueuedProject(OfflineProjectResult result)
    {
        _lifecycleGeneration++;
        ClearPendingRuntimeUi();
        _allOfflineResults.Add(result);
        _runningProjectId = null;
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
            _ => "需要处理"
        });
        return (result.Retry ? UiText("重试") + " · " : "") + result.Project.DisplayName + " · " + reason
            + (string.IsNullOrWhiteSpace(result.Detail) ? "" : " · " + ActivityRow.Clip(result.Detail, 250));
    }

    private async void AllOfflineDetailsClicked(object sender, RoutedEventArgs args)
    {
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            Text = _allOfflineLabel + "\n\n" + string.Join("\n", _allOfflineResults.Select(DescribeOfflineResult)) };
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
