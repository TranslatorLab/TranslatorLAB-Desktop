using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private static TranslationLineGroup LineGroup(ProgressGroup section) => section switch
    {
        ProgressGroup.Names => TranslationLineGroup.Names,
        ProgressGroup.Interface => TranslationLineGroup.Interface,
        ProgressGroup.Choices => TranslationLineGroup.Choices,
        ProgressGroup.Other => TranslationLineGroup.Other,
        _ => TranslationLineGroup.StoryLines
    };

    private bool _editorOpen;

    private async void CorrectTranslationClicked(object sender, RoutedEventArgs args)
    {
        if (_editorOpen || _previewMode || _closingRequested || _details is not { } details ||
            _section is not { } section || section == ProgressGroup.Chapters ||
            sender is not Button { DataContext: ComparisonRow { Original: { CanCorrect: true } original } }) return;

        var chapter = _chapter;
        var generation = _viewGeneration;
        var editor = new TextBox
        {
            Header = UiText("译文"), Text = original.Translation, TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true, MinHeight = 72, MaxHeight = 200
        };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock { Text = UiText("原文"), Opacity = 0.75 });
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = 138,
            Content = new TextBlock { Text = original.Source, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
        });
        content.Children.Add(editor);
        content.Children.Add(new TextBlock
        {
            Text = UiText("仅修改当前项目和语言方向的译文。请保留原文里的变量和格式标记。"),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8
        });
        content.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme,
            Title = UiText("校对译文"), PrimaryButtonText = UiText("保存译文"),
            CloseButtonText = UiText("取消"), Content = content
        };

        bool saving = false;
        bool Current() => !_closingRequested && !_windowClosed && _viewGeneration == generation && ReferenceEquals(_details, details);
        dialog.Opened += (_, _) => { editor.Focus(FocusState.Programmatic); editor.SelectAll(); };
        dialog.Closing += (_, e) => { if (saving && !_closingRequested) e.Cancel = true; };
        dialog.PrimaryButtonClick += async (_, e) =>
        {
            e.Cancel = true;
            if (saving) return;
            var deferral = e.GetDeferral();
            saving = true;
            editor.IsReadOnly = true;
            try
            {
                if (!Current()) throw new TranslationCorrectionException(TranslationCorrectionError.Stale);
                await details.SaveCorrectionAsync(LineGroup(section), chapter, original, editor.Text, CancellationToken.None);
                e.Cancel = false;
                if (Current())
                {
                    ++_viewGeneration;
                    _detailRead = null;
                    _nextDetailRefresh = 0;
                    RefreshDetails();
                }
            }
            catch (Exception ex)
            {
                error.Text = UiText(ex is TranslationCorrectionException ? ex.Message : "无法保存校对。请检查项目目录和写入权限。");
                error.Visibility = Visibility.Visible;
            }
            finally
            {
                saving = false;
                editor.IsReadOnly = false;
                deferral.Complete();
            }
        };
        _editorOpen = true;
        try { await dialog.ShowAsync(); }
        catch (Exception) when (_windowClosed || _closingRequested) { }
        catch (Exception) { DetailMessage.Text = UiText("无法读取当前页，请重新展开。"); }
        finally { _editorOpen = false; }
    }
}
