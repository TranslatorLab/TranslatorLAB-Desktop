using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.IO;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private async void ReviewPackClicked(object sender,RoutedEventArgs args)
    {
        if(_previewMode || _windowClosed || _closingRequested || _filePickerOpen)return;
        if(!CanUpdate || _exportingLanguagePack || _preparingHy)
        { UpdateStatus(UiText("请先停止翻译，再制作语言包。"));return; }
        using var stop=new CancellationTokenSource();
        var title=UiText("校对 Ren’Py 语言包");
        try
        {
            _filePickerOpen=true;
            var picker=new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add(".zip");
            var zip=await picker.PickSingleFileAsync();
            _filePickerOpen=false;
            if(zip==null || !CanUpdate)return;
            _setupCancellation=stop;
            UpdateShellSummary();
            UpdateStatus(title);
            var review=await Task.Run(()=>CreatorReview.Load(zip.Path,stop.Token));
            if(_windowClosed || _closingRequested)return;
            var editor=ReviewDialog(review);
            while(!_windowClosed && !_closingRequested)
            {
                if(await editor.ShowAsync()!=ContentDialogResult.Primary)
                {
                    if(_windowClosed || _closingRequested || !review.Rows.Any(r=>r.Changed))return;
                    var discard=UpdateDialog(title,UiText("关闭并放弃未保存的修改？"),"放弃修改");
                    discard.CloseButtonText=UiText("保留编辑");
                    if(await discard.ShowAsync()==ContentDialogResult.Primary)return;
                    continue;
                }
                if(_windowClosed || _closingRequested)return;
                try
                {
                    var save=new FileSavePicker(AppWindow.Id){SuggestedFileName=Path.GetFileNameWithoutExtension(zip.Path)+"-review",
                        SuggestedStartLocation=PickerLocationId.Downloads};
                    save.FileTypeChoices.Add("ZIP",new List<string>{".zip"});
                    _filePickerOpen=true;
                    var dest=await save.PickSaveFileAsync();
                    _filePickerOpen=false;
                    if(dest==null || _closingRequested || _windowClosed)continue;
                    await Task.Run(()=>review.SaveAsync(dest.Path,stop.Token));
                    if(!_windowClosed && !_closingRequested)
                        await ShowLanguagePackageMessageAsync(UiText("语言包已保存"),dest.Path);
                    return;
                }
                catch(Exception e) when(e is not OperationCanceledException)
                {
                    _filePickerOpen=false;
                    await ShowLanguagePackageMessageAsync(title,e.Message);
                }
            }
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        catch(Exception e)
        {
            await ShowLanguagePackageMessageAsync(title,UiText("校对工具可打开从项目直接导出的独立 ZIP，无需重新翻译。")+"\n"+e.Message);
        }
        finally
        {
            _filePickerOpen=false;
            if(_setupCancellation==stop)_setupCancellation=null;
            if(!_windowClosed && !_closingRequested){UpdateStatus("");RenderHyStatus();UpdateShellSummary();}
        }
    }

    private ContentDialog ReviewDialog(CreatorReview review)
    {
        var panel=new StackPanel{Spacing=8,MaxWidth=450};
        var search=new TextBox{PlaceholderText=UiText("搜索原文或译文")};
        var shortFirst=new CheckBox{Content=UiText("短句优先"),IsChecked=true};
        var changedOnly=new CheckBox{Content=UiText("仅显示修改项")};
        var filters=new StackPanel{Orientation=Orientation.Horizontal,Spacing=12};
        filters.Children.Add(shortFirst);
        filters.Children.Add(changedOnly);
        var lines=new ListView{Height=138,SelectionMode=ListViewSelectionMode.Single};
        var position=new TextBlock{TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true,FontSize=12};
        var source=new TextBox{Header=UiText("原文"),IsReadOnly=true,TextWrapping=TextWrapping.Wrap,MaxHeight=96,AcceptsReturn=true};
        var target=new TextBox{Header=UiText("译文"),TextWrapping=TextWrapping.Wrap,MaxHeight=136,AcceptsReturn=true,MaxLength=32768};
        var reset=new Button{Content=UiText("恢复本条")};
        var count=new TextBlock{VerticalAlignment=VerticalAlignment.Center};
        var bottom=new StackPanel{Orientation=Orientation.Horizontal,Spacing=12};
        bottom.Children.Add(reset);bottom.Children.Add(count);
        var warning=new TextBlock{Text=UiText("请保留原文的变量和格式标签。"),TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed};
        panel.Children.Add(new TextBlock{Text=UiText("离线校对。同一原文的所有位置共用一条译文。"),TextWrapping=TextWrapping.Wrap});
        foreach(var control in new FrameworkElement[]{search,filters,lines,position,source,target,warning,bottom})panel.Children.Add(control);
        var editor=UpdateDialog(UiText("校对 Ren’Py 语言包")+" · "+review.Source+" → "+review.Target,
            new ScrollViewer{Content=panel,MaxHeight=520},"另存为新语言包");
        var edits=review.Rows.Count(r=>r.Changed);
        var sorted=review.Rows.OrderBy(r=>r.Original.Length).ToArray();
        CreatorReview.Row? current=null;
        bool selecting=false;
        void Update()
        {
            var valid=current?.Valid!=false;
            reset.IsEnabled=current?.Changed==true;
            target.IsEnabled=current!=null;
            warning.Visibility=valid?Visibility.Collapsed:Visibility.Visible;
            lines.IsEnabled=search.IsEnabled=shortFirst.IsEnabled=changedOnly.IsEnabled=valid;
            editor.IsPrimaryButtonEnabled=valid && edits>0;
            count.Text=$"{lines.Items.Count:N0} / {review.Rows.Count:N0}   ·   "+string.Format(UiText("已修改 {0:N0} 条"),edits);
        }
        void Select()
        {
            selecting=true;
            current=lines.SelectedItem as CreatorReview.Row;
            source.Text=current?.Original??"";
            target.Text=current?.Value??"";
            position.Text=current?.Location??"";
            selecting=false;
            Update();
        }
        void Filter()
        {
            if(current?.Valid==false)return;
            var phrase=search.Text.Trim();
            var before=current;
            var pool=shortFirst.IsChecked==true?sorted:review.Rows;
            var matches=pool.Where(r=>(changedOnly.IsChecked!=true || r.Changed) &&
                (phrase.Length==0 || r.Original.Contains(phrase,StringComparison.OrdinalIgnoreCase) ||
                 r.Value.Contains(phrase,StringComparison.OrdinalIgnoreCase))).ToArray();
            lines.ItemsSource=matches;
            lines.SelectedItem=before!=null && matches.Contains(before)?before:matches.FirstOrDefault();
            Select();
            if(current!=null)lines.ScrollIntoView(current);
        }
        lines.SelectionChanged+=(_,_)=>Select();
        target.TextChanged+=(_,_)=>
        {
            if(selecting || current==null)return;
            bool changed=current.Changed;
            current.Value=target.Text.ReplaceLineEndings("\n");
            if(changed!=current.Changed)edits+=current.Changed?1:-1;
            Update();
        };
        reset.Click+=(_,_)=>{if(current!=null)target.Text=current.Draft;};
        search.TextChanged+=(_,_)=>Filter();
        shortFirst.Click+=(_,_)=>Filter();
        changedOnly.Click+=(_,_)=>Filter();
        Filter();
        return editor;
    }
}
