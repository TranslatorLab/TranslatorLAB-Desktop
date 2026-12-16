using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private readonly ObservableCollection<ActivityRow> _visibleServiceActivity = [];
    private DispatcherTimer? _serviceStateTimer;
    private bool _servicePanelOpen;
    private bool _serviceReady;
    private LogViewportFollower? _serviceViewportFollower;
    private PointerEventHandler? _serviceScrollbarHandler;
    private PointerEventHandler? _serviceWheelHandler;
    private KeyEventHandler? _serviceKeyHandler;

    private void InitializeServiceWorkspace()
    {
        ServiceActivityList.ItemsSource = _visibleServiceActivity;
        _serviceViewportFollower = new LogViewportFollower(ServiceActivityList,
            () => _serviceReady && !_windowClosed && !_closingRequested && _servicePanelOpen
                && FollowServiceToggle.IsChecked == true && _visibleServiceActivity.Count > 0);
        _serviceWheelHandler = ServiceActivityPointerWheelChanged;
        _serviceKeyHandler = ServiceActivityKeyDown;
        ServiceActivityList.AddHandler(UIElement.PointerWheelChangedEvent, _serviceWheelHandler, true);
        ServiceActivityList.AddHandler(UIElement.KeyDownEvent, _serviceKeyHandler, true);
        _serviceScrollbarHandler = ServiceActivityScrollbarPressed;
        ServiceActivityList.AddHandler(UIElement.PointerPressedEvent, _serviceScrollbarHandler, true);
        _serviceReady = true;
        if (!_previewMode)
        {
            _serviceStateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _serviceStateTimer.Tick += ServiceStateTick;
            _serviceStateTimer.Start();
        }
    }

    private void ServiceStateTick(object? sender, object args)
    {
        UpdateCurrentWorkAndServices();

    }

    private void ServiceActivityClicked(object sender, RoutedEventArgs args)
    {
        if (_servicePanelOpen) { CloseServiceActivity(); return; }
        CloseSettingsOverlay();
        _servicePanelOpen = true;
        ServiceOverlay.Visibility = Visibility.Visible;
        UpdateServicePanelLayout();
        RefreshServiceActivities();
        UpdateCurrentWorkAndServices();
        CloseServiceButton.Focus(FocusState.Programmatic);
    }

    private void CloseServiceClicked(object sender, RoutedEventArgs args) => CloseServiceActivity();

    private void CloseServiceActivity()
    {
        _servicePanelOpen = false;
        _serviceViewportFollower?.RequestFollow();
        ServiceOverlay.Visibility = Visibility.Collapsed;
        ServiceColumn.Width = new GridLength(0);
    }

    private void UpdateServicePanelLayout()
    {
        if (!_componentsReady || ServiceOverlay is null) return;
        var available = Math.Max(0, RootGrid.ActualWidth - (_sidebarExpanded ? 242 : 0));
        var docked = _servicePanelOpen && available >= 1040;
        ServiceColumn.Width = new GridLength(docked ? 390 : 0);
        Grid.SetColumn(ServiceOverlay, docked ? 2 : 1);
        ServiceOverlay.Width = Math.Min(390, available);
    }

    private void ServiceFilterChanged(object sender, object args)
    {
        if (_serviceReady) RefreshServiceActivities();
    }

    private void ServiceActivityPointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (args.GetCurrentPoint(ServiceActivityList).Properties.MouseWheelDelta > 0) FollowServiceToggle.IsChecked = false;
    }

    private void ServiceActivityKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.Home or Windows.System.VirtualKey.Up)
            FollowServiceToggle.IsChecked = false;
    }

    private void ServiceActivityScrollbarPressed(object sender, PointerRoutedEventArgs args)
    {
        if (IsLogScrollbar(args.OriginalSource, ServiceActivityList)) FollowServiceToggle.IsChecked = false;
    }

    private void FollowServiceChanged(object sender, RoutedEventArgs args)
    {
        if (_serviceReady) _serviceViewportFollower?.RequestFollow();
    }

    private void RefreshServiceActivities()
    {
        if (!_serviceReady || !_servicePanelOpen) return;
        var filter = SelectedTag(ServiceFilterComboBox, "all");
        var desired = _selectedProject is not null && _projectActivity.TryGetValue(_selectedProject.Id, out var buffer)
            ? buffer.Rows.Where(row => row.IsServiceActivity && (filter == "all"
                || row.Provider.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray()
            : [];
        // Reconcile bounded rows so arriving events do not reset scroll/selection.
        var keys = desired.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        for (var i = _visibleServiceActivity.Count - 1; i >= 0; i--)
            if (!keys.Contains(_visibleServiceActivity[i].Key)) _visibleServiceActivity.RemoveAt(i);
        var added = false;
        for (var i = 0; i < desired.Length; i++)
        {
            if (i < _visibleServiceActivity.Count && _visibleServiceActivity[i].Key == desired[i].Key) continue;
            _visibleServiceActivity.Insert(i, desired[i]);
            added = true;
        }
        ServiceEmptyTextBlock.Visibility = desired.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ServiceEmptyTextBlock.Text = UiText("尚无服务请求。开始翻译后，API 与 CLI 的提交、返回和异常会显示在这里。");
        if (added && _servicePanelOpen && FollowServiceToggle.IsChecked == true)
            _serviceViewportFollower?.RequestFollow();
    }

    private void UpdateCurrentWorkAndServices()
    {
        if (!_componentsReady || !_serviceReady || _windowClosed) return;
        ServiceProjectTextBlock.Text = _selectedProject?.DisplayName ?? UiText("选择一个游戏项目");
        var snapshot = _runtime?.ActivitySnapshot;
        var offlineSnapshot = _runtime?.OfflineProgressSnapshot;
        var offlineOnly = _runtime?.SessionMode == TranslationSessionMode.OfflineOnly;
        var languagePaused = !offlineOnly && _runtime?.NativeLanguagePaused == true;
        var offline = offlineSnapshot is not null && (offlineSnapshot.Enabled || offlineOnly)
            ? new OfflineProgressPresentation(offlineSnapshot.Enabled, offlineSnapshot.IsScanning,
                offlineSnapshot.PrioritizingLiveText, offlineSnapshot.RemainingLines, offlineOnly) : null;
        var health = ProviderHealthPresentation.Visible(_uiState == RuntimeUiState.Running ? snapshot?.ProviderHealth : null);
        var healthSummary = ProviderHealthPresentation.Summary(health, DateTimeOffset.UtcNow, _effectiveUiLanguage);
        UpdateTranslationProgress(snapshot);
        if (_runningProjectId is not null)
        {
            var state = _uiState switch
            {
                RuntimeUiState.Idle or RuntimeUiState.Stopping or RuntimeUiState.Closing => ProjectIndicatorState.Stopped,
                RuntimeUiState.Starting => ProjectIndicatorState.Translating,
                _ when offlineOnly && _runtime?.OfflineTranslationEnabled == false => ProjectIndicatorState.Stopped,
                _ when languagePaused => ProjectIndicatorState.Waiting,
                _ when snapshot?.IsProviderCircuitOpen == true => ProjectIndicatorState.Failed,
                _ when snapshot?.ActiveProviderRequests > 0 => ProjectIndicatorState.Translating,
                _ when health.Any(item => item.State == TranslationProviderAvailability.RequiresAction) => ProjectIndicatorState.Failed,
                _ when health.Any(item => item.State == TranslationProviderAvailability.CoolingDown) => ProjectIndicatorState.Waiting,
                _ when snapshot?.WaitingProviderRequests > 0 => ProjectIndicatorState.Waiting,
                _ when snapshot?.PendingRequests > 0 || snapshot?.QueuedRequests > 0 => ProjectIndicatorState.Translating,
                _ when snapshot?.Catalog.HasError == true || snapshot?.Catalog.Failed > 0 => ProjectIndicatorState.Failed,
                _ when snapshot?.KnownCatalogCompleted == true => ProjectIndicatorState.Completed,
                _ => ProjectIndicatorState.Waiting,
            };
            SetProjectIndicator(_runningProjectId, state);
        }
        var selectedIsRunning = _selectedProject is not null && _selectedProject.Id == _runningProjectId;
        CurrentWorkTextBlock.Text = _previewMode ? UiText("HY 正在翻译当前画面并准备后续文本 · 示例")
            : selectedIsRunning ? _uiState == RuntimeUiState.Running
                ? languagePaused ? UiText("游戏文字桥需要更新。请保存进度后正常退出游戏，再开始翻译。")
                    : healthSummary.Length > 0 ? healthSummary : offline is not null ? UiText(offline.Hint, Math.Max(0, offline.RemainingLines))
                    : UiText("正在翻译游戏文本，已有译文优先载入；新的结果会显示在下方。")
                : StatusSummary(StatusTextBlock.Text)
            : _selectedProject is null ? UiText("添加一个游戏项目，开始同步翻译。")
            : UiText("当前查看此游戏的运行记录。");
        var live = selectedIsRunning ? snapshot : null;
        var visibleHealth = selectedIsRunning ? health : [];
        ServiceLiveStateTextBlock.Text = _previewMode ? UiText("示例活动 · 未连接真实服务")
            : live is null ? UiText("此项目当前没有运行中的翻译服务")
            : languagePaused ? UiText("等待文字桥更新")
            : offlineOnly && _runtime?.OfflineTranslationEnabled == false ? UiText("离线已暂停")
            : visibleHealth.Any(item => item.State == TranslationProviderAvailability.RequiresAction) ? UiText("有服务需要处理，已有译文继续可用。")
            : visibleHealth.Length > 0 ? UiText("有服务正在等待恢复，已有译文继续可用。")
            : live.IsProviderCircuitOpen || (live.ActiveProviderRequests == 0 && live.WaitingProviderRequests == 0
                && live.PendingRequests == 0 && live.QueuedRequests == 0 && (live.Catalog.HasError || live.Catalog.Failed > 0))
                ? UiText("服务暂不可用，请查看异常记录")
            : UiText("执行 {0}  ·  等待通道 {1}  ·  待处理 {2}", live.ActiveProviderRequests, live.WaitingProviderRequests, live.PendingRequests);
        var providers = live?.Providers ?? [];
        var healthProviders = visibleHealth.Select(item => item.Provider).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var serviceLines = visibleHealth.Select(item => ProviderHealthPresentation.Format(item, DateTimeOffset.UtcNow, _effectiveUiLanguage))
            .Concat(providers.Where(provider => !healthProviders.Contains(provider.Provider)).Select(provider =>
                UiText("{0} · {1} · 执行 {2} / 等待 {3}", provider.Provider, ServiceStageLabel(provider.Stage), provider.ActiveRequests, provider.WaitingRequests))).ToArray();
        ServiceProviderStateTextBlock.Text = serviceLines.Length == 0
            ? _previewMode ? UiText("HY-MT2：正在翻译当前剧情（示例）")
                : offline is { Enabled: true, IsScanning: false, RemainingLines: 0 }
                    && offlineSnapshot?.TotalLines > 0 && live?.Catalog.HasError != true
                    && live?.Catalog.Failed == 0 ? UiText("全项目已知文本已翻译；已有译文可在游戏中使用。")
                : live?.KnownCatalogCompleted == true ? UiText("已处理当前已知目录，继续等待游戏的新文本。")
                : UiText("暂无进行中的 HY 翻译请求")
            : string.Join("\n", serviceLines);
        ToolTipService.SetToolTip(CurrentWorkTextBlock, CurrentWorkTextBlock.Text);
    }

    private string ServiceStageLabel(TranslationRequestStage stage) => stage switch
    {
        TranslationRequestStage.PreparingRequest => UiText("正在准备请求"),
        TranslationRequestStage.WaitingForResponseHeaders => UiText("等待服务响应"),
        TranslationRequestStage.ResponseHeadersReceived => UiText("已收到响应头"),
        TranslationRequestStage.ReceivingResponseBody => UiText("正在接收译文"),
        TranslationRequestStage.ParsingResponse => UiText("正在核对译文"),
        TranslationRequestStage.Completed => UiText("请求已完成"),
        TranslationRequestStage.BranchDegraded => UiText("部分服务不可用"),
        TranslationRequestStage.BranchCancelled => UiText("请求已取消"),
        TranslationRequestStage.BranchSkipped => UiText("请求已跳过"),
        TranslationRequestStage.BranchFailed => UiText("请求失败"),
        TranslationRequestStage.WaitingForCapacity => UiText("等待可用通道"),
        TranslationRequestStage.ServerInitialized => UiText("服务已初始化"),
        TranslationRequestStage.ThreadReady => UiText("会话已就绪"),
        TranslationRequestStage.TurnAccepted => UiText("请求已受理"),
        TranslationRequestStage.BranchStarted => UiText("开始请求"),
        TranslationRequestStage.BranchCompleted => UiText("已返回"),
        _ => stage.ToString(),
    };

    private void ExitMenuClicked(object sender, RoutedEventArgs args) => Close();

    private async void UsageMenuClicked(object sender, RoutedEventArgs args)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.ActualTheme,
            Title = UiText("边玩边译 · 使用方法"),
            Content = UiText("1. 点击左侧或底部的 +，选择游戏 EXE。\n2. 从左上角 编辑 → HY 翻译与设置，选择原文语言和运算设备。\n3. 点击底部开始按钮；HY 在本机结合上下文翻译，并围绕当前剧情准备后续文本。\n\n已有译文优先读取。默认模型首次下载需要联网，完成后可离线翻译。停止翻译会释放本次游戏翻译模型，不会强制关闭游戏。"),
            CloseButtonText = UiText("知道了"),
        };
        await dialog.ShowAsync();
    }
}
