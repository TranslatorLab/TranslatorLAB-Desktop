using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private readonly ProgressPanelHistory _progressHistory = new();
    private readonly UISettings _progressUiSettings = new();
    private string? _progressOwnerKey;

    private string? SelectedProgressKey() => _selectedProject is null ? null : _selectedProject.Id + "|"
        + SelectedTag(SourceLanguageComboBox, "en") + "|" + SelectedTag(TargetLanguageComboBox, "zh-CN");

    private void ResetTranslationProgress()
    {
        _progressOwnerKey = SelectedProgressKey();
        if (_progressOwnerKey is not null) _progressHistory.Remove(_progressOwnerKey);
    }

    private void RememberTranslationProgress(TranslationRuntime runtime)
    {
        if (_progressOwnerKey is null) return;
        var offline = runtime.SessionMode == TranslationSessionMode.OfflineOnly ? runtime.OfflineProgressSnapshot : null;
        _progressHistory.Remember(_progressOwnerKey, new(runtime.ProgressSnapshot, offline?.Failure,
            Groups: runtime.TranslationGroups, Details: runtime.TranslationDetails, FaultStage: offline?.FaultStage));
    }

    private void UpdateTranslationProgress(TranslationRuntimeActivitySnapshot? activity)
    {
        if (!_componentsReady || _windowClosed || PrimaryProgressLane is null || _previewMode) return;
        if (_webStop != null && _webProgress != null)
        {
            RenderTranslationProgress(_webProgress, null, RuntimeUiState.Running);
            return;
        }
        if (_runtime == null && _webLease is { } web)
        {
            var current = web.Progress;
            RenderTranslationProgress(new(current.TotalLines, current.CompletedLines, IsCatalogInitialized:true),
                null, RuntimeUiState.Running, new(current.Enabled,false,false,current.RemainingLines,true,current.IsFinished),current.Failure,false,current.FaultStage);
            return;
        }
        if (_runtime == null && _queuedSession is { OwnerStopping: false } session)
        {
            var state = session.Progress;
            RenderTranslationProgress(session.Runtime.ProgressSnapshot,session.Runtime.ActivitySnapshot,
                RuntimeUiState.Running,new(state.Enabled,state.IsScanning,state.PrioritizingLiveText,
                    state.RemainingLines,true,state.IsFinished), state.Failure, _queuedRetry, state.FaultStage,
                session.Runtime.UsesApi || _manuallyPaused ? null : session.Runtime.TranslationGroups);
            return;
        }
        if (_runtime is { } runtime) RememberTranslationProgress(runtime);
        var key = _runningProjectId is not null ? _progressOwnerKey : SelectedProgressKey();
        var remembered = key is not null && _progressHistory.TryGetValue(key, out var found) ? found : null;
        var offline = _runtime is { } owned && (owned.OfflineTranslationEnabled
            || owned.SessionMode == TranslationSessionMode.OfflineOnly) ? owned.OfflineProgressSnapshot : null;
        RenderTranslationProgress(remembered?.Progress, activity, _uiState,
            offline is null ? _startingOffline ? new(true, true, false, 0, true) : null
                : new(offline.Enabled, offline.IsScanning, offline.PrioritizingLiveText,
                    offline.RemainingLines, _runtime!.SessionMode == TranslationSessionMode.OfflineOnly, offline.IsFinished),
            remembered?.Failure, remembered?.Retried == true, remembered?.FaultStage,
            _runtime is { UsesApi:false } && key == _progressOwnerKey ? remembered?.Groups : null);
    }

    private string DescribeOfflineFailure(OfflineFailureSummary failure)
    {
        var details = new List<string> { UiText("项目仍有 {0:N0} 行未译", failure.RemainingLines) };
        if (failure.RemainingByKind is { } counts)
        {
            foreach (var (kind, count) in counts.OrderByDescending(pair => pair.Value))
            {
                var format = kind switch
                {
                    "dialogue" => "对白 {0:N0} 行",
                    "menu" => "选项 {0:N0} 行",
                    "name" => "名称 {0:N0} 行",
                    "ui" => "界面 {0:N0} 行",
                    "description" => "说明 {0:N0} 行",
                    _ => "其他 {0:N0} 行"
                };
                details.Add(UiText(format, count));
            }
        }
        foreach (var issue in failure.Chapters)
        {
            var reason = UiText(UiStrings.ChapterFailureReason(issue.Code));
            details.Add(UiText("第 {0} 章共 {1:N0} 行，{2}", issue.Chapter, issue.ChapterRows, reason));
        }
        if (failure.FailedChapters > failure.Chapters.Count)
            details.Add(UiText("另有 {0:N0} 章未完成", failure.FailedChapters - failure.Chapters.Count));
        return string.Join(" · ", details);
    }

    private void RenderTranslationProgress(TranslationProgressSnapshot? progress, TranslationRuntimeActivitySnapshot? activity,
        RuntimeUiState state, OfflineProgressPresentation? offline = null, OfflineFailureSummary? failure = null,
        bool retried = false, OfflineFaultStage? faultStage = null, TranslationGroupsSnapshot? groups = null)
    {
        var known = progress?.IsCatalogInitialized == true;
        var total = progress?.TotalKnownLines ?? 0;
        TotalLinesValue.Text = known ? UiText("总计 {0:N0} 行", total) : UiText("总计 — 行");
        ToolTipService.SetToolTip(TotalLinesValue, UiText("当前已发现并纳入翻译的去重文本；新文本出现时，总数会更新。"));
        var running = state == RuntimeUiState.Running;
        var offlinePaused = running && offline is { Enabled: false, OfflineOnly: true };
        var languagePaused = running && _runtime?.SessionMode == TranslationSessionMode.LiveAttached
            && _runtime.NativeLanguagePaused;
        var starting = state == RuntimeUiState.Starting;
        var stopping = state is RuntimeUiState.Stopping or RuntimeUiState.Closing;
        var history = progress is not null;
        PrimaryProgressLabel.Text = VisibleOnline?.Name ?? (_runtime?.UsesApi==true?"API":UiText("HY 翻译"));
        var translated = progress?.TranslatedLines ?? 0;
        var primarySpeed = progress?.AverageLinesPerSecond ?? 0;
        var primaryProviders = activity?.Providers.ToArray() ?? [];
        var health = ProviderHealthPresentation.Visible(running ? activity?.ProviderHealth : null);

        void RenderLane(long completed, double average, IReadOnlyList<TranslationServiceActivity> providers)
        {
            var ring = PrimaryProgressRing;
            var icon = PrimaryProgressIcon;
            var phase = PrimaryProgressPhase;
            var count = PrimaryCompletedValue;
            var percent = PrimaryPercentValue;
            var speed = PrimarySpeedValue;
            var bar = PrimaryProgressBar;
            var terminalFailure = faultStage.HasValue || failure != null || running && offline?.OfflineOnly == true
                && activity?.Catalog is { Processed: true, HasError: true };
            var allDone = !terminalFailure && offline?.CanShowCompletion != false
                && known && total > 0 && completed >= total;
            var laneHealth = health.FirstOrDefault();
            var waiting = running && !terminalFailure && !allDone && (laneHealth?.State == TranslationProviderAvailability.CoolingDown
                || providers.Count > 0 && providers.All(p => p.ActiveRequests == 0 && p.WaitingRequests > 0));
            // A disabled/cooling primary provider must not also mark healthy refinement failed.
            var failed = terminalFailure || running && !allDone && (laneHealth?.State == TranslationProviderAvailability.RequiresAction
                || health.Length == 0 && activity?.IsProviderCircuitOpen == true);
            var probing = running && !allDone && laneHealth?.State == TranslationProviderAvailability.Probing;
            var scanning = starting || running && (!known || offline?.IsScanning == true);
            var stopped = !terminalFailure && !allDone && (stopping || !running && !starting && history);
            var busy = !languagePaused && !offlinePaused && !allDone && !waiting && !failed && !stopped && (!known || total > 0) && (running || starting);
            var phaseText = languagePaused ? "等待文字桥更新" : stopped ? "已停止" : allDone ? "已完成" : failed ? "需要处理"
                : waiting ? "等待服务" : probing ? "正在确认恢复" : scanning ? "扫描中"
                : running && total == 0 ? "等待文本" : running ? "进行中" : "待开始";
            phase.Text = UiText(!allDone && !failed && !waiting && !probing && !stopped && !languagePaused
                && offline?.Phase is { } offlinePhase ? offlinePhase : phaseText);
            var animate = busy && _progressUiSettings.AnimationsEnabled;
            ring.IsActive = animate;
            ring.Visibility = animate ? Visibility.Visible : Visibility.Collapsed;
            icon.Visibility = animate ? Visibility.Collapsed : Visibility.Visible;
            icon.Glyph = stopped ? "\uE71A" : allDone ? "\uE73E" : failed ? "\uE7BA" : offlinePaused ? "\uE769" : waiting ? "\uE823" : "\uE768";
            var cause = failure?.ServiceError ?? (running && failed ? VisibleOnline?.Error : null);
            var hint = failed ? cause.HasValue ? ServiceProblem(cause.Value)
                : failure!=null ? DescribeOfflineFailure(failure) : faultStage.HasValue
                ? UiText(OfflineProgressPresentation.FaultLabel(faultStage))
                : UiText("请查看运行记录，处理问题后重试。") : null;
            if (hint!=null && VisibleOnline is { } online && cause.HasValue) hint+="\n"+RequestStatus(online);
            foreach(var target in new FrameworkElement[]{PrimaryProgressStatus,icon,phase})
            {
                if(!Equals(ToolTipService.GetToolTip(target),hint)) ToolTipService.SetToolTip(target,hint);
                AutomationProperties.SetHelpText(target,hint??"");
            }
            completed = Math.Clamp(completed, 0, total);
            var ratio = known && total > 0 ? Math.Clamp(100d * completed / total, 0, 100) : 0;
            // Never round an unfinished lane up to 100%.
            var visibleRatio = allDone ? 100 : Math.Floor(ratio * 10) / 10;
            count.Text = known ? UiText("已翻译 {0:N0} 行", completed)
                : UiText("已翻译 — 行");
            percent.Text = known && total > 0 ? visibleRatio.ToString("0.#", CultureInfo.CurrentCulture) + "%" : "—";
            average = double.IsFinite(average) ? Math.Max(0, average) : 0;
            speed.Text = history ? UiText("平均 {0} 行/秒", average.ToString(average < 1 ? "0.00" : "0.0", CultureInfo.CurrentCulture)) : UiText("平均 — 行/秒");
            bar.IsIndeterminate = !languagePaused && !offlinePaused && scanning && !failed && !waiting && _progressUiSettings.AnimationsEnabled;
            bar.ShowPaused = stopped || waiting || languagePaused || offlinePaused;
            bar.ShowError = failed;
            bar.Value = ratio;
            AutomationProperties.SetName(bar, UiText("翻译完成进度") + " · " + count.Text + " · " + percent.Text);
            ToolTipService.SetToolTip(count, UiText("包含可用译文与缓存；同一句重试不会重复计数。"));
            ToolTipService.SetToolTip(speed, UiText("本次新增完成行数 ÷ 会话运行时间，包含服务等待；不计启动前缓存，停止后保留平均值。"));
        }
        RenderLane(translated, primarySpeed, primaryProviders);

        if(_justConnected!=null && (running || starting || !ReferenceEquals(CurrentOnline,_justConnected)))_justConnected=null;
        if(_justConnected is { } recent && recent.Sample!=null)
        {
            SessionHintTextBlock.Text=UiText("接入成功 · The door is open. → {0}",recent.Sample)+" · "+RequestStatus(recent);
            ToolTipService.SetToolTip(SessionHintTextBlock,ConnectionResult(recent));
            return;
        }

        if ((failure != null || faultStage.HasValue) && !languagePaused)
        {
            var issue = failure != null ? DescribeOfflineFailure(failure)
                : UiText(OfflineProgressPresentation.FaultLabel(faultStage));
            if(failure?.ServiceError is { } reason) issue=ServiceProblem(reason)+" · "+issue;
            SessionHintTextBlock.Text = (retried ? UiText("队列已重试一次") + " · " : "") + issue;
            ToolTipService.SetToolTip(SessionHintTextBlock, SessionHintTextBlock.Text);
            return;
        }

        var normalHint = starting ? UiText("正在发现可翻译文本，已有译文会优先载入。")
            : !history ? UiText("开始后显示翻译进度与平均速度。")
            : UiText("已译含缓存 · 本次新增 {0:N0} 行 · 已运行 {1}", progress!.SessionNewlyTranslatedLines,
                TimeSpan.FromSeconds(Math.Max(0, Math.Min(progress.SessionElapsedSeconds, TimeSpan.MaxValue.TotalSeconds - 1))).ToString(@"hh\:mm\:ss"));
        // The composer always belongs to the running project, even while another project's logs are selected.
        // Replace this bounded current status every timer tick; never append countdowns to observation logs.
        var healthSummary = ProviderHealthPresentation.Summary(health, DateTimeOffset.UtcNow, _effectiveUiLanguage);
        var offlineHint = AllOfflineActive && _runtime == null ? QueueStatus
            : offline is not null && (offline.Enabled || offline.OfflineOnly)
            ? UiText(offline.Hint, Math.Max(0, offline.RemainingLines)) : null;
        // The line count and speed above are verified only. Show generation
        // separately even when the user has collapsed the chapter directory.
        if (running && known && !languagePaused && healthSummary.Length == 0 &&
            offline is { Enabled:true, IsScanning:false, IsFinished:false } &&
            TranslationGroupPresentation.GenerationHint(groups, _effectiveUiLanguage) is { } preview)
        {
            SessionHintTextBlock.Text = preview;
            ToolTipService.SetToolTip(SessionHintTextBlock, preview + "\n" + offlineHint + "\n" + normalHint);
            return;
        }
        SessionHintTextBlock.Text = languagePaused
            ? UiText("游戏文字桥需要更新。请保存进度后正常退出游戏，再开始翻译。")
            : healthSummary.Length > 0 ? healthSummary : offlineHint is not null ? offlineHint + " · " + normalHint : normalHint;
        ToolTipService.SetToolTip(SessionHintTextBlock, offlineHint is not null ? SessionHintTextBlock.Text
            : healthSummary.Length > 0 ? healthSummary + "\n" + normalHint
            : UiText("进度以当前已发现的文本为准；游戏后续出现新文本时会继续翻译。"));
    }

    

    private void ProgressLaneSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is not Grid || PrimaryProgressMetrics is null || PrimaryProgressBar is null) return;
        var compact = args.NewSize.Width < 580;
        Grid.SetRow(PrimaryProgressMetrics, compact ? 1 : 0);
        Grid.SetColumn(PrimaryProgressMetrics, compact ? 0 : 1);
        Grid.SetColumnSpan(PrimaryProgressMetrics, compact ? 2 : 1);
        Grid.SetRow(PrimaryProgressBar, compact ? 2 : 1);
    }
}
