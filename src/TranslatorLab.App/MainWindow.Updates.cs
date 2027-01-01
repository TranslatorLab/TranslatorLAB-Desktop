using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using System.IO;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private static readonly string InstallRoot = Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\'))!.FullName;
    private static readonly string CurrentBuild = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
    private readonly IdleUpdateSchedule _releaseSchedule = new();
    private bool _checkingRelease;
    private bool _languageConfirmed;
    private bool BackgroundChecksEnabled => _languageConfirmed && CheckUpdatesOnStartup.IsChecked==true;
    private void AutoCheckClicked(object sender,RoutedEventArgs e)
    {
        if(!_previewMode && _ready && !_closingRequested)
        {
            SaveSettings();
            if(BackgroundChecksEnabled) _releaseSchedule.Request();
        }
    }
    private bool CanUpdate => _chapterRetryTask == null && !AllOfflineActive && !_windowClosed && !_closingRequested && _runtime == null
        && _startupCancellation == null && _startupTask == null && _stopTask == null && _setupCancellation == null && !_filePickerOpen;

    private bool ReleaseIdle => CanUpdate && _uiState == RuntimeUiState.Idle && !_startingOffline
        && _liveAttachmentTask == null && Volatile.Read(ref _queueAcceleratorOwners) == 0 && !_removingProject
        && !_preparingHy && !_exportingLanguagePack && _dlss5InstallCancellation == null;
    private static string AutoFile => Path.Combine(TestUserDataProfile.LocalRoot,"updates","auto-install.enabled");

    private void AutoUpdateClicked(object sender,RoutedEventArgs e)
    {
        try
        {
            if(AutoUpdateMenu.IsChecked)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AutoFile)!);
                File.WriteAllText(AutoFile,"1");
                if(BackgroundChecksEnabled) _releaseSchedule.Request(justEnabledInstall:true);
            }
            else if(File.Exists(AutoFile)) File.Delete(AutoFile);
        }
        catch(Exception ex) { AutoUpdateMenu.IsChecked=File.Exists(AutoFile); UpdateStatus(ex.Message); }
    }

    private async void UpdateLoaded(object sender,RoutedEventArgs e)
    {
        RootGrid.Loaded -= UpdateLoaded;
        if(_previewMode)return;
        await Task.Yield();
        if(_windowClosed || _closingRequested)return;
        string? health=Environment.GetEnvironmentVariable("TRANSLATORLAB_READY_EVENT");
        if(health!=null && health.StartsWith("TranslatorLAB.Ready.",StringComparison.Ordinal))
        {
            Environment.SetEnvironmentVariable("TRANSLATORLAB_READY_EVENT",null);
            if(EventWaitHandle.TryOpenExisting(health,out var ready))using(ready)ready.Set();
        }
        AutoUpdateMenu.IsChecked=File.Exists(AutoFile);
        if(!_languageConfirmed)
        {
            try { await ChooseStartupLanguageAsync(); }
            catch(Exception ex) { if(!_windowClosed)UpdateStatus(ex.Message); }
        }
        if(_windowClosed || _closingRequested || !File.Exists(Path.Combine(InstallRoot,"package-layout.json"))) return;
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    foreach(var folder in Directory.EnumerateDirectories(InstallRoot,".update-*"))
                    {
                        var result=Path.Combine(folder,"result.txt");
                        if(File.Exists(result) && File.ReadAllText(result).StartsWith("Installed ",StringComparison.Ordinal))
                            UpdateClient.Discard(folder);
                    }
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                { /* A locked staging directory must not stop future checks. */ }
            });
            if(_windowClosed || _previewMode) return;
            using var stop=new CancellationTokenSource();
            var wake=new SemaphoreSlim(0,1);
            void OnClose(object sender,WindowEventArgs args) => stop.Cancel();
            void OnNetwork(object? sender,System.Net.NetworkInformation.NetworkAvailabilityEventArgs args)
            {
                if(args.IsAvailable) try {wake.Release();} catch(SemaphoreFullException) {}
            }
            var clock=Stopwatch.StartNew();
            bool subscribed=false;
            Closed+=OnClose;
            try
            {
                try
                {
                    System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged+=OnNetwork;
                    subscribed=true;
                }
                catch(Exception) { /* Timer polling works without network notifications. */ }
                await Task.Delay(3000,stop.Token);
                while(!stop.IsCancellationRequested && !_closingRequested)
                {
                    if(!_checkingRelease && _releaseSchedule.Poll(clock.Elapsed,BackgroundChecksEnabled,
                        ReleaseIdle && RootGrid.IsLoaded) is { } check)
                    {
                        if(check.RefreshComponents)
                            _ = GlossaryFeed.Refresh(SelectedTag(TargetLanguageComboBox,"zh-CN"),stop.Token);
                        await CheckReleaseAsync(true,background:check);
                    }
                    if(await wake.WaitAsync(IdleUpdateSchedule.ActivityPoll,stop.Token))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(15,46)),stop.Token);
                        wake.Wait(0);
                        _releaseSchedule.Request();
                    }
                }
            }
            finally
            {
                if(subscribed) System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged-=OnNetwork;
                Closed-=OnClose;
            }
        }
        catch(Exception) { /* A failed background check must never block offline use. */ }
    }

    private ContentDialog UpdateDialog(string title,object body,string? action=null) => new()
    {
        XamlRoot=RootGrid.XamlRoot, RequestedTheme=RootGrid.ActualTheme,
        Title=title, Content=body, CloseButtonText=UiText(action==null?"知道了":"取消"),
        PrimaryButtonText=action==null?"":UiText(action),DefaultButton=ContentDialogButton.Close
    };

    private async void FeedbackClicked(object sender,RoutedEventArgs args)
    {
        var body=new StackPanel {Spacing=14, MaxWidth=420};
        body.Children.Add(new TextBlock {Text=UiText("请在 Ko-fi 留言中写明游戏名称、版本、出错步骤和错误提示。请勿发送密钥、存档或个人信息。赞助完全自愿。"),TextWrapping=TextWrapping.Wrap});
        body.Children.Add(new TextBlock {Text="TranslatorLAB v"+CurrentBuild, IsTextSelectionEnabled=true});
        body.Children.Add(new HyperlinkButton {Content=UiText("打开 Ko-fi 留言与赞助")+" ↗",NavigateUri=SupportPage});
        await UpdateDialog(UiText("反馈问题与赞助"),body).ShowAsync();
    }

    private async void CheckUpdateClicked(object sender,RoutedEventArgs args) => await CheckReleaseAsync(false);

    private static string SizeText(long bytes) => bytes>=1048576 ? $"{bytes/1048576d:F2} MB" : $"{bytes/1024d:F1} KB";

    private async void NewsClicked(object sender,RoutedEventArgs args) => await CheckReleaseAsync(false,true);

    private Grid NewsContent(ReleaseBulletin bulletin,string? hint=null)
    {
        // Give the hint and the support action their own rows. Only history scrolls.
        var panel=new Grid {MaxWidth=480,MaxHeight=496};
        panel.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        panel.RowDefinitions.Add(new RowDefinition{Height=new GridLength(1,GridUnitType.Star)});
        panel.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        if(hint!=null) panel.Children.Add(new TextBlock{Text=hint,TextWrapping=TextWrapping.Wrap,
            Opacity=0.78,Margin=new Thickness(0,0,0,12)});
        var body=new StackPanel {Spacing=18,Margin=new Thickness(0,0,12,0)};
        bool first=true;
        foreach(var entry in bulletin.Recent())
        {
            if(!first)body.Children.Add(new Border{Height=1,Opacity=0.2,Background=LanguageSummaryTextBlock.Foreground});
            var section=new StackPanel{Spacing=9};
            var header=new StackPanel{Orientation=Orientation.Horizontal,Spacing=14};
            header.Children.Add(new TextBlock{Text="v"+entry.Version,FontSize=first?20:17,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
            header.Children.Add(new TextBlock{Text=entry.Date,Opacity=0.7,VerticalAlignment=VerticalAlignment.Center});
            section.Children.Add(header);
            foreach(var line in entry.Lines(_effectiveUiLanguage))
            {
                var row=new Grid{ColumnSpacing=10};
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
                row.Children.Add(new TextBlock{Text="•",Opacity=0.72});
                var content=new TextBlock{Text=UiPacks.Lookup(_effectiveUiLanguage,line)??line,TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true,LineHeight=22};
                Grid.SetColumn(content,1);
                row.Children.Add(content);
                section.Children.Add(row);
            }
            body.Children.Add(section);
            first=false;
        }
        var history=new ScrollViewer {Content=body,IsTabStop=true,HorizontalScrollMode=ScrollMode.Disabled,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(history,UiText("更新公告"));
        Grid.SetRow(history,1);
        panel.Children.Add(history);

        var divider=new Border{Height=1,Opacity=0.2,Background=LanguageSummaryTextBlock.Foreground,
            VerticalAlignment=VerticalAlignment.Top,Margin=new Thickness(0,12,0,0)};
        Grid.SetRow(divider,2);
        panel.Children.Add(divider);
        var label=UiText("打开 Ko-fi 留言与赞助");
        var support=new HyperlinkButton
        {
            Content=new TextBlock{Text=label+" ↗",TextWrapping=TextWrapping.Wrap,TextAlignment=TextAlignment.Center},
            NavigateUri=SupportPage,IsTabStop=true,HorizontalAlignment=HorizontalAlignment.Center,
            Margin=new Thickness(0,18,0,0),Padding=new Thickness(12,6,12,6)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(support,label);
        ToolTipService.SetToolTip(support,UiText("在浏览器中打开")+"  "+SupportPage.AbsoluteUri);
        Grid.SetRow(support,2);
        panel.Children.Add(support);
        panel.Loaded+=(_,_)=>{
            // Constrain the star row to WinUI's available content height, even after a resize.
            // Do not let the dialog template scroll the entire panel and hide the link.
            for(var parent=Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(panel);parent!=null;
                parent=Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent))
            {
                if(parent is not ScrollViewer {Name:"ContentScrollViewer"} host) continue;
                host.VerticalScrollMode=ScrollMode.Disabled;
                host.VerticalScrollBarVisibility=ScrollBarVisibility.Disabled;
                break;
            }
        };
        return panel;
    }

    // Keep one small diagnostic per trigger, without URLs or error details.
    private static void RecordReleaseCheck(bool automatic, string outcome)
    {
        try
        {
            var folder=Path.Combine(TestUserDataProfile.LocalRoot,"updates");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder,automatic ? "last-background.txt" : "last-manual.txt"),
                $"{DateTimeOffset.UtcNow:O} {CurrentBuild} {outcome}");
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task CheckReleaseAsync(bool quiet,bool newsOnly=false,IdleUpdateSchedule.Check? background=null)
    {
        if(_checkingRelease || _previewMode) return;
        _checkingRelease=true;
        try
        {
            if(background?.RefreshComponents != false)
            {
                _ = RefreshUiPackAsync();
                _ = CheckModelsAsync();
            }
            var config=Path.Combine(InstallRoot,"update-url.txt");
            string address=File.Exists(config)?File.ReadAllText(config).Trim():"";
            var title=UiText("检查更新")+" · v"+CurrentBuild;
            if(address=="")
            {
                if(!quiet) await UpdateDialog(title,UiText("尚未配置更新服务器。当前版本可正常离线使用。")).ShowAsync();
                return;
            }
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var client=new UpdateClient(InstallRoot,CurrentBuild,UpdateClient.ParseFeed(address));
            if(!quiet) UpdateStatus(UiText("检查更新")+"…");
            var bulletin=await Task.Run(()=>client.BulletinAsync(timeout.Token));
            RecordReleaseCheck(background!=null,"latest "+bulletin.Latest);
            if(_windowClosed || _closingRequested)return;
            if(newsOnly)
            {
                UpdateStatus(UiText("更新公告")+" · v"+bulletin.Latest);
                await UpdateDialog(UiText("更新公告"),NewsContent(bulletin)).ShowAsync();
                return;
            }
            if(quiet && !BackgroundChecksEnabled)return;
            if(Version.Parse(bulletin.Latest)<Version.Parse(CurrentBuild))return;
            bool RolledBack() => File.Exists(Path.Combine(InstallRoot,"diagnostics","rollback-"+bulletin.Latest+".txt"));
            bool Automatic() => IdleUpdateSchedule.AllowsAutomaticInstall(BackgroundChecksEnabled,AutoUpdateMenu.IsChecked,
                ReleaseIdle && RootGrid.IsLoaded,bulletin.Seen,background?.ReconsiderSeen == true,RolledBack());
            // Once dismissed, do not download the recovery index or prompt on
            // every poll. Explicit opt-in can reconsider the current offer.
            if(quiet && bulletin.Seen && (bulletin.Latest==CurrentBuild || !Automatic()))return;
            if(quiet && RolledBack())
            {
                UpdateStatus(UiText("更新未完成")+" · "+UiText("检查更新"));
                return;
            }
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var plan=bulletin.Recovery!=null && (!quiet || bulletin.Latest!=CurrentBuild)
                ? await Task.Run(()=>client.PlanAsync(bulletin,timeout.Token)) : null;
            var offer=plan==null ? await Task.Run(()=>client.CheckAsync(timeout.Token,bulletin)) : null;
            if(quiet && !BackgroundChecksEnabled)return;
            if(_windowClosed || _closingRequested) return;
            if(offer==null && plan?.Needed!=true)
            {
                if(quiet && (bulletin.Seen || !ReleaseIdle || !RootGrid.IsLoaded)) return;
                var notice=UpdateDialog(UiText("更新公告"),NewsContent(bulletin,UiText("当前没有可用的增量更新。")));
                if(!quiet) UpdateStatus(UiText("当前没有可用的增量更新。"));
                await notice.ShowAsync();
                bulletin.MarkOpened();
                return;
            }
            long bytes=plan?.Size ?? offer!.Value.Delta.Size;
            var available=(bulletin.Latest==CurrentBuild?"🛠 "+UiText("检查更新"):UiText("发现新版本"))+" "+bulletin.Latest+" · "+SizeText(bytes);
            if(plan?.Hops>1)available+=" · ×"+plan.Hops;
            UpdateMenu.Text=available;
            if(!quiet) UpdateStatus(available);
            var automatic=quiet && Automatic();
            if(quiet && ((!automatic && bulletin.Seen) || !ReleaseIdle || !RootGrid.IsLoaded))
            {
                if(!ReleaseIdle) _releaseSchedule.Request();
                UpdateStatus(available+" · "+UiText("帮助"));
                return;
            }
            if(!ReleaseIdle) {await UpdateDialog(title,UiText("请先停止翻译会话，再安装更新。")).ShowAsync();return;}
            if(!automatic)
            {
                var answer=await UpdateDialog(available,NewsContent(bulletin,UiText("仅下载变化的数据。安装时将退出并重新启动翻译器。")),"下载更新").ShowAsync();
                bulletin.MarkOpened();
                if(answer!=ContentDialogResult.Primary || !ReleaseIdle) return;
            }
            quiet=false;
            using var cancel=new CancellationTokenSource(TimeSpan.FromMinutes(30));
            var panel=new StackPanel {Spacing=12,MinWidth=300};
            var label=new TextBlock {Text="0 KB / "+SizeText(bytes)};
            var bar=new ProgressBar {Maximum=bytes,Minimum=0};
            panel.Children.Add(label);panel.Children.Add(bar);
            var progress=new Progress<long>(n=>{bar.Value=n;label.Text=$"{SizeText(n)} / {SizeText(bytes)}   {100d*n/bytes:F0}%";});
            var dialog=UpdateDialog(available,panel);
            dialog.CloseButtonText=UiText("取消");
            dialog.CloseButtonClick+=(_,_)=>cancel.Cancel();
            bool finished=false;
            dialog.Closed+=(_,_)=>{if(!finished) cancel.Cancel();};
            var showing=dialog.ShowAsync();
            string? work=null;
            try
            {
                try { work=await Task.Run(()=>plan!=null ? plan.Prepare(progress,cancel.Token) : client.PrepareAsync(offer!.Value.Json,progress,cancel.Token)); }
                finally { finished=true;dialog.Hide();await showing; }
                if(cancel.IsCancellationRequested || !ReleaseIdle) return;
                if(!automatic && await UpdateDialog(available,UiText("下载校验通过。现在退出翻译器，安装后自动重新打开。"),"安装并重启").ShowAsync()!=ContentDialogResult.Primary) return;
                if(!ReleaseIdle || cancel.IsCancellationRequested || (automatic && !Automatic())) return;
                var host=Path.Combine(work,"TranslatorLab.Updater.exe");
                using var process=Process.Start(new ProcessStartInfo(host,Environment.ProcessId.ToString())
                    {WorkingDirectory=work,UseShellExecute=false}) ?? throw new IOException("Update host failed.");
                work=null;
                Close();
            }
            catch(OperationCanceledException) when(cancel.IsCancellationRequested) { }
            finally
            {
                if(work!=null) UpdateClient.Discard(work);
                if(automatic && cancel.IsCancellationRequested) bulletin.MarkOpened();
            }
        }
        catch(Exception ex)
        {
            RecordReleaseCheck(background!=null,"failed "+ex.GetType().Name);
            if(!quiet && !_windowClosed && !_closingRequested )
                try {UpdateStatus(UiText("更新未完成"));await UpdateDialog(UiText("更新未完成"),ex.Message).ShowAsync();} catch(Exception){UpdateStatus(ex.Message);}
        }
        finally {_checkingRelease=false;}
    }
}
