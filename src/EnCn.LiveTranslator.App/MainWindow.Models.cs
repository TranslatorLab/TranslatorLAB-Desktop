using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.IO;
using TranslatorLab.Adapters;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private static readonly Uri RegistryPage=new("https://github.com/TranslatorLab/Models");
    private async Task CheckModelsAsync()
    {
        try
        {
            var catalog=await ModelCatalog.GetAsync(CancellationToken.None);
            if(_windowClosed || _closingRequested)return;
            ModelCatalogButton.Content=catalog.Models.Any(m=>!m.IsDefault && !File.Exists(m.PathIn(HyRoot)))
                ?"GitHub · GGUF  ↓":"GitHub · GGUF";
        }
        catch(Exception) { /* Registry availability never blocks local translation. */ }
    }

    private async void BrowseModelsClicked(object sender,RoutedEventArgs args)
    {
        if(_previewMode || !CanUpdate || _preparingHy)return;
        using var stop=new CancellationTokenSource();
        _setupCancellation=stop;
        try
        {
            RenderHyStatus();
            UpdateShellSummary();
            ServiceSetupStatusTextBlock.Text=UiText("检查更新")+" · GGUF";
            var catalog=await ModelCatalog.GetAsync(stop.Token);
            if(_closingRequested || _windowClosed)return;
            var list=new ComboBox{Header=UiText("翻译模型"),HorizontalAlignment=HorizontalAlignment.Stretch,MaxDropDownHeight=260};
            var detail=new TextBlock{TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true};
            var body=new StackPanel{Spacing=12,MaxWidth=410};
            body.Children.Add(list);
            body.Children.Add(detail);
            body.Children.Add(new HyperlinkButton{Content="GitHub · Models ↗",NavigateUri=RegistryPage});
            var dialog=UpdateDialog("GGUF · "+UiText("翻译模型"),body,"下载模型");
            foreach(var m in catalog.Models)list.Items.Add(m.Id+" · r"+m.Revision);
            list.SelectionChanged+=(_,_)=>{
                if(list.SelectedIndex<0)return;
                var selected=catalog.Models[list.SelectedIndex];
                detail.Text=selected.Author+" · "+selected.License+"\n"+string.Join(", ",selected.Languages)+
                    "\n"+(selected.Bytes/1e6).ToString("N1")+" MB · "+new Uri(selected.Urls[0]).Host+
                    "\nSHA-256  "+selected.Sha256;
                dialog.PrimaryButtonText=UiText(File.Exists(selected.PathIn(HyRoot))?"校验模型":"下载模型");
            };
            list.SelectedIndex=0;
            ServiceSetupStatusTextBlock.Text="";
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || _closingRequested || _windowClosed)return;
            var model=catalog.Models[list.SelectedIndex];
            var bar=new ProgressBar{Maximum=100,Width=300};
            var state=new TextBlock{Text=UiText("校验中")};
            var panel=new StackPanel{Spacing=10};
            panel.Children.Add(state);panel.Children.Add(bar);
            var progress=UpdateDialog(model.Id,panel);
            progress.CloseButtonText=UiText("暂停下载");
            progress.CloseButtonClick+=(_,_)=>stop.Cancel();
            bool finished=false;
            progress.Closing+=(_,_)=>{if(!finished)stop.Cancel();};
            var shown=progress.ShowAsync();
            try
            {
                var reports=new Progress<long>(n=>{
                    if(_windowClosed || _closingRequested || stop.IsCancellationRequested)return;
                    bar.Value=100.0*n/model.Bytes;
                    state.Text=n==model.Bytes?UiText("校验中"):$"{n/1e6:N1} / {model.Bytes/1e6:N1} MB";
                });
                await Task.Run(()=>model.Install(HyRoot,reports,stop.Token));
            }
            finally {finished=true;progress.Hide();await shown;}
            if(_closingRequested || _windowClosed)return;
            RefreshModelChoices();
            ModelChoices.SelectedItem=model.Name??DefaultHy;
            ServiceSetupStatusTextBlock.Text="✓ "+model.Id+" · "+UiText("试译并切换");
            InspectHyModel();
        }
        catch(OperationCanceledException) {if(!_windowClosed) ServiceSetupStatusTextBlock.Text=UiText("已取消模型检测。");}
        catch(Exception) {if(!_windowClosed) ServiceSetupStatusTextBlock.Text=UiText("模型准备失败。请检查网络、磁盘空间和目录写入权限，再试一次。");}
        finally
        {
            _setupCancellation=null;
            if(!_windowClosed && !_closingRequested){RenderHyStatus();UpdateTranslationEngineUi();UpdateShellSummary();}
        }
    }

    private async void StartApiClicked(object sender,RoutedEventArgs args)
    {
        if(_previewMode || !CanUpdate || _preparingHy)return;
        if(_selectedProject==null){UpdateStatus(UiText("先添加一个游戏项目"));return;}
        var project=_selectedProject.Id;
        try
        {
            var adapter=await AskApiAsync(_selectedProject.DisplayName,false);
            if(adapter==null || !CanUpdate || _selectedProject?.Id!=project)return;
            SettingsOverlay.Visibility=Visibility.Collapsed;
            await StartSessionAsync(false,adapter);
        }
        catch(Exception){if(!_windowClosed)UpdateStatus("API · "+UiText("请求失败"));}
    }

    private async Task<ChatAdapter?> AskApiAsync(string title,bool creator)
    {
        var endpoint=new TextBox{Header="API Base URL",PlaceholderText="http://127.0.0.1:11434/v1",MaxLength=512};
        var model=new TextBox{Header="Model ID",MaxLength=160};
        var secret=new PasswordBox{Header="API Key · Bearer",MaxLength=4096};
        var limit=new NumberBox{Header=UiText("本次最多请求次数"),Value=20,Minimum=1,Maximum=10000,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
        var consent=new CheckBox{Content=new TextBlock{Text=UiText(creator?"将待翻译的项目文本发送到此 API，可能产生费用。仅本次任务有效，密钥不会保存。":"仅本次游戏使用此 API。游戏文本（包括后台预翻）将发送到上方地址，可能产生费用。密钥不会保存。"),TextWrapping=TextWrapping.Wrap}};
        var body=new StackPanel{Spacing=10,MaxWidth=420};
        foreach(var control in new Control[]{endpoint,model,secret,limit,consent})body.Children.Add(control);
        body.Children.Add(new HyperlinkButton{Content="GitHub · API ↗",NavigateUri=RegistryPage});
        var dialog=UpdateDialog("API · "+title,new ScrollViewer{Content=body,MaxHeight=450},creator?"翻译并导出":"开始当前项目翻译");
        dialog.IsPrimaryButtonEnabled=false;
        consent.Checked+=(_,_)=>dialog.IsPrimaryButtonEnabled=true;
        consent.Unchecked+=(_,_)=>dialog.IsPrimaryButtonEnabled=false;
        endpoint.TextChanged+=(_,_)=>{secret.Password="";consent.IsChecked=false;};
        ChatAdapter? adapter=null;
        dialog.PrimaryButtonClick+=(_,e)=>{
            try
            {
                if(double.IsNaN(limit.Value) || string.IsNullOrWhiteSpace(model.Text) || consent.IsChecked!=true)throw new ArgumentException();
                adapter=new ChatAdapter(endpoint.Text.Trim(),model.Text.Trim(),secret.Password.Trim(),(int)limit.Value);
            }
            catch {e.Cancel=true;dialog.Title="API · URL / Model ID / 1–10000";}
        };
        try { return await dialog.ShowAsync()==ContentDialogResult.Primary?adapter:null; }
        finally {secret.Password="";}
    }
}
