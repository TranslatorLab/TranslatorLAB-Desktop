using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.UI.ViewManagement;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private const string PreviewAuroraId = "11111111111111111111111111111111";
    private const string PreviewMoonlitId = "22222222222222222222222222222222";
    private const string PreviewNorthboundId = "33333333333333333333333333333333";
    private readonly List<PreviewAssertion> _previewAssertions = [];
    private readonly Dictionary<string, string> _previewBundledResources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> _previewActivityKeys = new(StringComparer.Ordinal);
    private bool _previewCaptureStarted;
    private bool _previewActivitySeeded;
    private sealed record PreviewAssertion(string Name, bool Passed, string Detail);
    private enum PreviewDlss5State { Checking, Supported, Disabled, Unsupported }
private sealed record PreviewBitmapMetrics(
        string TargetType, double LogicalWidthBefore, double LogicalHeightBefore,
        double LogicalWidthAfter, double LogicalHeightAfter, double RasterizationScale,
        int RequestedPixelWidth, int RequestedPixelHeight, int ActualPixelWidth, int ActualPixelHeight,
        string SizingPolicy);

    private void InitializePreview()
    {
        if (!_previewMode) throw new InvalidOperationException("独立界面预览模式未启用。");
        LoadSettings(new AppSettings { GameExecutable = @"C:\Preview\Aurora Tale\Aurora Tale.exe", UiLanguage = "zh-Hans" });
        SettingsOverlay.Visibility = Visibility.Collapsed;
        RootGrid.RequestedTheme = ElementTheme.Dark;
        RefreshPreviewChrome();
    }
    private void RefreshPreviewChrome()
    {
        if (!_previewMode || _windowClosed) return;
        ServiceSetupStatusTextBlock.Text = UiText("界面预览 · 不加载模型或提交翻译。");
        SessionStateTextBlock.Text = UiText("界面预览 · 示例记录");
        SessionHintTextBlock.Text = UiText("示例项目与记录 · 未连接游戏或翻译服务");
        GameEngineBadgeTextBlock.Text = UiText("示例项目");
        DetectionTextBlock.Text = UiText("示例项目，仅用于界面展示；未检测、读取或启动游戏。");
        SettingsPathTextBlock.Text = UiText("界面预览 · 配置只存在于此窗口，未读取或保存真实设置。");
        ActivityReaderStatusTextBlock.Text = UiText("界面预览 · 示例记录，不连接游戏或翻译服务");
        StatusTextBlock.Text = UiText("界面预览 · 没有启动真实翻译会话。");
        DebugTextBox.Text = UiText("界面预览 · 不加载模型或提交翻译。");
    }
    private void SeedPreviewActivity()
    {
        if (!_previewMode || _previewActivitySeeded) return;
        _previewActivitySeeded = true;
        AddPreviewRows(PreviewAuroraId,
        [
            PreviewRow(PreviewAuroraId,"capture","09:42:18.012","读取当前字幕","Capture","Anna, the train leaves at sunrise.","示例原文","\uE8F2"),
            PreviewRow(PreviewAuroraId,"request","09:42:18.016","已提交当前文本","Request","结合前文与角色信息翻译当前对白。","HY-MT3 · 本地翻译","\uE768"),
            PreviewRow(PreviewAuroraId,"fast","09:42:18.200","游戏已应用译文","FastTranslation","安娜，火车天一亮就走。","HY-MT3 · 示例译文","\uE945"),
            PreviewRow(PreviewAuroraId,"buffer","09:42:19.010","附近字幕已准备","Lifecycle","沿当前剧情路线持续准备后续文本。","HY-MT3 · 示例缓冲","\uE946"),
        ]);
        AddPreviewRows(PreviewMoonlitId,
        [PreviewRow(PreviewMoonlitId,"fast","10:06:02.219","游戏已应用译文","FastTranslation","今晚月亮真好看。","HY-MT3 · 示例译文","\uE945")]);
        _previewActivityKeys[PreviewNorthboundId] = [];
        SetProjectIndicator(PreviewAuroraId, ProjectIndicatorState.Translating);
        SetProjectIndicator(PreviewMoonlitId, ProjectIndicatorState.Stopped);
        SetProjectIndicator(PreviewNorthboundId, ProjectIndicatorState.Completed);
        RebuildVisibleActivity(); UpdateCurrentWorkAndServices(); RefreshPreviewChrome();
    }
    private static ActivityRow PreviewRow(string projectId, string key, string time,
        string title, string category, string body, string metadata, string glyph) => new()
    {
        Key = "preview:" + projectId + ":" + key, Time = time, Title = title,
        Category = category, Body = body, Metadata = metadata, SummaryMetadata = metadata,
        Glyph = glyph, Provider = "HY-MT3", Event = "preview_" + key,
    };
    private void AssertPreviewIsolation(string phase)
    {
        AssertPreview("isolated-" + phase, _previewMode && _runtime is null && _startupTask is null
            && _startupCancellation is null && _stopTask is null && _runningProjectId is null
            && _activityReader is null && _gameProjectStore is null && !_saveTimer.IsEnabled
            && _setupCancellation is null && !_dlss5ProbeStarted && _dlss5CheckCancellation is null,
            "Preview has no real session, model worker, account, game, settings writer or GPU probe.");
    }
    private async Task PreviewAboutAsync(string directory, string language)
    {
        var sample=new CreatorReview("en","zh-CN",[
            new("Leave","离开","script.rpy:18 | story.rpy:42"),
            new("Stay","留下","script.rpy:19"),
            new("Hello [player]","你好 [player]","story.rpy:7")]);
        var editor=ReviewDialog(sample);
        var editing=editor.ShowAsync();
        try
        {
            await SettlePreviewLayoutAsync();
            var reviewPanel=(StackPanel)((ScrollViewer)editor.Content).Content;
            var boxes=reviewPanel.Children.OfType<TextBox>().ToArray();
            boxes[0].Text="Hello";
            await SettlePreviewLayoutAsync();
            boxes[2].Text="你好";
            await SettlePreviewLayoutAsync();
            AssertPreview("review-blocks-damage-"+language,!editor.IsPrimaryButtonEnabled && !boxes[0].IsEnabled,
                "Removing a variable blocks saving and navigation.");
            boxes[2].Text="欢迎回来，[player]";
            await SettlePreviewLayoutAsync();
            AssertPreview("review-correction-"+language,editor.IsPrimaryButtonEnabled && boxes[0].IsEnabled &&
                boxes[1].Text=="Hello [player]" && sample.Rows[2].Value==boxes[2].Text,
                "Search selects the correct line and permits a corrected translation.");
            boxes[0].Text="";
            await SettlePreviewLayoutAsync();
            await CaptureDialogContentAsync(editor,directory,language+"-review.png");
        }
        finally { editor.Hide(); await editing; }
        var delivery = RenPyDeliveryDialog("Sample-zh-CN.zip", 997, 1, 2,
            new TranslationProgressSnapshot(1000,997,IsCatalogInitialized:true));
        var deliveryOpen = delivery.ShowAsync();
        try
        {
            await SettlePreviewLayoutAsync();
            var info = ((StackPanel)((ScrollViewer)delivery.Content).Content).Children.OfType<TextBlock>().ToArray();
            AssertPreview("delivery-steps-"+language, delivery.PrimaryButtonText == UiText("在文件夹中显示")
                && info.Any(x=>x.Text.Contains("Install.exe") && x.Text.Contains("Ctrl + Shift + L"))
                && info.Any(x=>x.Text == UiText("上次扫描仍有 {0:N0} 行未译。导出按原文去重，数量可能与进度不同。",3))
                && info.Last().Text == "Sample-zh-CN.zip", "Instructions, scan gaps and recipient steps are visible.");
            await CaptureDialogContentAsync(delivery, directory, language+"-delivery.png");
        }
        finally { delivery.Hide(); await deliveryOpen; }
        await ConnectServiceAsync(_selectedProject!,"grok",CancellationToken.None,directory);
        await PreviewAllowanceAsync(directory,language);
        var sampleGroups = TranslationGroupsSnapshot.Empty with
        {
            IsCatalogInitialized = true,
            ActiveChapters = [new(346,478,223,298,false)]
        };
        var sampleProgress = new TranslationProgressSnapshot(34473,33838,11,92,0.12,true);
        var offline = new OfflineProgressPresentation(true,false,false,635,true,false);
        RenderTranslationProgress(sampleProgress,null,RuntimeUiState.Running,offline,groups:sampleGroups);
        await SettlePreviewLayoutAsync();
        var generation = TranslationGroupPresentation.GenerationHint(sampleGroups,language);
        AssertPreview("generation-"+language, SessionHintTextBlock.Text == generation &&
            SessionHintTextBlock.Text.Contains("75 / 255") && !SessionHintTextBlock.IsTextTrimmed &&
            PrimaryCompletedValue.Text == UiText("已翻译 {0:N0} 行",33838),
            "Chapter progress includes reuse while the main count remains verified only.");
        await SavePreviewBitmapAsync(directory,language+"-generation.png",RootGrid,_=>{});
        RenderTranslationProgress(sampleProgress,null,RuntimeUiState.Running,offline with { Enabled=false },groups:sampleGroups);
        AssertPreview("generation-paused-"+language, SessionHintTextBlock.Text != generation &&
            PrimaryProgressPhase.Text == UiText("离线已暂停"), "Pausing clears the chapter preview.");
        var serviceError=TranslatorLab.Adapters.ServiceFailure.Reply;
        RenderTranslationProgress(new(42,22,IsCatalogInitialized:true),null,RuntimeUiState.Idle,
            failure:new(20,0,[]){ServiceError=serviceError});
        AssertPreview("service-warning-"+language,PrimaryProgressIcon.Glyph=="\uE7BA" &&
            Equals(ToolTipService.GetToolTip(PrimaryProgressIcon),ServiceProblem(serviceError)) &&
            SessionHintTextBlock.Text.Contains(ServiceProblem(serviceError)),
            "An ended job retains a localized, actionable warning on the icon and hint.");
        RenderTranslationProgress(null,null,RuntimeUiState.Idle);
        AssertPreview("service-clear-"+language,ToolTipService.GetToolTip(PrimaryProgressIcon)==null,
            "A new project clears stale warning feedback.");
        var dialog = CreateAboutDialog();
        var shown = dialog.ShowAsync();
        try
        {
            await SettlePreviewLayoutAsync();
            var body = (StackPanel)((ScrollViewer)dialog.Content).Content;
            var link = body.Children.OfType<HyperlinkButton>().Single(x=>x.NavigateUri==SupportPage);
            _hyState=HyState.Downloading;_hyReceived=HyModelDownload.Bytes/2;_hySpeed=2.5;
            RenderHyStatus();
            AssertPreview("more-games-"+language, MoreGamesIcon.Source != null && MoreGamesIconTile.ActualWidth >= 20 && MoreGamesLabel.Text == UiText("更多游戏")
                && MoreGamesButton.ActualWidth > 80 && MoreGamesButton.ActualHeight >= 28 &&
                GamesListUri.Fragment == "#/cat=games/page=1/prefixes=7,18/noprefixes=22/sort=rating",
                "Localized sidebar link with embedded image and preserved filters. No browser launch.");
            AssertPreview("service-choice-"+language, SettingsServiceChoice.Items.Count==9 &&
                QuickServiceChoice.Items.Count==9 && QuickServiceChoice.Items.OfType<ComboBoxItem>().Any(i => i.Tag is "grok") && CurrentOnline == null &&
                QuickServiceChoice.SelectedIndex==0 && SettingsServiceChoice.SelectedIndex==0,
                "Both model menus start on local HY and include seven online services plus a custom API.");
            var originalProject = _selectedProject!;
            try
            {
                _online = new(originalProject, "deepseek", "DeepSeek", "preview", 20,
                    new TranslatorLab.Adapters.ChatAdapter("http://127.0.0.1", "preview", "", 20));
                SyncCommandBarSettings();
                AssertPreview("service-online-"+language, QuickServiceLabel.Text == "DeepSeek" &&
                    QuickServiceChoice.SelectedItem is ComboBoxItem { Tag: "deepseek" } &&
                    SettingsServiceChoice.SelectedItem is ComboBoxItem { Tag: "deepseek" } &&
                    QuickLocalOptions.Visibility == Visibility.Collapsed &&
                    OfflineTranslationLabel.Text == UiText("在线预翻") && RequestedService(originalProject) == _online,
                    "The selected project shows the service in both selectors and the command bar.");
                _selectedProject = originalProject with { Id = "other-preview-project" };
                SyncCommandBarSettings();
                AssertPreview("service-other-"+language, QuickServiceChoice.SelectedIndex == 0 &&
                    SettingsServiceChoice.SelectedIndex == 0 && CurrentOnline == null &&
                    QuickLocalOptions.Visibility == Visibility.Visible && RequestedService(_selectedProject) == null,
                    "Selecting another project restores local controls without sharing the adapter.");
            }
            finally
            {
                _online = null;
                _selectedProject = originalProject;
                SyncCommandBarSettings();
            }
            AssertPreview("model-progress-"+language, ModelBar.Value==50 && QuickModelBar.Value==50 &&
                QuickModelAction.Content.ToString()==UiText("暂停下载") && ModelStatus.Text.Contains("MB/s"), "Model progress and pause action");
            _hyState=HyState.Paused; RenderHyStatus();
            AssertPreview("model-resume-"+language, QuickModelAction.Content.ToString()==UiText("继续下载"),"Resume action");
            _hyState=HyState.Invalid; RenderHyStatus();
            AssertPreview("model-repair-"+language, QuickModelAction.Content.ToString()==UiText("重新下载"),"Repair action");
            _hyState=HyState.Ready; RenderHyStatus();
            AssertPreview("model-ready-"+language, ModelStatus.Text.Contains(DefaultHy) && ModelBar.Visibility==Visibility.Collapsed,"Verified model shown");
            _hyState=HyState.Missing;RenderHyStatus();
            AssertPreview("language-menu-"+language,LanguageMenu.Title=="Language"
                && LanguageMenu.Items.OfType<ToggleMenuFlyoutItem>().Single(i=>i.IsChecked).Tag.ToString()==language
                && LanguageSimplified.Text=="简体中文" && LanguageTraditional.Text=="繁體中文" && LanguageEnglish.Text=="English"
                && CheckUpdatesOnStartup.Content.ToString()==UiText("启动时自动检查更新"),
                "Permanent language menu and localized update preference.");
            AssertPreview("auto-update-" + language,
                AutoUpdateMenu.Text == UiText("未翻译时自动安装并重启") && !AutoUpdateMenu.IsChecked,
                "Localized, opt-in automatic updates.");
            AssertPreview("update-menu-" + language,
                UpdateMenu.Text == UiText("检查更新") && FeedbackMenu.Text == UiText("反馈问题与赞助"),
                "Localized update and feedback menu items.");
            AssertPreview("about-" + language,
                AboutAppMenuItem.Text == UiText("关于 TranslatorLAB")
                && link.NavigateUri?.AbsoluteUri == "https://ko-fi.com/translatorlab"
                && link.Content.ToString() == UiText("在 Ko-fi 上赞助") + "  ↗"
                && link.ActualWidth > 0 && dialog.DefaultButton == ContentDialogButton.Close,
                "Localized About menu and voluntary Ko-fi link. No external navigation.");
            await CaptureDialogContentAsync(dialog, directory, language + "-about.png");
        }
        finally
        {
            dialog.Hide();
            await shown;
        }
        await PreviewUpdateNewsAsync(directory,language);
    }

    private async Task PreviewUpdateNewsAsync(string directory,string language)
    {
        var feed=new ReleaseBulletin("preview",1,2,"1.4.84","preview",new())
        {
            History=Enumerable.Range(61,24).Select(version=>new NewsEntry("1.4."+version,"2026-12-17",
                new(){[language]=[version==84?language:UiText("更新公告")]})).ToArray()
        };
        foreach(var mode in new[]{"manual","automatic","offer"})
        {
            string? hint=mode switch
            {
                "automatic"=>UiText("当前没有可用的增量更新。"),
                "offer"=>UiText("仅下载变化的数据。安装时将退出并重新启动翻译器。"),
                _=>null
            };
            var panel=NewsContent(feed,hint);
            if(mode=="automatic")panel.MaxHeight=240;
            var scroll=panel.Children.OfType<ScrollViewer>().Single();
            var link=panel.Children.OfType<HyperlinkButton>().Single();
            var latest=(StackPanel)((StackPanel)scroll.Content).Children[0];
            var dialog=UpdateDialog(UiText(mode=="offer"?"发现新版本":"更新公告"),panel,mode=="offer"?"下载更新":null);
            var shown=dialog.ShowAsync();
            try
            {
                await SettlePreviewLayoutAsync();
                ScrollViewer? host=null;
                for(var p=VisualTreeHelper.GetParent(panel);p!=null;p=VisualTreeHelper.GetParent(p))
                    if(p is ScrollViewer {Name:"ContentScrollViewer"} outer){host=outer;break;}
                UIElement viewport=host is null?panel:host;
                double Top(FrameworkElement item)=>item.TransformToVisual(viewport).TransformPoint(new Point()).Y;
                var suffix=mode+"-"+language;
                var label=UiText("打开 Ko-fi 留言与赞助");
                if(mode=="manual")
                    AssertPreview("update-news-"+language,
                        ((TextBlock)((StackPanel)latest.Children[0]).Children[0]).Text=="v1.4.84" &&
                        ((TextBlock)((Grid)latest.Children[1]).Children[1]).Text==language &&
                        scroll.VerticalScrollBarVisibility==ScrollBarVisibility.Auto,"Latest first, localized and scrollable.");
                double before=Top(link);
                AssertPreview("update-link-"+suffix,
                    link.NavigateUri==SupportPage && link.Content is TextBlock text && text.Text==label+" ↗" &&
                    Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(link)==label &&
                    link.ActualWidth>0 && link.ActualHeight>0 && link.IsTabStop && link.IsEnabled &&
                    scroll.ScrollableHeight>0 && scroll.ViewportHeight>0 && scroll.VerticalOffset<1 &&
                    Top(scroll)+scroll.ActualHeight<=before+1 &&
                    before+link.ActualHeight<=(host?.ActualHeight??panel.ActualHeight)+1,
                    "The localized Ko-fi link is visible above the dialog buttons before scrolling.");
                if(mode=="manual")await CaptureDialogContentAsync(dialog,directory,language+"-news.png");
                scroll.ChangeView(null,scroll.ScrollableHeight,null,true);
                await SettlePreviewLayoutAsync();
                AssertPreview("update-link-fixed-"+suffix,
                    scroll.VerticalOffset>0 && Math.Abs(scroll.VerticalOffset-scroll.ScrollableHeight)<2 &&
                    Math.Abs(Top(link)-before)<1 && (host==null || host.VerticalOffset<1 && host.ScrollableHeight<2)
                    && link.Focus(FocusState.Keyboard),
                    "Only release history moves. Ko-fi stays in view and accepts keyboard focus without navigation.");
                if(mode=="automatic")await CaptureDialogContentAsync(dialog,directory,language+"-news-compact-end.png");
            }
            finally {dialog.Hide();await shown;}
        }
    }

    public async Task RunPreviewAsync(string directory)
    {
        if (!_previewMode || _previewCaptureStarted) throw new InvalidOperationException("预览必须隔离且只能运行一次。");
        _previewCaptureStarted = true;
        Directory.CreateDirectory(directory);
        try
        {
            await WaitForPreviewLoadedAsync();
            InitializeLocalization("system");
            var (picker,choices,check)=LanguagePicker();
            var pickerTask=picker.ShowAsync();
            try
            {
                await SettlePreviewLayoutAsync();
                AssertPreview("first-language-default",choices.SelectedIndex==0 && choices.SelectedItem is RadioButton {Tag:"system"}
                    && check.IsChecked==true && CheckUpdatesOnStartup.IsChecked==true && picker.IsPrimaryButtonEnabled,
                    "Auto is the default. Startup checks are opt-out.");
                choices.SelectedIndex=1;
                await SettlePreviewLayoutAsync();
                AssertPreview("first-language-switch",picker.PrimaryButtonText=="继续" && check.Content.ToString()=="启动时自动检查更新","The welcome dialog responds to selection.");
                choices.SelectedIndex=UiLanguages.Length-1;
                await SettlePreviewLayoutAsync();
                var list=(ScrollViewer)((StackPanel)picker.Content).Children[0];
                AssertPreview("all-languages",list.ScrollableHeight>0 && choices.Items.Count==39 &&
                    UiLanguageComboBox.Items.Count==39 && LanguageMenu.Items.OfType<ToggleMenuFlyoutItem>().Count()==39,"All language choices scroll.");
                list.ChangeView(null,0,null,true);
                await SettlePreviewLayoutAsync();
                choices.SelectedIndex=3;
                await SettlePreviewLayoutAsync();
                AssertPreview("first-language-en",picker.PrimaryButtonText=="Continue","English confirmation.");
            }
            finally {picker.Hide();await pickerTask;}
            InitializeLocalization("zh-Hans");
            AssertPreviewIsolation("before");
            await SelectPreviewProjectAsync(PreviewAuroraId);
            ConfigurePreviewDlss5(PreviewDlss5State.Supported);
            RenderTranslationProgress(null, null, RuntimeUiState.Idle);
            var packs=Path.Combine(directory,"packs");
            if(Directory.Exists(packs))
            {
                foreach(var (code,label) in UiLanguages.Skip(4))
                {
                    await UiPacks.Sync(code,CancellationToken.None,Path.Combine(directory,"cache"),
                        (file,_,token)=>File.ReadAllBytesAsync(Path.Combine(packs,file),token));
                    InitializeLocalization(code); UpdateShellSummary(); RefreshPreviewChrome();
                    RenderTranslationProgress(null,null,RuntimeUiState.Idle);
                    AssertPreview("api-consent-"+code,UiPacks.Lookup(code,"Request limit for this session")!=null &&
                        UiText("仅本次游戏使用此 API。游戏文本（包括后台预翻）将发送到上方地址，可能产生费用。密钥不会保存。")!=
                        UiStrings.Translate("仅本次游戏使用此 API。游戏文本（包括后台预翻）将发送到上方地址，可能产生费用。密钥不会保存。","en"),"API consent and request limit translated.");
                    AssertPreview("verified-"+code,RootGrid.Language==UiPacks.Culture(code) &&
                        LanguageMenu.Items.OfType<ToggleMenuFlyoutItem>().Single(x=>x.IsChecked).Text==label &&
                        UiText("继续")==UiPacks.Lookup(code,"Continue") &&
                        (RootGrid.FlowDirection==FlowDirection.RightToLeft)==UiPacks.Rtl(code),"Signed UI, native label and reading direction");
                    if(code is "de" or "ja" or "ar" or "bo")
                    {
                        SettingsOverlay.Visibility=Visibility.Visible;
                        await SettlePreviewLayoutAsync();
                        await SavePreviewBitmapAsync(directory,code+"-settings.png",RootGrid,_=>{});
                    }
                }
            }
            foreach (var language in new[] { "zh-Hans", "en" })
            {
                InitializeLocalization(language); UpdateShellSummary(); RefreshPreviewChrome();
                RenderTranslationProgress(null, null, RuntimeUiState.Idle);
                SettingsOverlay.Visibility = Visibility.Visible;
                await SettlePreviewLayoutAsync();
                await SavePreviewBitmapAsync(directory, language + "-hy-settings.png", RootGrid, _ => { });
                AssertPreview("hy-ui-" + language, RootGrid.FindName("AccountButton") is null
                    && RootGrid.FindName("TranslationEngineComboBox") is null
                    && OfflineDeviceComboBox.Items.Count == 3 && QuickServiceLabel.Text == UiText("未安装模型"),
                    "Local HY remains the default with three device choices.");
            }
            AssertPreview("localized-hy-ui", SettingsPanelTitle.Text == "HY translation and settings"
                && PrimaryProgressLabel.Text == "HY translation" && PrimaryProgressPhase.Text == "Ready",
                "Changing UI language refreshes the setting title and HY progress labels.");
            SettingsOverlay.Visibility = Visibility.Collapsed;
            foreach (var language in new[] { "zh-Hans", "en", "zh-Hant" })
            {
                InitializeLocalization(language); UpdateShellSummary(); RefreshPreviewChrome();
                await PreviewAboutAsync(directory, language);
                QuickLanguageFlyout.ShowAt(QuickLanguageButton);
                await SettlePreviewLayoutAsync();
                AssertPreview("language-options-" + language,
                    QuickSourceLanguageComboBox.Items.Count == 39 && QuickTargetLanguageComboBox.Items.Count == 20
                    && QuickSourceLanguageComboBox.IsEnabled && QuickTargetLanguageComboBox.IsEnabled,
                    "The quick picker mirrors all source languages and only font-covered target languages.");
                SelectByTag(QuickSourceLanguageComboBox, "ja", "en");
                SelectByTag(QuickTargetLanguageComboBox, "ru", "zh-CN");
                var pair = ReadSettings();
                AssertPreview("language-selection-" + language, pair.SourceLanguage == "ja" && pair.TargetLanguage == "ru"
                    && LanguageSummaryTextBlock.Text == SelectedLabel(SourceLanguageComboBox, "") + " → " + SelectedLabel(TargetLanguageComboBox, ""),
                    "Quick selection changes the actual session settings and bottom summary.");
                await SettlePreviewLayoutAsync();
                await SavePreviewLanguagePickerAsync(directory, language + "-language-picker.png");
            }
            CommitSelectedProjectSettings();
            await SelectPreviewProjectAsync(PreviewMoonlitId);
            await SelectPreviewProjectAsync(PreviewAuroraId);
            AssertPreview("language-project-roundtrip", ReadSettings().SourceLanguage == "ja" && ReadSettings().TargetLanguage == "ru",
                "Changing projects retains each game's own language pair in preview memory.");
            var idleState = _uiState;
            _uiState = RuntimeUiState.Running; SyncCommandBarSettings();
            SelectByTag(QuickTargetLanguageComboBox, "en", "ru");
            AssertPreview("language-session-lock", !QuickSourceLanguageComboBox.IsEnabled && !QuickTargetLanguageComboBox.IsEnabled
                && ReadSettings().TargetLanguage == "ru" && SelectedTag(QuickTargetLanguageComboBox, "") == "ru",
                "An active session cannot mix target languages; rejected UI changes resynchronize.");
            _uiState = idleState; SyncCommandBarSettings();
            await CaptureOfflineCommandPreviewsAsync(directory);
            InitializeLocalization("en"); UpdateShellSummary();
            AssertPreviewIsolation("after");
            File.WriteAllText(Path.Combine(directory,"preview-report.json"), JsonSerializer.Serialize(_previewAssertions, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) { File.WriteAllText(Path.Combine(directory,"preview-error.txt"),e.ToString()); }
        finally { _allowClose = true; Close(); }
    }

    private void AssertPreview(string name, bool passed, string detail) =>
        _previewAssertions.Add(new PreviewAssertion(name, passed, detail));

    private void VerifyPreviewBundledResources()
    {
        string[] resources =
        [
            "bridge/bridge.rpy", "bridge/rpgmaker/TranslatorLab_RPGMaker.js",
            "unity-loader/winhttp.dll", "unity-loader/doorstop_config.ini",
            "unity-loader/BepInEx/core/BepInEx.dll",
            "unity-loader/BepInEx/plugins/TranslatorLab.UnityPlugin.dll",
        ];
        foreach (var resource in resources)
        {
            var resolved = PackagePaths.ResolveResourceFile(resource);
            _previewBundledResources[resource] = resolved;
            AssertPreview("bundled-resource-" + resource, new FileInfo(resolved).Length > 0,
                "The installed resource resolves to a nonempty package file; no game or user data is read or changed.");
        }
    }

    private static IEnumerable<DependencyObject> PreviewVisuals(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in PreviewVisuals(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static bool IsPreviewStopGlyphText(TextBlock text, DependencyObject rowRoot)
    {
        for (var parent = VisualTreeHelper.GetParent(text); parent is not null && !ReferenceEquals(parent, rowRoot);
             parent = VisualTreeHelper.GetParent(parent))
            if (parent is FontIcon icon) return icon.Glyph == "\u25A0" && text.Text == icon.Glyph;
        return false;
    }

    private static bool PreviewBoundsWithin(FrameworkElement child, FrameworkElement parent)
    {
        if (child.ActualWidth <= 0 || child.ActualHeight <= 0) return false;
        var bounds = child.TransformToVisual(parent).TransformBounds(new Rect(0, 0, child.ActualWidth, child.ActualHeight));
        return bounds.X >= -1 && bounds.Y >= -1 && bounds.Right <= parent.ActualWidth + 1 && bounds.Bottom <= parent.ActualHeight + 1;
    }

    private void ResetPreviewFilter()
    {
        ActivitySearchTextBox.Text = string.Empty;
        SelectByTag(ActivityFilterComboBox, "all", "all");
    }

    private void ConfigurePreviewDlss5(PreviewDlss5State state)
    {
        if (!_previewMode) throw new InvalidOperationException("DLSS5 samples require isolated preview mode.");
        _dlss5Preference = state != PreviewDlss5State.Disabled;
        _dlss5Checking = state == PreviewDlss5State.Checking;
        _dlss5Capability = _dlss5Checking ? null : new Dlss5Capability(
            state != PreviewDlss5State.Unsupported, "DLSS 5 运行支持检查未完成。");
        RefreshDlss5Ui();
    }

    private async Task SelectPreviewProjectAsync(string projectId)
    {
        await SelectProjectAsync(_projects.Single(project => project.Id == projectId));
        await SettlePreviewLayoutAsync();
    }

    private async Task SavePreviewLanguagePickerAsync(string outputDirectory, string fileName)
    {
        if (!_previewMode) throw new InvalidOperationException("语言选择截图必须使用隔离预览。");
        // Popups are a separate native surface. Stage the same live controls in RootGrid
        // for a deterministic image, without capturing another application or screen.
        var content = (FrameworkElement)QuickLanguageFlyout.Content;
        var width = content.ActualWidth;
        var height = content.ActualHeight;
        QuickLanguageFlyout.Hide();
        await SettlePreviewLayoutAsync();
        QuickLanguageFlyout.Content = null;
        var stage = new Border
        {
            Child = content, Padding = new Thickness(16), CornerRadius = new CornerRadius(8),
            Background = RootGrid.Background,
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 60, 60, 60)), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 150), RequestedTheme = ElementTheme.Dark,
        };
        Grid.SetRowSpan(stage, Math.Max(1, RootGrid.RowDefinitions.Count));
        Grid.SetColumnSpan(stage, Math.Max(1, RootGrid.ColumnDefinitions.Count));
        try
        {
            RootGrid.Children.Add(stage);
            await SettlePreviewLayoutAsync();
            if (Math.Abs(content.ActualWidth - width) > 1 || Math.Abs(content.ActualHeight - height) > 1)
                throw new InvalidOperationException("隔离展示前后的语言选择布局尺寸不一致。");
            await SavePreviewBitmapAsync(outputDirectory, fileName, RootGrid, _ => { });
        }
        finally
        {
            RootGrid.Children.Remove(stage); stage.Child = null;
            QuickLanguageFlyout.Content = content;
        }
    }

    private async Task<(int Width, int Height)> SavePreviewBitmapAsync(string outputDirectory, string fileName,
        FrameworkElement target, Action<PreviewBitmapMetrics> observeMetrics)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        target.UpdateLayout();
        var logicalWidth = target.ActualWidth;
        var logicalHeight = target.ActualHeight;
        var scale = target.XamlRoot?.RasterizationScale ?? RootGrid.XamlRoot?.RasterizationScale ?? 1;
        if (!double.IsFinite(scale) || scale <= 0 || !double.IsFinite(logicalWidth) || !double.IsFinite(logicalHeight)
            || logicalWidth <= 0 || logicalHeight <= 0)
            throw new InvalidOperationException("原生渲染目标的实际布局尺寸或 DPI 无效。");
        var requestedWidth = checked((int)Math.Round(logicalWidth * scale, MidpointRounding.AwayFromZero));
        var requestedHeight = checked((int)Math.Round(logicalHeight * scale, MidpointRounding.AwayFromZero));
        var bitmap = new RenderTargetBitmap();
        // Capture only the real RootGrid; Popup validation never calls this path.
        if (!ReferenceEquals(target, RootGrid)) throw new InvalidOperationException("预览截图仅支持本窗口 RootGrid。");
        await bitmap.RenderAsync(target).AsTask(timeout.Token);
        var metrics = new PreviewBitmapMetrics(target.GetType().Name, logicalWidth, logicalHeight,
            target.ActualWidth, target.ActualHeight, scale, requestedWidth, requestedHeight,
            bitmap.PixelWidth, bitmap.PixelHeight,
            "Default RootGrid native rendering, checked against measured DIP size × actual XamlRoot scale.");
        observeMetrics(metrics);
        if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0
            || Math.Abs(bitmap.PixelWidth - requestedWidth) > 2
            || Math.Abs(bitmap.PixelHeight - requestedHeight) > 2
            || Math.Abs(target.ActualWidth - logicalWidth) * scale > 2
            || Math.Abs(target.ActualHeight - logicalHeight) * scale > 2)
            throw new InvalidOperationException($"原生渲染尺寸不匹配：target={metrics.TargetType}，DIP before={logicalWidth:F3}×{logicalHeight:F3}，after={target.ActualWidth:F3}×{target.ActualHeight:F3}，scale={scale:F3}，expected={requestedWidth}×{requestedHeight}，actual={bitmap.PixelWidth}×{bitmap.PixelHeight}。");
        var pixels = await bitmap.GetPixelsAsync().AsTask(timeout.Token);
        if (pixels.Length != checked((uint)((long)bitmap.PixelWidth * bitmap.PixelHeight * 4)))
            throw new InvalidOperationException("原生渲染的像素缓冲区尺寸不匹配。");
        var folder = await StorageFolder.GetFolderFromPathAsync(outputDirectory).AsTask(timeout.Token);
        var file = await folder.CreateFileAsync(fileName, CreationCollisionOption.ReplaceExisting).AsTask(timeout.Token);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite).AsTask(timeout.Token);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(timeout.Token);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * scale, 96 * scale, pixels.ToArray());
        await encoder.FlushAsync().AsTask(timeout.Token);
        return (bitmap.PixelWidth, bitmap.PixelHeight);
    }

    private async Task WaitForPreviewLoadedAsync()
    {
        if (RootGrid.IsLoaded) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedEventHandler loaded = (_, _) => completion.TrySetResult();
        RootGrid.Loaded += loaded;
        try
        {
            if (RootGrid.IsLoaded) completion.TrySetResult();
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally { RootGrid.Loaded -= loaded; }
    }

    private async Task SettlePreviewLayoutAsync()
    {
        RootGrid.UpdateLayout();
        // Let native pane, selection, expander and theme animations finish.
        await Task.Delay(500);
        RootGrid.UpdateLayout();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = 0;
        EventHandler<object> rendering = (_, _) => { if (++frames >= 2) completion.TrySetResult(); };
        CompositionTarget.Rendering += rendering;
        try
        {
            try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { /* Occluded windows may not receive composition frames. */ }
        }
        finally { CompositionTarget.Rendering -= rendering; }
        RootGrid.UpdateLayout();
    }

    private void AddPreviewRows(string projectId, ActivityRow[] rows)
    {
        _previewActivityKeys[projectId] = rows.Select(row => row.Key).ToArray();
        AddProjectActivity(projectId, rows);
    }
}
