using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using TranslatorLab.Adapters;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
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
                "选择包含 game 的 Ren’Py 项目目录。请在同版本副本中验证 ZIP。"];
            var format=Add("Format",["Ren’Py · SDK / tl","RPG Maker MV / MZ","Unity / Godot · CSV","Ren’Py · game / .rpy · .rpyc · .rpa"],3);
            var hint=new TextBlock{Text=UiText(hints[3]),TextWrapping=TextWrapping.Wrap};
            body.Children.Add(hint);
            format.SelectionChanged+=(_,_)=>{if(format.SelectedIndex>=0)hint.Text=UiText(hints[format.SelectedIndex]);};
            var langs=HyLanguageCatalog.Languages.ToArray();
            var names=langs.Select(l=>(UiLanguages.FirstOrDefault(u=>HyLanguageCatalog.Normalize(u.Tag)==l.Code).Label??l.EnglishName)+" · "+l.Code).ToArray();
            var source=Add(UiText("原文语言"),names,Array.FindIndex(langs,l=>l.Code==(settings.SourceLanguage=="auto"?"en":settings.SourceLanguage)));
            var target=Add(UiText("翻译为"),names,Array.FindIndex(langs,l=>l.Code==settings.TargetLanguage));
            var engine=Add(UiText("翻译模型"),["HY-MT2 · GGUF","API"],0);
            var dialog=UpdateDialog(title,new ScrollViewer{Content=body,MaxHeight=470},"翻译并导出");
            void Check()=>dialog.IsPrimaryButtonEnabled=source.SelectedIndex>=0 && target.SelectedIndex>=0 && source.SelectedIndex!=target.SelectedIndex &&
                (engine.SelectedIndex==1 || langs[target.SelectedIndex].GameTarget);
            source.SelectionChanged+=(_,_)=>Check();
            target.SelectionChanged+=(_,_)=>Check();
            engine.SelectionChanged+=(_,_)=>Check();
            Check();
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary || !CanUpdate)return;
            settings.SourceLanguage=langs[source.SelectedIndex].Code;
            settings.TargetLanguage=langs[target.SelectedIndex].Code;
            var kind=(CreatorFormat)format.SelectedIndex;
            _filePickerOpen=true;
            string? input;
            if(kind==CreatorFormat.Csv)
            {
                var picker=new FileOpenPicker(AppWindow.Id);
                picker.FileTypeFilter.Add(".csv");
                input=(await picker.PickSingleFileAsync())?.Path;
            }
            else input=(await new FolderPicker(AppWindow.Id).PickSingleFolderAsync())?.Path;
            if(input==null || _closingRequested || _windowClosed)return;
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
                await using var local=adapter==null?new OfflineTranslationProvider():null;
                ITranslationProvider provider=adapter==null?local!:new ApiTranslationProvider(adapter);
                var id=adapter==null?choice?.Hash??HyModelDownload.Sha:adapter.Endpoint.AbsoluteUri+" "+adapter.Model;
                var pattern=UiText("已处理 {0:N0} 条");
                var reports=new Progress<int>(n=>{if(!done && !_windowClosed)state.Text=string.Format(pattern,n);});
                count=await Task.Run(()=>CreatorExport.RunAsync(kind,input,zip,settings,id,provider,reports,stop.Token));
            }
            finally {done=true;progress.Hide();await shown;}
            if(!_closingRequested && !_windowClosed)
                await UpdateDialog(title,UiText("导出完成。请检查包内报告和未翻译内容。")+(kind==CreatorFormat.RenPyProject?"\n"+UiText("游戏中按 Ctrl + Shift + L，可在已安装的 TranslatorLAB 语言和原文之间切换。"):"")+"\n"+string.Format(UiText("已处理 {0:N0} 条"),count)+"\n"+zip).ShowAsync();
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
