using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TranslatorLab.Adapters;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private CancellationTokenSource? _usageStop;
    private ProjectConnection? _usageOwner;
    private (int Left,int Revision,string Language,bool Compact)? _usageView;

    private string UsageTime(ProjectConnection connection)
    {
        var status=connection.Usage;
        if(status.Busy)return UiText("正在读取额度…");
        var time=status.AsOf?.ToLocalTime().ToString("HH:mm:ss");
        if(time==null)return UiText("未提供额度");
        return UiText(status.Stale?"刷新失败，沿用 {0} 的额度":"额度更新于 {0}",time);
    }

    private void UpdateAllowanceStrip()
    {
        if(OnlineUsageHost==null || _windowClosed || _closingRequested)return;
        var current=VisibleOnline;
        if(!ReferenceEquals(_usageOwner,current))
        {
            _usageOwner=current;
            _usageView=null;
            var pending=_usageStop;
            _usageStop=null;
            pending?.Cancel();
            OnlineUsageHost.Child=null;
            OnlineUsageHost.Visibility=Visibility.Collapsed;
        }
        if(current==null)return;
        var usage=current.Usage;
        var remaining=current.Remaining;
        if(!_previewMode && current.SupportsUsage && _usageStop==null &&
            usage.ShouldRefresh(remaining,Environment.TickCount64))
        {
            _=RefreshAllowanceAsync(current);
            return;
        }
        var compact=CommandBarContainer.ActualWidth is >0 and <520;
        var state=(remaining,usage.Revision,_effectiveUiLanguage,compact);
        if(_usageView==state)return;
        _usageView=state;
        var panel=CreateAllowanceStrip(current,remaining,compact);
        OnlineUsageHost.Child=panel;
        OnlineUsageHost.Visibility=Visibility.Visible;
        if(ReferenceEquals(current,CurrentOnline))RenderOnlineDetail(current);
    }

    private async Task RefreshAllowanceAsync(ProjectConnection owner)
    {
        if(_previewMode || _usageStop!=null || _windowClosed || _closingRequested ||
            !owner.SupportsUsage || !ReferenceEquals(owner,VisibleOnline))return;
        using var stop=_usageStop=new CancellationTokenSource();
        try
        {
            var pending=owner.Usage.RefreshAsync(owner.Remaining,owner.ReadUsageAsync,stop.Token);
            UpdateAllowanceStrip();
            await pending;
        }
        finally
        {
            if(ReferenceEquals(stop,_usageStop))
            {
                _usageStop=null;
                UpdateAllowanceStrip();
            }
        }
    }

    private async Task PreviewAllowanceAsync(string directory,string language)
    {
        if(!_previewMode)return;
        var project=_selectedProject!;
        var prior=_online;
        var adapter=new ChatAdapter("http://127.0.0.1","fixture","",19);
        ProgressBar[] Bars()=>((Grid)OnlineUsageHost.Child).Children.OfType<StackPanel>()
            .SelectMany(s=>s.Children.OfType<ProgressBar>()).ToArray();
        try
        {
            _online=new(project,"codex","Codex","",20,adapter,"medium",false,"门开了。",
                new OnlineAllowance("5h · 73% / 7d · 18%",[new("5h",73),new("7d",18)]));
            SyncCommandBarSettings();
            RenderTranslationProgress(null,null,RuntimeUiState.Idle);
            SessionHintTextBlock.Text=ConnectionResult(_online).Split('\n')[0];
            UpdateAllowanceStrip();
            await SettlePreviewLayoutAsync();
            var meters=Bars();
            AssertPreview("usage-bars-"+language,OnlineUsageHost.Visibility==Visibility.Visible &&
                meters.Select(b=>b.Value).SequenceEqual(new double[]{73,18,95}) && meters[1].ShowPaused &&
                meters.All(b=>b.ActualWidth>40 && b.ActualHeight>=3),
                "Two reported remaining windows and a separate session request meter.");
            await SavePreviewBitmapAsync(directory,language+"-usage.png",RootGrid,_=>{});
            _online=new(project,"deepseek","DeepSeek","fixture",20,adapter,balance:new("CNY 4.80",[]));
            UpdateAllowanceStrip();
            AssertPreview("usage-currency-"+language,Bars().Length==1 &&
                QuickOnlineInfo.Text.Contains("CNY 4.80"),"No percentage invented for cash balances.");
        }
        finally
        {
            _online=prior;
            SyncCommandBarSettings();
            UpdateAllowanceStrip();
            AssertPreview("usage-clear-"+language,OnlineUsageHost.Visibility==Visibility.Collapsed &&
                OnlineUsageHost.Child==null,"Returning to local HY clears account information.");
        }
    }

    private Grid CreateAllowanceStrip(ProjectConnection current,int remaining,bool compact)
    {
        var status=current.Usage;
        var layout=new Grid { ColumnSpacing=compact?8:16,VerticalAlignment=VerticalAlignment.Center };
        var time=UsageTime(current);
        void Add(FrameworkElement child,bool fixedWidth=false)
        {
            Grid.SetColumn(child,layout.ColumnDefinitions.Count);
            layout.ColumnDefinitions.Add(new ColumnDefinition{Width=fixedWidth ? GridLength.Auto : new GridLength(1,GridUnitType.Star)});
            layout.Children.Add(child);
        }
        void Meter(string label,string detail,double? percent,bool historic)
        {
            var stack=new StackPanel { Spacing=5,VerticalAlignment=VerticalAlignment.Center };
            stack.Children.Add(new TextBlock { Text=label,FontSize=12,TextWrapping=TextWrapping.Wrap,
                TextTrimming=TextTrimming.CharacterEllipsis,MaxLines=2,Opacity=historic ? .72 : 1 });
            if(percent is double value)
            {
                var bar=new ProgressBar { Minimum=0,Maximum=100,Value=value,Height=4,MinHeight=4,
                    ShowPaused=value is >0 and <=20,ShowError=value==0,Opacity=historic ? .55 : 1 };
                AutomationProperties.SetName(bar,detail);
                stack.Children.Add(bar);
            }
            ToolTipService.SetToolTip(stack,detail);
            AutomationProperties.SetName(stack,detail);
            Add(stack);
        }
        if(current.SupportsUsage)
        {
            var format=status.Stale?"上次剩余 {0}":"剩余 {0}";
            if(status.Value is {Windows.Count:>0} measured)
            {
                foreach(var row in measured.Windows.Take(2))
                {
                    var shown=row.RemainingPercent.ToString("0.##")+"%";
                    var label=row.Label+" · "+UiText(format,shown);
                    Meter(label,current.Name+" · "+label+"\n"+time,row.RemainingPercent,status.Stale);
                }
            }
            else
            {
                // Currency balances have no known denominator.
                var amount=status.Value==null ? UiText("未提供额度") : UiText(format,status.Value.Text);
                Meter(amount,current.Name+" · "+amount+"\n"+time,null,status.Stale);
            }
        }
        Meter(UiText("本次请求剩余 {0}/{1}",remaining,current.Limit),RequestStatus(current),
            100d*remaining/current.Limit,false);
        if(current.SupportsUsage)
        {
            var refresh=new Button { Width=30,Height=30,Padding=new Thickness(0),IsEnabled=!status.Busy,
                Content=status.Busy ? new ProgressRing{IsActive=true,Width=15,Height=15,MinWidth=0,MinHeight=0}
                    : new FontIcon{Glyph="\uE72C",FontSize=13} };
            AutomationProperties.SetName(refresh,UiText("刷新账户额度"));
            ToolTipService.SetToolTip(refresh,UiText("刷新账户额度")+"\n"+time);
            refresh.Click+=async (_,_)=>await RefreshAllowanceAsync(current);
            Add(refresh,true);
        }
        return layout;
    }
}
