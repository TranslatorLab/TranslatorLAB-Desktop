using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace TranslatorLab.App;

public sealed partial class MainWindow
{
    private string _uiLanguagePreference = "system";
    private string _effectiveUiLanguage = "en";
    private bool _localizationApplying;
    private readonly List<UiBinding> _uiBindings = [];
    private readonly HashSet<(DependencyObject Owner, string Property)> _registeredUiProperties = [];
    private readonly HashSet<ComboBox> _localizedComboBoxes = [];

    private sealed class UiBinding(string source, Func<string?> read, Action<string> write)
    {
        private string? _lastApplied;
        public void Apply(string language)
        {
            var current = read();
            // A later runtime value belongs to its producer; do not overwrite progress or project data.
            if (current != source && current != _lastApplied) return;
            var localized = UiStrings.Translate(source, language);
            write(localized);
            _lastApplied = localized;
        }
    }

    private void InitializeLocalization(string? preference)
    {
        _uiLanguagePreference = UiStrings.NormalizePreference(preference);
        _effectiveUiLanguage = _uiLanguagePreference=="system"?WindowsUiLanguage():_uiLanguagePreference;
        _localizationApplying = true;
        try
        {
            if (RootGrid.FindName("UiLanguageComboBox") is ComboBox selector)
            {
                if(selector.Items.Count<UiLanguages.Length)
                {
                    selector.Items.Clear();
                    foreach(var item in UiLanguages)
                        selector.Items.Add(new ComboBoxItem{Tag=item.Tag,Content=item.Label});
                }
                selector.SelectedItem = selector.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => (string?)item.Tag == _uiLanguagePreference);
            }
            if(LanguageMenu.Items.OfType<ToggleMenuFlyoutItem>().Count()<UiLanguages.Length)
            {
                foreach(var choice in UiLanguages.Skip(LanguageMenu.Items.OfType<ToggleMenuFlyoutItem>().Count()))
                {
                    var option=new ToggleMenuFlyoutItem {Tag=choice.Tag,Text=choice.Label};
                    option.Click+=TopLanguageClicked;
                    LanguageMenu.Items.Add(option);
                }
            }
            foreach(var item in LanguageMenu.Items.OfType<ToggleMenuFlyoutItem>())
                item.IsChecked=(string?)item.Tag==_uiLanguagePreference;
            if(!_previewMode) UiPacks.Ready(_effectiveUiLanguage);
            RootGrid.Language = UiPacks.Culture(_effectiveUiLanguage);
            RootGrid.FlowDirection=UiPacks.Rtl(_effectiveUiLanguage)?FlowDirection.RightToLeft:FlowDirection.LeftToRight;
            LanguageMenu.FlowDirection=FlowDirection.LeftToRight;
            Title = UiText("边玩边译");
            RefreshLocalizedUi();
        }
        finally { _localizationApplying = false; }
    }

    private async void UiLanguageChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (!_componentsReady || !_ready || _localizationApplying || sender is not ComboBox selector) return;
        if(selector.SelectedItem is ComboBoxItem item)await SelectUiLanguageAsync(item.Tag as string);
    }

    private async void TopLanguageClicked(object sender,RoutedEventArgs args)
    {
        if(sender is ToggleMenuFlyoutItem item)await SelectUiLanguageAsync(item.Tag as string);
    }

    private CancellationTokenSource? _selectingLanguage;
    private async Task SelectUiLanguageAsync(string? preference)
    {
        _selectingLanguage?.Cancel();
        _selectingLanguage=null;
        var tag=UiStrings.NormalizePreference(preference);
        var language=tag=="system"?WindowsUiLanguage():tag;
        if(_previewMode || UiPacks.Ready(language))
        {
            ApplyLanguage(tag);
            return;
        }
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));
        _selectingLanguage=timeout;
        try
        {
            UpdateStatus(UiText("正在下载语言包…")+"  "+UiLanguages.Single(x=>x.Tag==language).Label);
            await Task.Run(()=>UiPacks.Sync(language,timeout.Token));
            if(_windowClosed || _closingRequested || _selectingLanguage!=timeout)return;
            ApplyLanguage(tag);
            UpdateStatus(UiText("就绪。"));
        }
        catch(Exception)
        {
            if(_windowClosed || _closingRequested || _selectingLanguage!=timeout)return;
            InitializeLocalization(_uiLanguagePreference);
            UpdateStatus(UiText("语言包下载失败，请检查网络后重试。"));
        }
        finally {if(_selectingLanguage==timeout)_selectingLanguage=null;}
    }

    private async Task RefreshUiPackAsync()
    {
        var language=_effectiveUiLanguage;
        if(UiPacks.Remote(language))
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                if(await Task.Run(()=>UiPacks.Sync(language,timeout.Token)) && !_closingRequested &&
                    !_windowClosed && language==_effectiveUiLanguage && _selectingLanguage==null)
                    ApplyLanguage(_uiLanguagePreference);
            }
            catch(Exception) { /* Keep the last verified dictionary when offline. */ }
        }
        if(!_windowClosed && !_closingRequested)
        {
            using var menus=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try {await Task.Run(()=>UiPacks.Sync("menus",menus.Token));}catch(Exception) {}
        }
    }

    private void ApplyLanguage(string? preference)
    {
        _languageConfirmed=true;
        InitializeLocalization(preference);
        UpdateShellSummary();
        UpdateActivityEmptyState();
        RefreshServiceActivities();
        UpdateTranslationProgress(null);

        RefreshDlss5Ui();
        UpdateTranslationEngineUi();
        SyncCommandBarSettings();
        if(_ready && !_previewMode && !_closingRequested)SaveSettings();
    }

    private string UiText(string source, params object?[] arguments)
    {
        var translated = UiStrings.Translate(source, _effectiveUiLanguage);
        return arguments.Length == 0 ? translated
            : string.Format(CultureInfo.GetCultureInfo(UiPacks.Culture(_effectiveUiLanguage)), translated, arguments);
    }

    // This walks explicitly authored logical children, not generated item containers.
    // It never enters project/activity ItemsSource, changes Tag, or touches editable TextBox.Text.
    private void RefreshLocalizedUi()
    {
        RegisterUiTree(RootGrid, new HashSet<DependencyObject>());
        ApplyLocalizedBindings();
        RenderProjectLanguage();
        if (_projectsInitialized) RefreshProjectList();
        RefreshRemovalButtons();
    }

    private void RefreshLocalizedControl(DependencyObject control)
    {
        RegisterUiTree(control, new HashSet<DependencyObject>());
        ApplyLocalizedBindings();
    }

    private void ApplyLocalizedBindings()
    {
        var selectedLabels = _localizedComboBoxes
            .Where(combo => combo.SelectedItem is ComboBoxItem { Content: string })
            .Select(combo => (Combo: combo, Item: (ComboBoxItem)combo.SelectedItem,
                Label: (string)((ComboBoxItem)combo.SelectedItem).Content)).ToArray();
        foreach (var binding in _uiBindings) binding.Apply(_effectiveUiLanguage);
        NumberHeading.Text = UiText("序号");
        SourceHeading.Text = UiText("原文");
        TargetHeading.Text = UiText("译文");
        StatusHeading.Text = UiText("状态");
        OnlyFailed.Content = UiText("只看失败");
        RetryFromDetail.Content = UiText("重新翻译本章");
        AutomationProperties.SetName(CollapseDetails, UiText("收起对照"));
        AutomationProperties.SetName(PrevDetailPage, UiText("上一页"));
        AutomationProperties.SetName(NextDetailPage, UiText("下一页"));
        AutomationProperties.SetName(DetailPage, UiText("页码"));
        _nextDetailRefresh = 0;
        GroupsTab.Text = UiText("翻译分组");
        QueueGroupsTab.Text = UiText("离线队列");
        ActivityTab.Text = UiText("运行记录");
        ChapterDetailTitle.Text = UiText("章节明细");
        SettingsPanelTitle.Text = UiText(_settingsPanelTitleSource);
        MoreGamesLabel.Text = UiText("更多游戏");
        AutomationProperties.SetName(MoreGamesButton,MoreGamesLabel.Text+" · F95Zone");
        ToolTipService.SetToolTip(MoreGamesButton,UiText("在默认浏览器中打开 F95Zone 游戏列表"));
        WorkspaceVersionTextBlock.Text = UiText("本地工作区 · {0}", typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "");
        foreach (var selected in selectedLabels)
        {
            if (!ReferenceEquals(selected.Combo.SelectedItem, selected.Item)
                || selected.Item.Content is not string current || current == selected.Label) continue;
            RefreshLocalizedComboSelection(selected.Combo, selected.Item);
        }
    }

    private void RefreshLocalizedComboSelection(ComboBox combo, ComboBoxItem selected)
    {
        // WinUI caches the selected item's string in SelectionBoxItem. Updating
        // ComboBoxItem.Content alone leaves that closed-box visual stale.
        // Detach only the known application handler while refreshing the same
        // item; Tags, selection identity, settings and engine state stay intact.
        SelectionChangedEventHandler? handler = combo.Name switch
        {
            "SourceLanguageComboBox" or "TargetLanguageComboBox" or "OfflineDeviceComboBox" => SettingsChanged,
            "AppearanceComboBox" => AppearanceChanged,
            "UiLanguageComboBox" => UiLanguageChanged,
            "QuickDeviceComboBox" => QuickSettingsSelectionChanged,
            "QuickSourceLanguageComboBox" or "QuickTargetLanguageComboBox" => QuickLanguageSelectionChanged,
            "ActivityFilterComboBox" => ActivityFilterChanged,
            "ServiceFilterComboBox" => ServiceFilterChanged,
            _ => null,
        };
        // Model/account controls and future controls with unknown handlers are
        // intentionally excluded rather than inferring safe side effects.
        if (handler is null) return;
        var applying = _localizationApplying;
        _localizationApplying = true;
        combo.SelectionChanged -= handler;
        try
        {
            combo.SelectedItem = null;
            combo.SelectedItem = selected;
        }
        finally
        {
            if (!ReferenceEquals(combo.SelectedItem, selected)) combo.SelectedItem = selected;
            combo.SelectionChanged += handler;
            _localizationApplying = applying;
        }
        combo.UpdateLayout();
    }

    // Preview verification reads the native selected-value presenter, not the
    // now-translated data item, so it detects SelectionBoxItem cache regressions.
    private static string ReadLocalizedComboSelectionVisualText(ComboBox combo)
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(combo);
        while (pending.TryPop(out var element))
        {
            if (element is ContentPresenter { Name: "ContentPresenter" } presenter)
            {
                var texts = new List<string>();
                var children = new Stack<DependencyObject>();
                children.Push(presenter);
                while (children.TryPop(out var child))
                {
                    if (child is TextBlock text && text.Visibility == Visibility.Visible
                        && text.ActualWidth > 0 && !string.IsNullOrEmpty(text.Text)) texts.Add(text.Text);
                    for (var index = VisualTreeHelper.GetChildrenCount(child) - 1; index >= 0; index--)
                        children.Push(VisualTreeHelper.GetChild(child, index));
                }
                return string.Join(" ", texts);
            }
            for (var index = VisualTreeHelper.GetChildrenCount(element) - 1; index >= 0; index--)
                pending.Push(VisualTreeHelper.GetChild(element, index));
        }
        return string.Empty;
    }

    private void RegisterUiTree(DependencyObject? element, HashSet<DependencyObject> visited)
    {
        if (element is null || !visited.Add(element)) return;
        RegisterUiProperty(element, "Automation.Name", AutomationProperties.GetName(element),
            () => AutomationProperties.GetName(element), value => AutomationProperties.SetName(element, value));
        if (ToolTipService.GetToolTip(element) is string tooltip)
            RegisterUiProperty(element, "ToolTip", tooltip, () => ToolTipService.GetToolTip(element) as string,
                value => ToolTipService.SetToolTip(element, value));

        switch (element)
        {
            case TextBlock block when string.IsNullOrEmpty(block.Name):
                RegisterUiProperty(block, "Text", block.Text, () => block.Text, value => block.Text = value);
                break;
            case TextBox box:
                RegisterUiProperty(box, "Header", box.Header as string, () => box.Header as string, value => box.Header = value);
                RegisterUiProperty(box, "Placeholder", box.PlaceholderText, () => box.PlaceholderText, value => box.PlaceholderText = value);
                break;
            case PasswordBox password:
                RegisterUiProperty(password, "Header", password.Header as string, () => password.Header as string, value => password.Header = value);
                RegisterUiProperty(password, "Placeholder", password.PlaceholderText, () => password.PlaceholderText, value => password.PlaceholderText = value);
                break;
            case ComboBox combo:
                _localizedComboBoxes.Add(combo);
                RegisterUiProperty(combo, "Header", combo.Header as string, () => combo.Header as string, value => combo.Header = value);
                RegisterUiProperty(combo, "Placeholder", combo.PlaceholderText, () => combo.PlaceholderText, value => combo.PlaceholderText = value);
                if (combo.Name == "UiLanguageComboBox")
                    foreach (var item in combo.Items.OfType<ComboBoxItem>().Where(item => (string?)item.Tag == "system")) RegisterUiTree(item, visited);
                // Only literal ComboBoxItems. Model/account objects from ItemsSource are never localized.
                if (combo.ItemsSource is null && combo.Name is not "UiLanguageComboBox"
                    and not "QuickModelComboBox" and not "QuickGeminiModelComboBox" and not "GeminiAvailableModelsComboBox")
                    foreach (var item in combo.Items.OfType<ComboBoxItem>()) RegisterUiTree(item, visited);
                break;
            case MenuBar menu:
                foreach (var item in menu.Items) RegisterUiTree(item, visited);
                break;
            case MenuBarItem menuItem when menuItem==LanguageMenu:
                // Keep language names in their own scripts regardless of UI language.
                break;
            case MenuBarItem menuItem:
                RegisterUiProperty(menuItem, "Title", menuItem.Title, () => menuItem.Title, value => menuItem.Title = value);
                foreach (var item in menuItem.Items) RegisterUiTree(item, visited);
                break;
            case MenuFlyoutItem item:
                RegisterUiProperty(item, "Text", item.Text, () => item.Text, value => item.Text = value);
                break;
            case MenuFlyoutSubItem subItem:
                RegisterUiProperty(subItem, "Text", subItem.Text, () => subItem.Text, value => subItem.Text = value);
                foreach (var item in subItem.Items) RegisterUiTree(item, visited);
                break;
            case Expander expander:
                RegisterUiProperty(expander, "Header", expander.Header as string, () => expander.Header as string, value => expander.Header = value);
                RegisterUiTree(expander.Content as DependencyObject, visited);
                break;
            case Panel panel:
                foreach (var child in panel.Children) RegisterUiTree(child, visited);
                break;
            case Border border:
                RegisterUiTree(border.Child, visited);
                break;
            case Viewbox viewbox:
                RegisterUiTree(viewbox.Child, visited);
                break;
            case ContentControl control:
                if (control.Content is string content && control.Name != "StopButton")
                    RegisterUiProperty(control, "Content", content, () => control.Content as string, value => control.Content = value);
                else RegisterUiTree(control.Content as DependencyObject, visited);
                break;
        }
        if (element is Button button) RegisterFlyout(button.Flyout, visited);
        if (element is FrameworkElement frameworkElement) RegisterFlyout(frameworkElement.ContextFlyout, visited);
    }

    private void RegisterFlyout(FlyoutBase? flyout, HashSet<DependencyObject> visited)
    {
        if (flyout is Flyout contentFlyout) RegisterUiTree(contentFlyout.Content, visited);
        else if (flyout is MenuFlyout menuFlyout)
            foreach (var item in menuFlyout.Items) RegisterUiTree(item, visited);
    }

    private void RegisterUiProperty(DependencyObject owner, string property, string? source,
        Func<string?> read, Action<string> write)
    {
        if (source is null || !UiStrings.Contains(source) || !_registeredUiProperties.Add((owner, property))) return;
        _uiBindings.Add(new UiBinding(source, read, write));
    }
}
