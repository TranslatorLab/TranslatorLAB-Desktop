using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private bool _syncingCommandBarSettings;

    // The original settings controls own values, supported choices, validation
    // and persistence. This compact surface mirrors them without a second model.
    private void SyncCommandBarSettings()
    {
        if (!_componentsReady || _windowClosed || _syncingCommandBarSettings || QuickServiceButton is null) return;
        _syncingCommandBarSettings = true;
        try
        {
            var editable = _uiState == RuntimeUiState.Idle && !_closingRequested && _setupCancellation is null;
            MirrorCommandBarCombo(OfflineDeviceComboBox, QuickDeviceComboBox, editable);
            editable &= !AllOfflineActive || _selectedProject == null || !_queueIds.Contains(_selectedProject.Id);
            SourceLanguageComboBox.IsEnabled = TargetLanguageComboBox.IsEnabled = editable;
            MirrorCommandBarCombo(SourceLanguageComboBox, QuickSourceLanguageComboBox, editable);
            MirrorCommandBarCombo(TargetLanguageComboBox, QuickTargetLanguageComboBox, editable);
            QuickLanguageButton.IsEnabled = !_closingRequested && !_windowClosed;
            QuickLanguageHintTextBlock.Text = UiText(editable
                ? "为当前游戏保存语言，下一次开始翻译时使用。"
                : "翻译会话进行中，停止后可以修改语言。");
            var languagePair = SelectedLabel(SourceLanguageComboBox, "") + " → " + SelectedLabel(TargetLanguageComboBox, "");
            AutomationProperties.SetName(QuickLanguageButton, UiText("选择翻译语言") + " · " + languagePair);
            ToolTipService.SetToolTip(QuickLanguageButton, UiText("选择翻译语言") + " · " + languagePair);
            QuickConfigurationHintTextBlock.Text = UiText(editable
                ? "修改与完整设置同步，下次开始翻译时使用。"
                : "翻译会话进行中，停止后可以修改运算设备。");
            RenderHyStatus();
            QuickServiceButton.IsEnabled = !_closingRequested && !_windowClosed;
// Adding/selecting project B is allowed while project A is running.
            // BrowseClicked owns picker re-entry and project persistence checks.
            CommandBarAddButton.IsEnabled = !_closingRequested && !_windowClosed;
            var commands = SessionCommands();
            LaunchButton.Visibility = commands.LaunchVisible ? Visibility.Visible : Visibility.Collapsed;
            LaunchButton.IsEnabled = commands.LaunchEnabled;
            StopButton.Visibility = commands.StopVisible ? Visibility.Visible : Visibility.Collapsed;
            var launchHint = _runtime?.SessionMode == TranslationSessionMode.OfflineOnly
                ? UiText("启动 {0} 并继续当前离线会话", _runningProjectName ?? "")
                : UiText("开始当前项目翻译");
            if (CurrentOnline is { } service && (!AllOfflineActive || _queueOnline != null))
                launchHint += " · " + service.Name;
            ToolTipService.SetToolTip(LaunchButton, launchHint);
            AutomationProperties.SetName(LaunchButton, launchHint);
            OfflineTranslationButton.IsEnabled = commands.OfflineEnabled;
            OfflineTranslationLabel.Text = UiText(commands.OfflineLabel);
            OfflineTranslationIcon.Glyph = commands.OfflineLabel == "暂停离线" ? "\uE769" : "\uE8B7";
            var offlineHint = UiText(_runtime?.SessionMode == TranslationSessionMode.LiveAttached
                ? "启用或暂停离线续译；游戏内当前片段优先，退出游戏后继续全项目翻译。"
                : "启用或暂停全项目后台预翻；无需启动游戏，当前游戏文本始终优先。");
            if (_runningProjectName is not null) offlineHint += " · " + _runningProjectName;
            ToolTipService.SetToolTip(OfflineTranslationButton, offlineHint);
            AutomationProperties.SetName(OfflineTranslationButton, OfflineTranslationLabel.Text + " · " + offlineHint);
            // The XAML ContentTemplate keeps this action an icon even when
            // existing lifecycle code updates its Content with a status string.
            var stopName = _uiState switch
            {
                RuntimeUiState.Starting => UiText("取消启动翻译"),
                RuntimeUiState.Stopping or RuntimeUiState.Closing => UiText("正在停止翻译"),
                _ when _runtime?.SessionMode == TranslationSessionMode.OfflineOnly => UiText("结束离线会话并释放模型，已有译文保留"),
                _ => UiText("停止翻译，游戏继续运行"),
            };
            if (_runningProjectName is not null) stopName += " · " + _runningProjectName;
            AutomationProperties.SetName(StopButton, stopName);
            ToolTipService.SetToolTip(StopButton, stopName);

            SyncAllOfflineButton();
            if (AllOfflineActive && _selectedProject is { } chosen)
            {
                bool current = _queuedProject?.Id == chosen.Id;
                bool starting = current && _queuedSession == null && _webLease == null;
                LaunchButton.IsEnabled = CanRequestProject(chosen,offline:false);
                OfflineTranslationButton.IsEnabled = CanRequestProject(chosen,offline:true) && !starting;
                OfflineTranslationLabel.Text = UiText(current ? (_manuallyPaused ? "恢复离线" : "暂停离线") : "优先离线翻译");
                OfflineTranslationIcon.Glyph = current && !_manuallyPaused ? "\uE769" : "\uE8B7";
                ToolTipService.SetToolTip(OfflineTranslationButton,OfflineTranslationLabel.Text);
                AutomationProperties.SetName(OfflineTranslationButton,OfflineTranslationLabel.Text);
                if (_uiState == RuntimeUiState.Idle)
                {
                    StopButton.Visibility = Visibility.Visible;
                    StopButton.IsEnabled = _allOfflineCancellation?.IsCancellationRequested == false;
                    var name = _queueOnline == null ? UiText("停止全部离线翻译，保留已有译文。")
                        : UiText("停止在线预翻") + " · " + _queueOnline.Name;
                    AutomationProperties.SetName(StopButton,name);
                    ToolTipService.SetToolTip(StopButton,name);
                }
            }
            else if (_uiState == RuntimeUiState.Running && _selectedProject is { } project
                && _runningProjectId != project.Id && CanRequestProject(project,offline:true))
            {
                OfflineTranslationButton.IsEnabled = true;
                OfflineTranslationLabel.Text = UiText("离线翻译");
            }
            if (CurrentOnline is { } online && (!AllOfflineActive || _queueOnline != null))
            {
                OfflineTranslationLabel.Text = _queueOnline == null ? UiText("在线预翻")
                    : UiText(_manuallyPaused ? "恢复预翻" : "暂停预翻");
                var hint = online.Name + " · " + UiText("使用在线服务预翻当前项目，无需启动游戏。");
                ToolTipService.SetToolTip(OfflineTranslationButton,hint);
                AutomationProperties.SetName(OfflineTranslationButton,OfflineTranslationLabel.Text + " · " + hint);
                if (_runtime?.UsesApi == true && _queueOnline == null && _selectedProject is { } active)
                    OfflineTranslationButton.IsEnabled = CanRequestProject(active, offline:true);
            }
            if (_chapterRetryTask != null && _retryRuntime == null && _uiState == RuntimeUiState.Idle && !AllOfflineActive)
            {
                LaunchButton.Visibility = Visibility.Collapsed;
                OfflineTranslationButton.IsEnabled = false;
                StopButton.Visibility = Visibility.Visible;
                StopButton.IsEnabled = true;
                AutomationProperties.SetName(StopButton, UiText("停止章节重译"));
                ToolTipService.SetToolTip(StopButton, UiText("停止章节重译"));
            }
            if (_webStop != null)
            {
                LaunchButton.Visibility = Visibility.Collapsed;
                StopButton.Visibility = Visibility.Visible;
                StopButton.IsEnabled = !_webStop.IsCancellationRequested;
                var close = UiText("关闭网页游戏并停止翻译");
                AutomationProperties.SetName(StopButton,close);
                ToolTipService.SetToolTip(StopButton,close);
                OfflineTranslationButton.IsEnabled = false;
            }
            var compact = CommandBarContainer.ActualWidth > 0 && CommandBarContainer.ActualWidth < 680;
            QuickServiceLabel.MaxWidth = compact ? 90 : 200;
            LanguageSummaryTextBlock.MaxWidth = compact ? 110 : 180;
        }
        finally { _syncingCommandBarSettings = false; }
    }

    private static void MirrorCommandBarCombo(ComboBox source, ComboBox target, bool editable)
    {
        var sourceItems = source.Items.OfType<ComboBoxItem>().ToArray();
        var targetItems = target.Items.OfType<ComboBoxItem>().ToArray();
        var sameItems = sourceItems.Length == target.Items.Count && targetItems.Length == sourceItems.Length;
        if (sameItems)
        {
            for (var index = 0; index < sourceItems.Length; index++)
            {
                if (!Equals(sourceItems[index].Tag, targetItems[index].Tag)
                    || CommandBarFullOptionLabel(sourceItems[index]) != CommandBarFullOptionLabel(targetItems[index]))
                {
                    sameItems = false;
                    break;
                }
            }
        }
        if (!sameItems)
        {
            target.Items.Clear();
            foreach (var item in sourceItems)
                target.Items.Add(new ComboBoxItem { Tag = item.Tag, Content = CommandBarFullOptionLabel(item) });
        }
        var selected = source.SelectedItem as ComboBoxItem;
        target.SelectedItem = selected is null ? null : target.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, selected.Tag));
        target.IsEnabled = editable && source.IsEnabled;
    }

    private static string CommandBarFullOptionLabel(ComboBoxItem? item) => item?.Content switch
    {
        string text => text,
        TextBlock text => text.Text,
        null => string.Empty,
        var content => content.ToString() ?? string.Empty,
    };

    private static string CommandBarOptionLabel(ComboBoxItem? item)
    {
        var text = CommandBarFullOptionLabel(item);
        var separator = text.IndexOfAny(['（', '(', '·']);
        return (separator >= 0 ? text[..separator] : text).Trim();
    }

    private void InitializeTranslationLanguages()
    {
        SourceLanguageComboBox.Items.Clear();
        TargetLanguageComboBox.Items.Clear();
        SourceLanguageComboBox.Items.Add(new ComboBoxItem { Tag = "auto", Content = "自动识别" });
        foreach (var language in HyLanguageCatalog.Languages)
        {
            SourceLanguageComboBox.Items.Add(new ComboBoxItem { Tag = language.Code, Content = language.Label });
            if (language.GameTarget)
                TargetLanguageComboBox.Items.Add(new ComboBoxItem { Tag = language.Code, Content = language.Label });
        }
    }

    private void QuickLanguageSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_componentsReady || !_ready || _syncingCommandBarSettings || _localizationApplying) return;
        var source = ReferenceEquals(sender, QuickSourceLanguageComboBox) ? QuickSourceLanguageComboBox : QuickTargetLanguageComboBox;
        var target = ReferenceEquals(sender, QuickSourceLanguageComboBox) ? SourceLanguageComboBox : TargetLanguageComboBox;
        if (_uiState != RuntimeUiState.Idle || _closingRequested || _windowClosed || _setupCancellation is not null || !target.IsEnabled)
        { SyncCommandBarSettings(); return; }
        var selected = source.SelectedItem as ComboBoxItem;
        var match = selected is null ? null : target.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, selected.Tag));
        if (match is null) { SyncCommandBarSettings(); return; }
        _syncingCommandBarSettings = true;
        try { target.SelectedItem = match; }
        finally { _syncingCommandBarSettings = false; }
        UpdateShellSummary();
    }

    private void QuickSettingsOpened(object sender, object args)
    {
        InspectHyModel();
        RefreshLocalizedUi();
        SyncCommandBarSettings();
    }
    private void CommandBarSizeChanged(object sender, SizeChangedEventArgs args) => SyncCommandBarSettings();

    private void QuickSettingsSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_componentsReady || !_ready || _syncingCommandBarSettings) return;
        if (_uiState != RuntimeUiState.Idle || _closingRequested || _windowClosed || !OfflineDeviceComboBox.IsEnabled)
        { SyncCommandBarSettings(); return; }
        var selected = QuickDeviceComboBox.SelectedItem as ComboBoxItem;
        var match = selected is null ? null : OfflineDeviceComboBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, selected.Tag));
        if (match is null) { SyncCommandBarSettings(); return; }
        _syncingCommandBarSettings = true;
        try { OfflineDeviceComboBox.SelectedItem = match; }
        finally { _syncingCommandBarSettings = false; }
        SyncCommandBarSettings();
    }

    

    
}
