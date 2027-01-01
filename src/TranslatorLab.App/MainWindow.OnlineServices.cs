using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TranslatorLab.Adapters;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private ProjectConnection? _online, _queueOnline;
    private bool _syncingServices;
    private ProjectConnection? OnlineFor(GameProject? project) => _online?.Matches(project) == true ? _online : null;
    private ProjectConnection? CurrentOnline => OnlineFor(_selectedProject);
    private ProjectConnection? VisibleOnline => _runtime is { } r ? (r.UsesApi ? _online : null)
        : AllOfflineActive ? _queueOnline : CurrentOnline;

    private string OnlineName(string id) => id switch
    {
        "codex" => "Codex",
        "custom" => UiText("自定义 API"),
        "ark" => UiText("豆包 · 火山方舟"),
        _ => OnlineServices.All.Single(s => s.Id == id).Name
    };

    private void RenderServiceChoice(bool idle)
    {
        if (_syncingServices || QuickServiceChoice == null || SettingsServiceChoice == null ||
            QuickLocalOptions == null || LocalDeviceOptions == null) return;
        _syncingServices = true;
        try
        {
            var current = CurrentOnline;
            var enabled = idle && CanUpdate && _selectedProject != null && !_removingProject && !_exportingLanguagePack;
            foreach(var box in new[]{QuickServiceChoice,SettingsServiceChoice})
            {
                if (box.Items.Count == 0)
                {
                    foreach(var id in new[]{"hy","codex"}.Concat(OnlineServices.All.Select(x=>x.Id)).Append("custom"))
                        box.Items.Add(new ComboBoxItem { Tag=id });
                }
                foreach(var item in box.Items.OfType<ComboBoxItem>())
                {
                    var id=(string)item.Tag;
                    var label=id=="hy" ? UiText("HY-MT3 · 本地翻译") : OnlineName(id);
                    if(!Equals(item.Content,label)) item.Content=label;
                    if(id==(current?.Id ?? "hy") && !ReferenceEquals(box.SelectedItem,item)) box.SelectedItem=item;
                }
                box.IsEnabled=enabled;
            }
            var local = current == null ? Visibility.Visible : Visibility.Collapsed;
            QuickLocalOptions.Visibility=LocalModelOptions.Visibility=LocalDeviceOptions.Visibility=local;
            QuickOnlineInfo.Visibility=SettingsOnlineInfo.Visibility=QuickOnlineSettings.Visibility=
                ApiSessionButton.Visibility=current == null ? Visibility.Collapsed : Visibility.Visible;
            QuickOnlineSettings.IsEnabled=ApiSessionButton.IsEnabled=enabled;
            if (current == null) return;
            var detail=current.Label+"\n"+UiText("当前项目已选择在线翻译。开始翻译后会发送文本，可能产生费用。")
                +"\n"+UiText("本次连接最多 {0} 次请求。全部离线翻译仍使用 HY。",current.Limit);
            QuickOnlineInfo.Text=SettingsOnlineInfo.Text=detail;
            QuickServiceLabel.Text=current.Name;
            ModelDot.Fill=new SolidColorBrush(Windows.UI.Color.FromArgb(255,62,145,223));
            AutomationProperties.SetName(QuickServiceButton,detail);
            ToolTipService.SetToolTip(QuickServiceButton,detail);
        }
        finally { _syncingServices=false; }
    }

    private async void ServiceChoiceChanged(object sender,SelectionChangedEventArgs e)
    {
        if (_syncingServices || _localizationApplying || !_ready ||
            sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string id } } ||
            id == (CurrentOnline?.Id ?? "hy")) return;
        await SelectServiceAsync(id);
    }

    private async void StartApiClicked(object sender,RoutedEventArgs args)
    {
        if(CurrentOnline is { } current) await SelectServiceAsync(current.Id);
    }

    private async Task SelectServiceAsync(string id)
    {
        if(_previewMode || !CanUpdate || _preparingHy || _selectedProject is not { } selected ||
            _uiState!=RuntimeUiState.Idle || _removingProject || _exportingLanguagePack)
        {
            RenderHyStatus();
            return;
        }
        if(id=="hy")
        {
            _online=null;
            UpdateShellSummary();
            RenderHyStatus();
            InspectHyModel();
            return;
        }
        using var stop=new CancellationTokenSource();
        _setupCancellation=stop;
        try
        {
            QuickSettingsFlyout.Hide();
            await Task.Yield();
            if(_windowClosed || _closingRequested || selected.Id!=_selectedProject?.Id)return;
            var connection=await ConnectServiceAsync(selected,id,stop.Token);
            if(connection!=null && !stop.IsCancellationRequested && !_closingRequested && !_windowClosed
               && connection.Matches(_selectedProject))
            {
                _online=connection;
                UpdateStatus(connection.Name+" · "+UiText("已选择，开始翻译时生效。"));
            }
        }
        catch(OperationCanceledException) { }
        catch(Exception) { if(!_windowClosed && !_closingRequested) UpdateStatus(UiText("无法连接翻译服务，请检查设置。")); }
        finally
        {
            _setupCancellation=null;
            if(!_windowClosed && !_closingRequested)
            {
                RenderHyStatus();
                UpdateShellSummary();
                SyncCommandBarSettings();
            }
        }
    }

    private async Task<ProjectConnection?> ConnectServiceAsync(GameProject project,string id,CancellationToken token)
    {
        var preset=OnlineServices.All.SingleOrDefault(x=>x.Id==id);
        var name=OnlineName(id);
        var prior=CurrentOnline?.Id==id ? CurrentOnline : null;
        var body=new StackPanel{Spacing=10,MaxWidth=440};
        var info=new TextBlock{TextWrapping=TextWrapping.Wrap};
        var notice=new TextBlock{TextWrapping=TextWrapping.Wrap,Opacity=0.8};
        var limit=new NumberBox{Header=UiText("本次最多请求次数"),Value=prior?.Limit??20,Minimum=1,Maximum=10000,
            SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
        var dialog=UpdateDialog(name+" · "+project.Title,new ScrollViewer {Content=body,
            MaxHeight=Math.Clamp(RootGrid.ActualHeight-255,165,475), HorizontalScrollMode=ScrollMode.Disabled},
            "用于当前项目");
        var error=new TextBlock {TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed,IsTextSelectionEnabled=true};
        void Error(string text){ error.Text=text; error.Visibility=Visibility.Visible; }
        ProjectConnection? result=null;
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(token);
        var secret=new PasswordBox {Header="API Key",MaxLength=4096};
        var model=new TextBox{Header=UiText("翻译模型"),MaxLength=160,Text=prior?.Model??preset?.DefaultModel??""};
        var endpoint=new TextBox{Header="API Base URL",MaxLength=512,PlaceholderText="http://127.0.0.1:11434/v1"};
        var remember=new CheckBox{Content=UiText("在此 Windows 账户下加密保存密钥")};
        var store=new ServiceKeyStore();
        string? saved=null;
        string? executable=null;
        body.Children.Add(info);
        if(id=="codex")
        {
            dialog.IsPrimaryButtonEnabled=false;
            executable=await Task.Run(LocalAgentAdapter.FindExecutable,token);
            token.ThrowIfCancellationRequested();
            if(_windowClosed || _closingRequested)return null;
            var signIn=new Button{Content=UiText("登录 Codex"),Visibility=Visibility.Collapsed};
            body.Children.Add(signIn);
            var install=new HyperlinkButton{Content=UiText("安装或更新 Codex CLI")+" ↗",
                NavigateUri=new Uri(LocalAgentAdapter.InstallUrl)};
            body.Children.Add(install);
            info.Text=UiText("未检测到 Codex CLI。安装后重新选择 Codex。");
            if(executable!=null)
            {
                info.Text=UiText("正在检查 Codex 登录状态…");
                async Task CheckLoginAsync(bool login)
                {
                    signIn.IsEnabled=false;
                    try
                    {
                        if(login)
                        {
                            info.Text=UiText("请在浏览器中完成 Codex 登录。");
                            await LocalAgentAdapter.LoginAsync(executable,cancel.Token);
                        }
                        bool ready=login || await LocalAgentAdapter.IsLoggedInAsync(executable,cancel.Token);
                        if(cancel.IsCancellationRequested)return;
                        info.Text=UiText(ready?"将使用本机 Codex 的 ChatGPT 登录。":"需要先登录 Codex。");
                        install.Visibility=Visibility.Collapsed;
                        signIn.Visibility=ready?Visibility.Collapsed:Visibility.Visible;
                        dialog.IsPrimaryButtonEnabled=ready;
                    }
                    catch(OperationCanceledException) { }
                    catch(Exception ex)
                    {
                        if(!cancel.IsCancellationRequested)
                            info.Text=ex is InvalidOperationException && ex.Message.StartsWith("API Codex ",StringComparison.Ordinal)
                                ? ex.Message : UiText("无法读取登录状态，请检查 Codex CLI。");
                    }
                    finally { if(!cancel.IsCancellationRequested) signIn.IsEnabled=true; }
                }
                signIn.Click+=async (_,_)=>await CheckLoginAsync(true);
                dialog.Opened+=async (_,_)=>await CheckLoginAsync(false);
            }
            notice.Text=UiText("点击开始或在线预翻后，当前项目文本与术语会交给 Codex 处理，消耗账户额度。");
        }
        else
        {
            if(preset==null)
            {
                info.Text=UiText("兼容 Chat Completions。仅限 HTTPS 或本机地址，密钥不保存。");
                body.Children.Add(endpoint);
            }
            else
            {
                info.Text=preset.BaseUrl;
                body.Children.Add(new HyperlinkButton{Content=UiText("获取 API 密钥")+" ↗",NavigateUri=new Uri(preset.KeyPage)});
            }
            body.Children.Add(secret);
            if(preset!=null)
            {
                bool unreadable=false;
                try { saved=store.Read(preset); }
                catch { unreadable=true; Error(UiText("无法读取保存的密钥，请重新输入或删除。")); }
                if(saved!=null || unreadable)
                {
                    var forget=new Button{Content=UiText("删除保存的密钥")};
                    if(saved!=null)
                    {
                        secret.PlaceholderText=UiText("已保存，留空即可使用");
                        remember.IsChecked=true;
                    }
                    forget.Click+=(_,_)=>
                    {
                        try
                        {
                            store.Delete(preset);
                            saved=null;
                            secret.Password=secret.PlaceholderText="";
                            remember.IsChecked=false;
                            forget.Visibility=error.Visibility=Visibility.Collapsed;
                            if(_online?.Id==id) _online=null;
                        }
                        catch { Error(UiText("无法删除密钥。")); }
                    };
                    body.Children.Add(forget);
                }
                body.Children.Add(remember);
            }
            body.Children.Add(model);
            if(id=="ark") body.Children.Add(new TextBlock{Text=UiText("也可填写火山方舟推理接入点 ID。"),TextWrapping=TextWrapping.Wrap});
            endpoint.TextChanged+=(_,_)=>secret.Password="";
            notice.Text=UiText("点击开始或在线预翻后，当前项目文本与术语会发送到此服务，可能计费。请只使用可信地址。");
        }
        body.Children.Add(limit);
        body.Children.Add(notice);
        body.Children.Add(error);
        dialog.PrimaryButtonClick+=(_,args)=>
        {
            try
            {
                if(!double.IsFinite(limit.Value) || limit.Value is <1 or >10000 || limit.Value!=Math.Truncate(limit.Value))
                    throw new ArgumentException();
                int count=(int)limit.Value;
                if(id=="codex")
                {
                    result=new(project,id,name,"",count,new LocalAgentAdapter(executable!,count));
                    return;
                }
                var key=secret.Password.Trim();
                if(key=="" && saved!=null)key=saved;
                if(preset!=null && key.Length==0)throw new ArgumentException();
                var adapter=new ChatAdapter(preset?.BaseUrl??endpoint.Text.Trim(),model.Text.Trim(),key,count);
                if(preset!=null)
                {
                    if(remember.IsChecked==true)store.Save(preset,key);
                    else if(saved!=null)store.Delete(preset);
                }
                result=new(project,id,name,adapter.Model,count,adapter);
            }
            catch(ArgumentException)
            {
                args.Cancel=true;
                Error(UiText("请检查密钥、模型、地址和请求次数。"));
            }
            catch(Exception)
            {
                args.Cancel=true;
                Error(UiText("无法保存密钥，请检查权限或取消记住密钥。"));
            }
        };
        try {return await dialog.ShowAsync()==ContentDialogResult.Primary ? result : null;}
        finally {cancel.Cancel();secret.Password="";saved=null;}
    }
}
