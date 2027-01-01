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
    private ProjectConnection? _justConnected;
    private ProjectConnection? OnlineFor(GameProject? project) => _online?.Matches(project) == true ? _online : null;
    private ProjectConnection? CurrentOnline => OnlineFor(_selectedProject);
    private ProjectConnection? VisibleOnline => _runtime is { } r ? (r.UsesApi ? _online : null)
        : AllOfflineActive ? _queueOnline : CurrentOnline;

    private string ServiceProblem(ServiceFailure code) => UiText(code switch
    {
        ServiceFailure.Login => "登录或密钥无效。请重新登录或核对 API 密钥。",
        ServiceFailure.Budget => "本次请求次数已用完。重新接入可设置新的上限。",
        ServiceFailure.Rate => "服务限流或额度用尽。请查看官方用量，稍后再试。",
        ServiceFailure.Funds => "账户余额不足。请检查服务商的账单。",
        ServiceFailure.Denied => "服务拒绝访问。请检查账号与模型权限。",
        ServiceFailure.Model => "找不到模型或接口。请核对模型名和地址。",
        ServiceFailure.Parameters => "服务不接受这些参数。请恢复预设模型并关闭快速模式。",
        ServiceFailure.Busy => "服务暂时不可用，请稍后再试。",
        ServiceFailure.Reply => "返回格式错误或译文不完整，未写入本批。请测试连接后再试。",
        ServiceFailure.Tool => "Codex 返回了意外操作，本批已丢弃。请更新 CLI 后重新接入。",
        ServiceFailure.Batch => "译文行数、顺序、语言或占位符不符。请重试或更换模型。",
        ServiceFailure.Limit => "文本超出模型处理上限，请换用支持更长文本的模型。",
        ServiceFailure.Timeout => "请求超时。请检查网络，稍后重试。",
        ServiceFailure.Upgrade => "请安装或更新官方 Codex CLI 后重新接入。",
        _ => "连接失败。请检查网络和服务设置，重新测试。",
    });
    private string RequestStatus(ProjectConnection current) =>
        UiText("本次连接还可请求 {0} / {1} 次",current.Remaining,current.Limit);

    private string ConnectionResult(ProjectConnection current) =>
        (current.Sample==null ? "" : UiText("接入成功 · The door is open. → {0}",current.Sample)+"\n")+
        RequestStatus(current)+"\n"+(current.Balance!=null
            ? UiText("账户剩余 · {0}",current.Balance)+" · "+UsageTime(current)
            : UiText("未获取到账户额度，可在服务商处查看。"));

    private string EffortLabel(string level,string id) => UiText(level switch
    {
        "none"=>"不思考","minimal"=>"最低","low"=>"低",
        "medium" when id is "ark" or "deepseek"=>"中（服务商按高档处理）",
        "medium"=>"中","high"=>"高","xhigh"=>"极高","max"=>"最高",_=>"服务商默认"
    });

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
            UpdateAllowanceStrip();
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
            RenderOnlineDetail(current);
        }
        finally { _syncingServices=false; }
    }

    private void RenderOnlineDetail(ProjectConnection current)
    {
        var detail=current.Label+"\n"+ConnectionResult(current)+"\n"+UiText("当前项目已选择在线翻译。开始翻译后会发送文本，可能产生费用。");
        QuickOnlineInfo.Text=SettingsOnlineInfo.Text=detail;
        QuickServiceLabel.Text=current.Name;
        ModelDot.Fill=new SolidColorBrush(Windows.UI.Color.FromArgb(255,62,145,223));
        AutomationProperties.SetName(QuickServiceButton,detail);
        ToolTipService.SetToolTip(QuickServiceButton,detail);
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
            _online=_justConnected=null;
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
                _online=_justConnected=connection;
                UpdateStatus(connection.Name+" · "+ConnectionResult(connection));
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

    private async Task<ProjectConnection?> ConnectServiceAsync(GameProject project,string id,CancellationToken token,string? previewDirectory=null)
    {
        var preset=OnlineServices.All.SingleOrDefault(x=>x.Id==id);
        var name=OnlineName(id);
        var prior=CurrentOnline?.Id==id ? CurrentOnline : null;
        var body=new StackPanel{Spacing=10,MaxWidth=440};
        var info=new TextBlock{TextWrapping=TextWrapping.Wrap};
        var notice=new TextBlock{TextWrapping=TextWrapping.Wrap,Opacity=0.8};
        var limit=new NumberBox{Header=UiText("本次最多请求次数"),Value=prior?.Limit??20,Minimum=2,Maximum=10000,
            SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
        var dialog=UpdateDialog(name+" · "+project.Title,new ScrollViewer {Content=body,
            MaxHeight=Math.Clamp(RootGrid.ActualHeight-255,165,475), HorizontalScrollMode=ScrollMode.Disabled},
            "试译并接入");
        var error=new TextBlock {TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed,IsTextSelectionEnabled=true};
        void Error(string text)
        {
            error.Text=text;
            error.Visibility=Visibility.Visible;
            DispatcherQueue.TryEnqueue(()=>{if(error.IsLoaded)error.StartBringIntoView();});
        }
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
                        dialog.IsPrimaryButtonEnabled=dialog.IsSecondaryButtonEnabled=ready;
                    }
                    catch(OperationCanceledException) { }
                    catch(Exception ex)
                    {
                        if(!cancel.IsCancellationRequested)
                            info.Text=ServiceFailureInfo.Classify(ex)==ServiceFailure.Login
                                ? UiText("请在官方 Codex CLI 中使用 ChatGPT 账户登录后重试。")
                                : ServiceProblem(ServiceFailureInfo.Classify(ex));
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
                try { if(!_previewMode)saved=store.Read(preset); }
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
                            Invalidate();
                            saved=null;
                            secret.Password=secret.PlaceholderText="";
                            remember.IsChecked=false;
                            forget.Visibility=error.Visibility=Visibility.Collapsed;
                            if(_online?.Id==id) { _online=_justConnected=null;UpdateAllowanceStrip(); }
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
        var effort=new ComboBox{Header=UiText("思考深度"),HorizontalAlignment=HorizontalAlignment.Stretch};
        var fast=new CheckBox{Content=new TextBlock{Text=UiText("快速模式（可能额外计费或消耗更多额度）"),TextWrapping=TextWrapping.Wrap}};
        var manual=new TextBlock{Text=UiText("仅在模型支持 reasoning_effort 时更改。"),TextWrapping=TextWrapping.Wrap,Opacity=.8};
        string Model()=>model.Text.Trim();
        string Key()=>secret.Password.Trim() is {Length:>0} key ? key : saved??"";
        void Invalidate()
        {
            result=null;
            if(!cancel.IsCancellationRequested)dialog.IsSecondaryButtonEnabled=dialog.IsPrimaryButtonEnabled;
            dialog.PrimaryButtonText=UiText("试译并接入");
            error.Visibility=Visibility.Collapsed;
        }
        void Levels(bool initial)
        {
            effort.Items.Clear();
            var value=Model();
            bool supported=ServiceOptions.Preset(id,value);
            var selected=initial ? prior?.Effort : null;
            foreach(var level in ServiceOptions.Levels(id,value))
            {
                var item=new ComboBoxItem{Tag=level,Content=EffortLabel(level,id)};
                effort.Items.Add(item);
                if(level==(selected??(supported?"medium":"default")))effort.SelectedItem=item;
            }
            if(effort.SelectedIndex<0)effort.SelectedIndex=0;
            manual.Visibility=supported?Visibility.Collapsed:Visibility.Visible;
            fast.Visibility=ServiceOptions.Priority(id,value)?Visibility.Visible:Visibility.Collapsed;
            fast.IsChecked=initial && fast.Visibility==Visibility.Visible && prior?.Fast==true;
        }
        Levels(true);
        body.Children.Add(effort);
        body.Children.Add(manual);
        body.Children.Add(fast);
        body.Children.Add(limit);
        body.Children.Add(notice);
        body.Children.Insert(0,new TextBlock{Text=UiText("试译固定短句“The door is open.”到简体中文，消耗一次请求，可能计费。"),TextWrapping=TextWrapping.Wrap});
        if(ProviderBalance.Dashboard(id) is {} dashboard)
            body.Children.Add(new HyperlinkButton{Content=UiText("查看官方用量")+" ↗",NavigateUri=new Uri(dashboard)});
        if(prior!=null)body.Children.Add(new TextBlock{Text=ConnectionResult(prior),TextWrapping=TextWrapping.Wrap});
        body.Children.Add(error);
        var displayedModel=Model();
        model.TextChanging+=(_,_)=>{
            if(displayedModel==Model())return;
            displayedModel=Model();
            Invalidate();
            Levels(false);
        };
        endpoint.TextChanged+=(_,_)=>Invalidate();
        secret.PasswordChanged+=(_,_)=>Invalidate();
        limit.ValueChanged+=(_,_)=>Invalidate();
        effort.SelectionChanged+=(_,_)=>Invalidate();
        fast.Click+=(_,_)=>Invalidate();
        dialog.SecondaryButtonText=UiText("试译一次");
        dialog.IsSecondaryButtonEnabled=dialog.IsPrimaryButtonEnabled;
        var testing=false;
        async Task<bool> Probe()
        {
            if(testing || result!=null || cancel.IsCancellationRequested || _previewMode)return false;
            testing=true;
            result=null;
            body.IsHitTestVisible=false;
            foreach(var child in body.Children.OfType<Control>())
                if(child is not HyperlinkButton)child.IsEnabled=false;
            dialog.IsSecondaryButtonEnabled=dialog.IsPrimaryButtonEnabled=false;
            dialog.PrimaryButtonText=UiText("试译并接入");
            try
            {
                if(!double.IsFinite(limit.Value) || limit.Value is <2 or >10000 || limit.Value!=Math.Truncate(limit.Value))
                    throw new ArgumentException();
                int count=(int)limit.Value;
                string level=(string)((ComboBoxItem)effort.SelectedItem).Tag;
                var quick=fast.IsChecked==true;
                var key=Key();
                if(preset!=null && key.Length==0)throw new ArgumentException();
                ITextAdapter adapter=id=="codex"? new LocalAgentAdapter(executable!,count,level,quick):
                    new ChatAdapter(preset?.BaseUrl??endpoint.Text.Trim(),Model(),key,count,new ServiceOptions(id,Model(),level,quick));
                Error(UiText("正在检测连接…"));
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(90));
                var translated=await new ApiTranslationProvider(adapter).ProbeAsync(timeout.Token);
                if(cancel.IsCancellationRequested)return false;
                Error(UiText("接入成功 · The door is open. → {0}",translated)+"\n"+UiText("正在读取额度…"));
                var balance=id=="codex" ? await CodexLimits.ReadAllowanceAsync(executable!,cancel.Token)
                    : await ProviderBalance.ReadAllowanceAsync(id,key,cancel.Token);
                if(cancel.IsCancellationRequested)return false;
                var tested=new ProjectConnection(project,id,name,Model(),count,adapter,level,quick,translated,balance);
                Error(ConnectionResult(tested)+(tested.Remaining==0 ? "\n"+UiText("本次连接已用完，请提高上限后再试。"):""));
                if(tested.Remaining==0)return false;
                result=tested;
                dialog.PrimaryButtonText=UiText("用于当前项目");
                return true;
            }
            catch(ArgumentException)
            {
                if(!cancel.IsCancellationRequested)Error(UiText("请检查密钥、模型、地址和请求次数。"));
            }
            catch(Exception ex)
            {
                if(!cancel.IsCancellationRequested)Error(UiText("试译失败 · {0}",ServiceProblem(ServiceFailureInfo.Classify(ex))));
            }
            finally
            {
                testing=false;
                if(!cancel.IsCancellationRequested)
                {
                    body.IsHitTestVisible=true;
                    foreach(var child in body.Children.OfType<Control>())child.IsEnabled=true;
                    dialog.IsPrimaryButtonEnabled=true;
                    dialog.IsSecondaryButtonEnabled=result==null;
                }
            }
            return false;
        }
        dialog.SecondaryButtonClick+=async (_,args)=>
        {
            args.Cancel=true;
            await Probe();
        };
        bool committed=false;
        dialog.PrimaryButtonClick+=async (_,args)=>
        {
            // Return control to WinUI before waiting on a service. Holding a
            // button deferral here would also block the Cancel button.
            args.Cancel=true;
            try
            {
                if(testing || cancel.IsCancellationRequested)return;
                if(result==null && !await Probe())return;
                await Task.Yield();
                if(cancel.IsCancellationRequested || result==null || committed || _closingRequested || _windowClosed)return;
                if(preset!=null)
                {
                    if(remember.IsChecked==true)store.Save(preset,Key());
                    else if(saved!=null)store.Delete(preset);
                }
                committed=true;
                dialog.Hide();
            }
            catch(Exception)
            {
                Error(UiText("无法保存密钥，请检查权限或取消记住密钥。"));
            }
        };
        dialog.CloseButtonClick+=(_,_)=>cancel.Cancel();
        dialog.Closing+=(_,_)=>{if(!committed)cancel.Cancel();};
        using var close=token.Register(()=>DispatcherQueue.TryEnqueue(()=>dialog.Hide()));
        if(_previewMode && id=="grok")
        {
            var open=dialog.ShowAsync();
            try
            {
                await SettlePreviewLayoutAsync();
                AssertPreview("effort-"+_effectiveUiLanguage,effort.SelectedItem is ComboBoxItem{Tag:"medium"} &&
                    fast.IsChecked==false && fast.Visibility==Visibility.Visible && limit.Minimum==2 &&
                    dialog.SecondaryButtonText==UiText("试译一次") && dialog.PrimaryButtonText==UiText("试译并接入"),
                    "A sample is clearly labelled, medium is selected and paid priority stays off.");
                if(previewDirectory!=null)await CaptureDialogContentAsync(dialog,previewDirectory,_effectiveUiLanguage+"-service.png");
                model.Text="custom-fixture";
                await SettlePreviewLayoutAsync();
                AssertPreview("effort-edited-"+_effectiveUiLanguage,fast.Visibility==Visibility.Collapsed &&
                    effort.SelectedItem is ComboBoxItem{Tag:"default"},
                    $"Edited model · Fast {fast.Visibility}, effort {(effort.SelectedItem as ComboBoxItem)?.Tag}");
            }
            finally {dialog.Hide();await open;cancel.Cancel();}
            return null;
        }
        try
        {
            await dialog.ShowAsync();
            return committed && !token.IsCancellationRequested ? result : null;
        }
        finally {cancel.Cancel();saved=null;secret.Password="";}
    }
}
