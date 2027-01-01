using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using TranslatorLab.Adapters;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private string? _capturedDialoguePath;

    private async void CreatorClicked(object sender,RoutedEventArgs args)
    {
        if (_previewMode || _filePickerOpen || _exportingLanguagePack || _closingRequested) return;
        var title=UiText("开发者 · 制作语言包");
        if (!CanUpdate || _preparingHy) { UpdateStatus(UiText("请先停止翻译，再制作语言包。")); return; }
        using var stop=new CancellationTokenSource();
        try
        {
            var settings=ReadSettings();
            settings.UseHyTranslation();
            var body=new StackPanel{Spacing=10,MaxWidth=420};
            ComboBox Add(string label,string[] values,int index)
            {
                var box=new ComboBox{Header=label,ItemsSource=values,SelectedIndex=Math.Max(0,index),
                    HorizontalAlignment=HorizontalAlignment.Stretch,MaxDropDownHeight=230};
                body.Children.Add(box);
                return box;
            }
            body.Children.Add(new TextBlock{Text=UiText("选择你有权翻译的项目，输出到项目之外。请先在副本验证。"),TextWrapping=TextWrapping.Wrap});
            string[] hints=["选择 SDK 生成的 game/tl/语言 目录。保留现有译文，输出可合并的 ZIP。",
                "选择含 data 或 www/data 的项目。只在游戏副本中合并 ZIP，避免覆盖原版。",
                "选择 CSV 文件。将生成的表格导入编辑器后重新构建游戏。",
                "选择包含 game 的 Ren’Py 项目目录。请在同版本副本中验证 ZIP。",
                "选择可信的 SugarCube 2 网页。生成的 HTML 包含原游戏和脚本，请放到原网页旁边打开。",
                "选择你有权翻译的项目，输出到项目之外。请先在副本验证。",
                "区域字幕 · OCR","Ren’Py SDK · dialogue.tab · UTF-8 · --strings"];
            var captured=_capturedDialoguePath;
            bool haveTable=captured!=null && File.Exists(captured);
            bool chinese=UiText("开发者 · 制作语言包").Contains("开发者");
            var format=Add("Format",["Ren’Py · SDK / tl","RPG Maker MV / MZ","Unity / Godot · CSV  |  Godot · PCK / EXE / TRANSLATION / TRES / PO / MO","Ren’Py · game / .rpy · .rpyc · .rpa","Twine 2 · SugarCube 2 · HTML","Unity Mono x64 · EXE → BepInEx 5 · Offline","Unity IL2CPP / MPQ / TKPK · EXE → Windows OCR · Offline","Ren’Py · SDK / dialogue.tab"],haveTable?(int)CreatorFormat.RenPyDialogue:3);
            var hint=new TextBlock{Text=UiText(hints[format.SelectedIndex]),TextWrapping=TextWrapping.Wrap};
            body.Children.Add(hint);
            format.SelectionChanged+=(_,_)=>{if(format.SelectedIndex>=0)hint.Text=UiText(hints[format.SelectedIndex])+(format.SelectedIndex==2?"\nGodot 4 · PCK / EXE / .translation / .tres / .mo / .po → CSV + PO":"");};
            var recent=new CheckBox{Content=new TextBlock{Text=(chinese?"使用本次提取的对白":"Use captured dialogue")+
                "\n"+System.IO.Path.GetFileName(captured),TextWrapping=TextWrapping.Wrap},IsChecked=false,
                Visibility=haveTable?Visibility.Visible:Visibility.Collapsed};
            body.Children.Add(recent);
            format.SelectionChanged+=(_,_)=>recent.Visibility=haveTable && (CreatorFormat)format.SelectedIndex==CreatorFormat.RenPyDialogue
                ?Visibility.Visible:Visibility.Collapsed;
            var reuse=new CheckBox{Content=UiText("从旧版 ZIP 沿用原文完全相同的译文")};
            body.Children.Add(reuse);
            format.SelectionChanged+=(_,_)=>reuse.Visibility=CreatorExport.SupportsReuse((CreatorFormat)format.SelectedIndex)?Visibility.Visible:Visibility.Collapsed;
            var langs=HyLanguageCatalog.Languages.ToArray();
            var names=langs.Select(l=>(UiLanguages.FirstOrDefault(u=>HyLanguageCatalog.Normalize(u.Tag)==l.Code).Label??l.EnglishName)+" · "+l.Code).ToArray();
            var source=Add(UiText("原文语言"),names,Array.FindIndex(langs,l=>l.Code==(settings.SourceLanguage=="auto"?"en":settings.SourceLanguage)));
            var target=Add(UiText("翻译为"),names,Array.FindIndex(langs,l=>l.Code==settings.TargetLanguage));
            var engine=Add(UiText("翻译模型"),["HY-MT3 · GGUF","API"],0);
            format.SelectionChanged+=(_,_)=>{
                engine.IsEnabled=(CreatorFormat)format.SelectedIndex is not (CreatorFormat.UnityMono or CreatorFormat.UnityCaptions);
                if(!engine.IsEnabled)engine.SelectedIndex=0;
            };
            var dialog=UpdateDialog(title,new ScrollViewer{Content=body,MaxHeight=470},"翻译并导出");
            dialog.SecondaryButtonText=chinese?"提取对白":"Ren’Py → TAB";
            void Check()=>dialog.IsPrimaryButtonEnabled=source.SelectedIndex>=0 && target.SelectedIndex>=0 && source.SelectedIndex!=target.SelectedIndex &&
                (engine.SelectedIndex==1 || langs[target.SelectedIndex].GameTarget);
            source.SelectionChanged+=(_,_)=>Check();
            target.SelectionChanged+=(_,_)=>Check();
            engine.SelectionChanged+=(_,_)=>Check();
            Check();
            var result=await dialog.ShowAsync();
            if(!CanUpdate || _closingRequested || _windowClosed)return;
            if(result==ContentDialogResult.Secondary)
            {
                _filePickerOpen=true;
                var select=new FileOpenPicker(AppWindow.Id);
                select.FileTypeFilter.Add(".exe");
                select.CommitButtonText=chinese?"选择有权导出对白的 Ren’Py 项目":"Select your authorized Ren’Py project";
                var selected=await select.PickSingleFileAsync();
                if(selected==null || !CanUpdate || _closingRequested || _windowClosed)return;
                var path=RenPyDialogueCapture.Arm(GameDetector.Detect(selected.Path));
                _capturedDialoguePath=path;
                string notice=chinese
                    ?"请在 30 分钟内用本软件启动选定游戏一次。仅导出已加载的原文对白和选项，不自动翻译。完成后，停止翻译并在开发者工具中选择 Ren’Py · SDK / dialogue.tab 导入下方文件。退出本软件可取消等待。"
                    :"Launch the selected game through this app within 30 minutes. Only loaded original dialogue and choices are exported, once. Stop translation, then import this file via Ren’Py · SDK / dialogue.tab. Exit the app to cancel before launch.";
                await UpdateDialog(title,new TextBlock{Text=notice+"\n\n"+path,TextWrapping=TextWrapping.Wrap,
                    IsTextSelectionEnabled=true}).ShowAsync();
                return;
            }
            if(result!=ContentDialogResult.Primary)return;
            settings.SourceLanguage=langs[source.SelectedIndex].Code;
            settings.TargetLanguage=langs[target.SelectedIndex].Code;
            var kind=(CreatorFormat)format.SelectedIndex;
            _filePickerOpen=true;
            string? input;
            if(kind is CreatorFormat.UnityMono or CreatorFormat.UnityCaptions)
            {
                var picker=new FileOpenPicker(AppWindow.Id);
                picker.FileTypeFilter.Add(".exe");
                input=(await picker.PickSingleFileAsync())?.Path;
            }
            else if(kind==CreatorFormat.RenPyDialogue && haveTable && recent.IsChecked==true)input=captured;
            else if(kind==CreatorFormat.RenPyDialogue)
            {
                var picker=new FileOpenPicker(AppWindow.Id);
                picker.FileTypeFilter.Add(".tab");
                input=(await picker.PickSingleFileAsync())?.Path;
            }
            else if(kind==CreatorFormat.Twine)
            {
                var picker=new FileOpenPicker(AppWindow.Id);
                picker.FileTypeFilter.Add(".html");
                picker.FileTypeFilter.Add(".htm");
                input=(await picker.PickSingleFileAsync())?.Path;
            }
            else if(kind==CreatorFormat.Csv)
            {
                var picker=new FileOpenPicker(AppWindow.Id);
                picker.FileTypeFilter.Add(".csv");
                picker.FileTypeFilter.Add(".pck");
                picker.FileTypeFilter.Add(".translation");
                picker.FileTypeFilter.Add(".tres");
                picker.FileTypeFilter.Add(".mo");
                picker.FileTypeFilter.Add(".po");
                picker.FileTypeFilter.Add(".exe");
                input=(await picker.PickSingleFileAsync())?.Path;
            }
            else input=(await new FolderPicker(AppWindow.Id).PickSingleFolderAsync())?.Path;
            if(input==null || _closingRequested || _windowClosed)return;
            string? previous=null;
            if(CreatorExport.SupportsReuse(kind) && reuse.IsChecked==true)
            {
                var old=new FileOpenPicker(AppWindow.Id);
                old.FileTypeFilter.Add(".zip");
                old.CommitButtonText=UiText("选择同一游戏的旧版语言包");
                previous=(await old.PickSingleFileAsync())?.Path;
                if(previous==null || _closingRequested || _windowClosed)return;
            }
            var save=new FileSavePicker(AppWindow.Id){SuggestedFileName="TranslatorLAB-"+kind+"-"+settings.TargetLanguage,
                SuggestedStartLocation=PickerLocationId.Downloads};
            save.FileTypeChoices.Add("ZIP",new List<string>{".zip"});
            var zip=(await save.PickSaveFileAsync())?.Path;
            _filePickerOpen=false;
            if(zip==null || !CanUpdate)return;
            ChatAdapter? adapter=null;
            if(engine.SelectedIndex==1)
            {
                adapter=await AskApiAsync(title,true);
                if(adapter==null || !CanUpdate)return;
            }
            _setupCancellation=stop;
            UpdateShellSummary();
            var state=new TextBlock{Text=UiText("翻译并导出"),TextWrapping=TextWrapping.Wrap};
            var panel=new StackPanel{Spacing=12};
            panel.Children.Add(state);
            panel.Children.Add(new ProgressBar{IsIndeterminate=true,Width=300});
            var progress=UpdateDialog(title,panel);
            progress.CloseButtonText=UiText("取消");
            bool done=false;
            progress.Closing+=(_,_)=>{if(!done)stop.Cancel();};
            var shown=progress.ShowAsync();
            int count;
            try
            {
                var choice=adapter==null?HyModels.Read(HyRoot):null;
                if(adapter==null)
                {
                    await PrepareHyModelAsync(s=>state.Text=s,stop.Token,choice);
                    OfflineTranslationProvider.ValidateSettings(settings);
                }
                await using var local=adapter==null?new OfflineTranslationProvider(standalone:true):null;
                ITranslationProvider provider=adapter==null?local!:new ApiTranslationProvider(adapter);
                var id=adapter==null?choice?.Hash??HyModelDownload.Sha:adapter.Endpoint.AbsoluteUri+" "+adapter.Model;
                var pattern=UiText("已处理 {0:N0} 条");
                var reports=new Progress<int>(n=>{if(!done && !_windowClosed)state.Text=string.Format(pattern,n);});
                count=await Task.Run(()=>CreatorExport.RunAsync(kind,input,zip,settings,id,provider,reports,stop.Token,previousPack:previous));
            }
            finally {done=true;progress.Hide();await shown;}
            if(!_closingRequested && !_windowClosed && kind is CreatorFormat.RenPyProject or CreatorFormat.RenPyDialogue)
                await ShowRenPyDeliveryAsync(zip, count);
            else if(!_closingRequested && !_windowClosed)
                await UpdateDialog(title,UiText("导出完成。请检查包内报告和未翻译内容。")+((kind == CreatorFormat.Twine)?"\n"+UiText("游戏中按 Ctrl + Shift + L，可在已安装的 TranslatorLAB 语言和原文之间切换。"):"")+"\n"+string.Format(UiText("已处理 {0:N0} 条"),count)+"\n"+zip).ShowAsync();
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested) {}
        catch(Exception ex)
        {
            if(!_windowClosed && !_closingRequested)UpdateStatus(title+" · "+ex.Message);
        }
        finally
        {
            _filePickerOpen=false;
            if(_setupCancellation==stop)_setupCancellation=null;
            if(!_windowClosed && !_closingRequested){RenderHyStatus();UpdateShellSummary();}
        }
    }
}
