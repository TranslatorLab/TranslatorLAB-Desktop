using Microsoft.UI.Windowing;
using Microsoft.Windows.Storage.Pickers;
using System.IO.Compression;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Capture;
using Windows.Media.Ocr;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private async void ScreenTextClicked(object sender,RoutedEventArgs args) =>
        await RunScreenTextAsync(null);

    private async Task RunScreenTextAsync(CaptionRoute? route)
    {
        if(_previewMode || _windowClosed || _closingRequested)return;
        if(!CanUpdate || _exportingLanguagePack || _preparingHy)
        {
            UpdateStatus(UiText("请先停止当前任务，再开启字幕。"));
            return;
        }
        using var stop=new CancellationTokenSource();
        var title=UiText("区域字幕 · OCR");
        Window? caption=null;
        bool shown=false;
        try
        {
            if(!GraphicsCaptureSession.IsSupported())
            {
                await UpdateDialog(title,UiText("此系统不支持窗口捕获。")).ShowAsync();
                return;
            }
            var settings=ReadSettings();
            settings.UseHyTranslation();
            var sources=OcrEngine.AvailableRecognizerLanguages.Select(lang=>
            {
                string tag=lang.LanguageTag;
                string? code=tag.StartsWith("zh-Hant",StringComparison.OrdinalIgnoreCase)?"zh-TW":
                    tag.StartsWith("zh-Hans",StringComparison.OrdinalIgnoreCase)?"zh-CN":HyLanguageCatalog.Normalize(tag);
                return (lang,code);
            }).Where(x=>x.code!=null).ToArray();
            if(sources.Length==0)
            {
                await UpdateDialog(title,UiText("请先在 Windows 语言选项中安装原文语言的光学字符识别组件。")).ShowAsync();
                return;
            }
            var targets=HyLanguageCatalog.Languages.Where(l=>l.GameTarget).ToArray();
            var body=new StackPanel{Spacing=10,MaxWidth=430};
            void Note(string text)=>body.Children.Add(new TextBlock{Text=UiText(text),TextWrapping=TextWrapping.Wrap});
            Note("请在系统选择器中只选游戏窗口。选区由 Windows 在本机识字，HY 在本机翻译。关闭字幕窗即停止。");
            var assist=new CheckBox{Content=UiText("用此项目的本地原文校正字幕识别结果"),IsChecked=true};
            var catalog=route?.Source;
            if(route!=null)
            {
                Note("没有匹配的文字桥。可自行打开游戏，再选择游戏窗口使用区域字幕。");
                body.Children.Add(new TextBlock{Text=route.Label+" · "+Path.GetFileName(route.Executable),TextWrapping=TextWrapping.Wrap});
                if(catalog!=null)body.Children.Add(assist);
            }
            var source=new ComboBox{Header=UiText("原文语言")+" · Windows OCR",HorizontalAlignment=HorizontalAlignment.Stretch,
                ItemsSource=sources.Select(x=>x.lang.NativeName+" · "+x.lang.LanguageTag).ToArray(),
                SelectedIndex=Math.Max(0,Array.FindIndex(sources,x=>x.code==(settings.SourceLanguage=="auto"?"en":settings.SourceLanguage)))};
            var target=new ComboBox{Header=UiText("翻译为")+" · HY-MT3",HorizontalAlignment=HorizontalAlignment.Stretch,
                ItemsSource=targets.Select(l=>(UiLanguages.FirstOrDefault(u=>HyLanguageCatalog.Normalize(u.Tag)==l.Code).Label??l.EnglishName)+" · "+l.Code).ToArray(),
                SelectedIndex=Math.Max(0,Array.FindIndex(targets,l=>l.Code==settings.TargetLanguage))};
            body.Children.Add(source);body.Children.Add(target);
            Note("设置识别范围，按窗口宽高的百分比填写。");
            var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
            body.Children.Add(row);
            NumberBox Edge(string label,int value)
            {
                var box=new NumberBox{Header=label,Minimum=0,Maximum=100,Value=value,Width=80};
                row.Children.Add(box);return box;
            }
            var left=Edge("← %",0);var top=Edge("↑ %",60);var right=Edge("→ %",100);var bottom=Edge("↓ %",100);
            Note("只列出已安装的识字语言。可在 Windows 语言选项中添加。");
            var collect=new CheckBox{Content=UiText("录入字幕包，结束后校对并导出")};
            var project=new TextBox{Header=UiText("公开项目名，用于匹配旧包"),MaxLength=60};
            var reuse=new CheckBox{Content=UiText("从旧版 ZIP 沿用原文完全相同的译文")};
            var options=new StackPanel{Spacing=6,Visibility=Visibility.Collapsed};
            options.Children.Add(new TextBlock{Text=UiText("仅在内存中收集显示过的原文与译文。请避开私人画面，分享前检查内容和授权。"),TextWrapping=TextWrapping.Wrap});
            options.Children.Add(project);
            options.Children.Add(reuse);
            body.Children.Add(collect);
            body.Children.Add(options);
            var dialog=UpdateDialog(title,new ScrollViewer{Content=body,MaxHeight=510},"选择窗口");
            void Validate()=>dialog.IsPrimaryButtonEnabled=source.SelectedIndex>=0 && target.SelectedIndex>=0 &&
                (collect.IsChecked!=true || ScreenCaptionDraft.ValidName(project.Text.Trim())) &&
                sources[source.SelectedIndex].code!=targets[target.SelectedIndex].Code &&
                Math.Round(right.Value)>Math.Round(left.Value) && Math.Round(bottom.Value)>Math.Round(top.Value);
            collect.Checked+=(_,_)=>{options.Visibility=Visibility.Visible;Validate();};
            collect.Unchecked+=(_,_)=>{options.Visibility=Visibility.Collapsed;Validate();};
            project.TextChanged+=(_,_)=>Validate();
            foreach(var edge in new[]{left,top,right,bottom})edge.ValueChanged+=(_,_)=>Validate();
            source.SelectionChanged+=(_,_)=>Validate();
            target.SelectionChanged+=(_,_)=>Validate();
            Validate();
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || !CanUpdate)return;
            Validate();
            if(!dialog.IsPrimaryButtonEnabled)return;
            settings.SourceLanguage=sources[source.SelectedIndex].code!;
            settings.TargetLanguage=targets[target.SelectedIndex].Code;
            var region=new ScreenRegion((int)Math.Round(left.Value),(int)Math.Round(top.Value),(int)Math.Round(right.Value),(int)Math.Round(bottom.Value));
            var engine=OcrEngine.TryCreateFromLanguage(sources[source.SelectedIndex].lang);
            if(engine==null)throw new NotSupportedException();
            _setupCancellation=stop;
            UpdateShellSummary();
            try{OfflineTranslationProvider.ValidateSettings(settings);}
            catch(TranslationProviderException)
            {
                await UpdateDialog(title,UiText("请先在设置中准备本地 HY 模型。")).ShowAsync();
                return;
            }
            ScreenCaptionDraft? draft=null;
            if(collect.IsChecked==true)
            {
                draft=new ScreenCaptionDraft(project.Text.Trim(),settings.SourceLanguage,settings.TargetLanguage);
                if(reuse.IsChecked==true)
                {
                    var old=new FileOpenPicker(AppWindow.Id);
                    old.FileTypeFilter.Add(".zip");
                    var path=(await old.PickSingleFileAsync())?.Path;
                    if(path==null || stop.IsCancellationRequested || _closingRequested || _windowClosed)return;
                    try
                    {
                        using var pack=ZipFile.OpenRead(path);
                        await draft.Import(pack,stop.Token);
                    }
                    catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        await UpdateDialog(title,UiText("旧字幕包无法读取，请检查项目名和语言方向。")).ShowAsync();
                        return;
                    }
                }
            }
            UnityCaptionIndex? index=null;
            if(catalog!=null && assist.IsChecked==true)
            {
                var loading=UpdateDialog(title,UiText("正在读取本地游戏文字，取消后可直接使用字幕。"));
                loading.CloseButtonText=UiText("取消");
                using var scan=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                loading.Closing+=(_,_)=>scan.Cancel();
                var opened=loading.ShowAsync();
                try
                {
                    index=await Task.Run(()=>catalog.Read(scan.Token),scan.Token);
                }
                catch(Exception ex) when(ex is not OutOfMemoryException){index=null;}
                finally{loading.Hide();await opened;}
                if(stop.IsCancellationRequested || _windowClosed || _closingRequested)return;
            }
            var picker=new GraphicsCapturePicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
            var item=await picker.PickSingleItemAsync();
            if(item==null || stop.IsCancellationRequested || _closingRequested || _windowClosed)return;
            var original=new TextBlock{FontSize=15,Opacity=.75,TextWrapping=TextWrapping.Wrap,MaxLines=3,
                Foreground=new SolidColorBrush(Microsoft.UI.Colors.White)};
            var translation=new TextBlock{FontSize=23,TextWrapping=TextWrapping.Wrap,Text=UiText("等待选区内出现文字…"),
                Foreground=new SolidColorBrush(Microsoft.UI.Colors.White)};
            var panel=new StackPanel{Spacing=6,Padding=new Thickness(16,10,16,10)};
            panel.Children.Add(original);panel.Children.Add(translation);
            caption=new Window{Title="TranslatorLAB · "+title+(index is {Count:>0}?" + "+route?.Label:"")+" · "+settings.SourceLanguage+" → "+settings.TargetLanguage,
                Content=new ScrollViewer{Content=panel,Background=new SolidColorBrush(Microsoft.UI.Colors.Black)}};
            var presenter=OverlappedPresenter.Create();
            presenter.IsAlwaysOnTop=true;
            caption.AppWindow.SetPresenter(presenter);
            caption.AppWindow.Resize(new Windows.Graphics.SizeInt32(720,230));
            caption.Closed+=(_,_)=>{shown=false;if(!stop.IsCancellationRequested)stop.Cancel();};
            caption.Activate();
            shown=true;
            await using(var model=new OfflineTranslationProvider(standalone:true))
            {
                async Task<string> Translate(string text,CancellationToken token)
                {
                    if(draft?.Lookup(text) is {} previous)return previous;
                    var result=await Task.Run(()=>model.TranslateAsync([new TranslationRequestItem("ocr","dialogue",text)],settings,null,token),token);
                    return result["ocr"];
                }
                await using var session=new ScreenTextSession(Translate,(text,value)=>{
                    if(stop.IsCancellationRequested || !shown)return;
                    if(draft!=null && value.Length>0)
                    {
                        draft.Observe(text,value);
                        caption.Title="TranslatorLAB · "+title+" · "+draft.Rows.Count+" / "+ScreenCaptionDraft.Limit;
                    }
                    original.Text=text;
                    translation.Text=text.Length==0?UiText("等待选区内出现文字…"):value.Length==0?"…":value;
                });
                UpdateStatus(title);
                await ScreenTextCapture.RunAsync(item,new ScreenTextReader(engine,region),session,stop.Token,index);
            }
            if(shown){shown=false;caption.Close();}
            if(_windowClosed || _closingRequested)return;
            if(draft!=null)
            {
                using var export=new CancellationTokenSource();
                _setupCancellation=export;
                try { await ReviewScreenCaptions(title,draft,route,export.Token); }
                finally { if(_setupCancellation==export)_setupCancellation=stop; }
            }
            if(!_windowClosed && !_closingRequested)UpdateStatus(UiText("就绪。"));
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        catch(Exception)
        {
            if(!_closingRequested && !_windowClosed)UpdateStatus(UiText("字幕已停止，请检查识字语言、窗口和选区。"));
        }
        finally
        {
            if(shown){stop.Cancel();caption?.Close();}
            if(_setupCancellation==stop)_setupCancellation=null;
            if(!_windowClosed && !_closingRequested)UpdateShellSummary();
        }
    }

    private async Task ReviewScreenCaptions(string title,ScreenCaptionDraft draft,CaptionRoute? route,CancellationToken token)
    {
        if(draft.Rows.Count==0)
        {
            await UpdateDialog(title,UiText("没有可导出的字幕。")).ShowAsync();
            return;
        }
        var rows=draft.Rows.ToArray();
        var body=new StackPanel{Spacing=8,MaxWidth=460};
        var warning=new TextBlock{Text=UiText("请排除私人信息。旧包和本次录入的所有勾选项都会导出。")+
            "\n"+UiText("跳过次数")+" · "+draft.Skipped,TextWrapping=TextWrapping.Wrap};
        var search=new TextBox{PlaceholderText=UiText("搜索原文或译文")};
        var list=new ListView{Height=160,ItemsSource=rows,SelectionMode=ListViewSelectionMode.Single};
        var original=new TextBlock{TextWrapping=TextWrapping.Wrap,MaxLines=5,IsTextSelectionEnabled=true};
        var edit=new TextBox{TextWrapping=TextWrapping.Wrap,MaxLength=2048,MaxHeight=110};
        var keep=new CheckBox{Content=UiText("导出这条字幕")};
        var count=new TextBlock();
        foreach(var element in new UIElement[]{warning,search,list,original,edit,keep,count})body.Children.Add(element);
        var dialog=UpdateDialog(title,new ScrollViewer{Content=body,MaxHeight=520},"ZIP");
        dialog.CloseButtonText=UiText("放弃字幕包");
        ScreenCaptionDraft.Row? current=null;
        void Check()
        {
            int n=rows.Count(r=>r.Include);
            count.Text=n+" / "+rows.Length;
            dialog.IsPrimaryButtonEnabled=n>0 && rows.All(r=>!r.Include || ScreenCaptionDraft.ValidValue(r.Value));
        }
        list.SelectionChanged+=(_,_)=>{
            current=null;
            var item=list.SelectedItem as ScreenCaptionDraft.Row;
            original.Text=item?.Key??"";
            edit.Text=item?.Value??"";
            keep.IsChecked=item?.Include??false;
            edit.IsEnabled=keep.IsEnabled=item!=null;
            current=item;
        };
        search.TextChanged+=(_,_)=>{
            var query=search.Text.Trim();
            var found=rows.Where(r=>r.Key.Contains(query,StringComparison.OrdinalIgnoreCase) ||
                r.Value.Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource=found;
            if(found.Length>0)list.SelectedIndex=0;
        };
        edit.TextChanged+=(_,_)=>{if(current!=null){current.Value=edit.Text;Check();}};
        void Choose(bool include){if(current!=null){current.Include=include;Check();}}
        keep.Checked+=(_,_)=>Choose(true);
        keep.Unchecked+=(_,_)=>Choose(false);
        list.SelectedIndex=0;
        Check();
        while(!_closingRequested && !_windowClosed && !token.IsCancellationRequested)
        {
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || _closingRequested || _windowClosed || token.IsCancellationRequested)return;
            var picker=new FileSavePicker(AppWindow.Id){SuggestedFileName="TranslatorLAB-Captions",SuggestedStartLocation=PickerLocationId.Downloads};
            picker.FileTypeChoices.Add("ZIP",new List<string>{".zip"});
            var path=(await picker.PickSaveFileAsync())?.Path;
            if(path==null)continue;
            if(_windowClosed || _closingRequested || token.IsCancellationRequested)return;
            try
            {
                var viewer=PackagePaths.ResolveResourceDirectory("caption-viewer");
                var root=route==null?null:Path.GetDirectoryName(route.Executable);
                int total=await Task.Run(()=>draft.Save(path,root,viewer,token),token);
                if(!_windowClosed && !_closingRequested)
                    await UpdateDialog(title,string.Format(UiText("已处理 {0:N0} 条"),total)+"\n"+path).ShowAsync();
                return;
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){return;}
            catch(Exception ex) when(ex is not OutOfMemoryException)
            {
                if(!_closingRequested && !_windowClosed)
                    await UpdateDialog(title,UiText("请在游戏目录之外选择新的 ZIP 文件。")+"\n"+ex.Message).ShowAsync();
            }
        }
    }
}
