using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.IO;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private static string HyRoot=>PackagePaths.ResolveResourceDirectory("offline/runtime");
    private HyState _hyState=HyState.Checking;
    private long _hyReceived;
    private double _hySpeed;
    private string? _activeHy;
    private bool _preparingHy;
    private CancellationTokenSource? _inspectHy;
    private string? Candidate => ModelChoices.SelectedIndex>0 ? ModelChoices.SelectedItem as string : null;
    private const string DefaultHy="HY-MT2 1.8B · Q4_K_M";

    private void RefreshModelChoices()
    {
        ModelChoices.Items.Clear();
        ModelChoices.Items.Add(DefaultHy);
        if(!_previewMode)
        {
            try
            {
                foreach(var name in HyModels.List(HyRoot)) ModelChoices.Items.Add(name);
                _activeHy=HyModels.Read(HyRoot)?.Name;
            }
            catch(Exception e){ServiceSetupStatusTextBlock.Text=e.Message;}
        }
        ModelChoices.SelectedIndex=_activeHy!=null && ModelChoices.Items.Contains(_activeHy)
            ? ModelChoices.Items.IndexOf(_activeHy) : 0;
        RenderHyStatus();
    }

    private async void InspectHyModel()
    {
        if(_preparingHy || _windowClosed || _closingRequested || _setupCancellation!=null) return;
        if(_previewMode){_hyState=HyState.Missing; RefreshModelChoices();return;}
        _inspectHy?.Cancel();
        using var source=new CancellationTokenSource();
        _inspectHy=source;
        var token=source.Token;
        try
        {
            var root=HyRoot;
            var choice=HyModels.Read(root);
            _activeHy=choice?.Name;
            var state=await Task.Run(()=>HyModels.InspectAsync(root,choice,token),token);
            if(!token.IsCancellationRequested) (_hyState,_hyReceived)=state;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception){if(!token.IsCancellationRequested)_hyState=HyState.Invalid;}
        finally
        {
            if(_inspectHy==source) _inspectHy=null;
            if(!token.IsCancellationRequested && !_closingRequested && !_windowClosed)RenderHyStatus();
        }
    }

    private void RenderHyStatus()
    {
        if(_windowClosed || QuickServiceLabel==null || ModelStatus==null || TestOfflineButton==null)return;
        var percent=(double)_hyReceived/HyModelDownload.Bytes;
        bool downloading=_hyState==HyState.Downloading;
        var name=_activeHy??DefaultHy;
        var (label,detail,action,color)=_hyState switch
        {
            HyState.Missing=>(UiText("未安装模型"),UiText("模型未安装 · 首次下载 1.13 GB"),"下载模型",0x8C96A6),
            HyState.Paused=>(UiText("已暂停 {0:P0}",percent),UiText("下载已暂停 · {0:N0} / 1,133 MB",_hyReceived/1e6),"继续下载",0xCF8B26),
            HyState.Downloading=>(UiText("下载 {0:P0}",percent),UiText("正在下载 · {0:N0} / 1,133 MB · {1:N1} MB/s",_hyReceived/1e6,_hySpeed),"暂停下载",0x368CF2),
            HyState.Ready=>(UiText("HY 已就绪"),UiText("模型已就绪 · 可离线翻译")+"\n"+name,"检测 HY 模型",0x23AB75),
            HyState.Invalid=>(UiText("模型异常"),UiText("模型异常 · 请重新下载或选择其他模型")+"\n"+name,_activeHy==null?"重新下载":"试译并切换",0xDF5252),
            HyState.Failed=>(UiText("准备失败"),UiText("模型准备失败。请检查网络、磁盘空间和目录写入权限，再试一次。"),"重试下载",0xDF5252),
            _=>(UiText("校验中"),UiText("正在校验 HY 模型…"),"检测 HY 模型",0x368CF2)
        };
        QuickServiceLabel.Text=label;
        ModelDot.Fill=new SolidColorBrush(Windows.UI.Color.FromArgb(255,(byte)(color>>16),(byte)(color>>8),(byte)color));
        QuickModelStatus.Text=ModelStatus.Text=detail;
        ToolTipService.SetToolTip(QuickServiceButton,detail);
        AutomationProperties.SetName(QuickServiceButton,UiText("HY 模型与设备")+" · "+detail);
        foreach(var bar in new[]{ModelBar,QuickModelBar})
        {
            bar.Visibility=downloading || _hyState==HyState.Paused ? Visibility.Visible:Visibility.Collapsed;
            bar.Value=percent*100;
        }
        bool idle=_uiState==RuntimeUiState.Idle && !_closingRequested && _setupCancellation==null && !_preparingHy;
        ModelChoices.IsEnabled=idle;
        ModelCatalogButton.IsEnabled=idle;
        ApiSessionButton.IsEnabled=idle;
        TestOfflineButton.Content=UiText(idle && Candidate!=_activeHy?"试译并切换":action);
        TestOfflineButton.IsEnabled=idle || downloading;
        QuickModelAction.Content=UiText(action);
        QuickModelAction.IsEnabled=idle || downloading;
        CancelSetupButton.Visibility=_setupCancellation!=null && !downloading ? Visibility.Visible:Visibility.Collapsed;
    }
    private void ModelChoiceChanged(object sender,SelectionChangedEventArgs args)=>RenderHyStatus();
    private void RefreshModelsClicked(object sender,RoutedEventArgs args)
    {
        if(_setupCancellation!=null || _preparingHy)return;
        RefreshModelChoices();InspectHyModel();
    }
    private void OpenModelsClicked(object sender,RoutedEventArgs args)
    {
        if(_previewMode)return;
        try
        {
            var dir=HyModels.Folder(HyRoot);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir){UseShellExecute=true});
        }
        catch(Exception e){ServiceSetupStatusTextBlock.Text=e.Message;}
    }
    private void ModelActionClicked(object sender,RoutedEventArgs args)
    {
        if(_hyState!=HyState.Downloading)RefreshModelChoices();
        TestHyModelClicked(sender,args);
    }

    private async Task PrepareHyModelAsync(Action<string> status,CancellationToken token,HyChoice? choice)
    {
        _inspectHy?.Cancel();
        _preparingHy=true;
        _hyState=HyState.Checking;
        _hyReceived=0;
        _hySpeed=0;
        RenderHyStatus();
        status(UiText("正在校验 HY 模型…"));
        var timer=Stopwatch.StartNew();
        long last=-1;
        bool done=false;
        var progress=new Progress<long>(n=>
        {
            if(done || token.IsCancellationRequested || _closingRequested || _windowClosed)return;
            if(last<0 || n<last){last=n; timer.Restart();}
            else if(timer.ElapsedMilliseconds<300 && n!=HyModelDownload.Bytes)return;
            else
            {
                _hySpeed=(n-last)/1e6/Math.Max(0.001,timer.Elapsed.TotalSeconds);
                timer.Restart();last=n;
            }
            _hyReceived=n;
            _hyState=n==HyModelDownload.Bytes?HyState.Checking:HyState.Downloading;
            RenderHyStatus();
            status(ModelStatus.Text);
        });
        try
        {
            if(choice==null)await HyModelDownload.EnsureAsync(HyRoot,progress,token);
            else await HyModels.VerifyAsync(HyRoot,choice,token);
            _hyState=HyState.Ready;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            _hyState=HyState.Paused;
            throw;
        }
        catch(Exception e)
        {
            _hyState=choice!=null || e is InvalidDataException?HyState.Invalid:HyState.Failed;
            throw new IOException(UiText("模型准备失败。请检查网络、磁盘空间和目录写入权限，再试一次。"),e);
        }
        finally
        {
            done=true;
            _preparingHy=false;
            if(!_windowClosed && !_closingRequested)
            {
                RenderHyStatus();
                if(token.IsCancellationRequested && _setupCancellation==null)InspectHyModel();
            }
        }
    }
}
