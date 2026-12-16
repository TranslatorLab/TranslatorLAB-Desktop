using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private static string? FindVersionCandidate(string path, string[] known)
    {
        try { return GameLibrary.Candidate(GameDetector.Detect(path), known); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or InvalidDataException or System.Text.Json.JsonException or ArgumentException) { return null; }
    }

    private async Task<bool> ConfirmVersionAsync(string path, string previous, bool allowSeparate)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.ActualTheme,
            Title = UiText("继承旧版译文？"),
            Content = new TextBlock
            {
                Text = previous + "\n↓\n" + path + "\n\n" +
                    UiText("仅复用原文、语言和语境匹配的译文。新版使用独立运行副本，旧版和原游戏文件保持不变。"),
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            },
            PrimaryButtonText = UiText("关联新版本"),
            SecondaryButtonText = allowSeparate ? UiText("作为独立游戏添加") : "",
            CloseButtonText = UiText("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.Secondary) return true;
        if (choice != ContentDialogResult.Primary || _closingRequested || _windowClosed) return false;
        await Task.Run(() => GameLibrary.Associate(GameDetector.Detect(path), previous));
        return true;
    }

    private async void LinkVersionClicked(object sender, RoutedEventArgs args)
    {
        if (_previewMode || _filePickerOpen || _closingRequested || _projectStoreBlocked) return;
        var project = _selectedProject;
        if (project == null) { UpdateStatus(UiText("请先在左侧选择旧版游戏。")); return; }
        _filePickerOpen = true;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
                CommitButtonText = UiText("选择新版本的游戏程序")
            };
            picker.FileTypeFilter.Add(".exe");
            var file = await picker.PickSingleFileAsync();
            if (file == null || _closingRequested || _windowClosed) return;
            if (await ConfirmVersionAsync(file.Path, project.ExecutablePath, false))
                await AddProjectFromPathAsync(file.Path, checkVersion: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_windowClosed) ShowProjectStoreError(ex.Message); }
        finally { _filePickerOpen = false; }
    }

    private async void GameLibraryClicked(object sender, RoutedEventArgs args)
    {
        if (_previewMode || _closingRequested) return;
        try
        {
            var directory = _selectedProject == null ? null : GameLibrary.Current(_selectedProject.ExecutablePath);
            var path = directory ?? GameLibrary.Root;
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.ActualTheme,
                Title = UiText("游戏资料库"),
                Content = new TextBlock
                {
                    Text = (_selectedProject?.DisplayName ?? "TranslatorLAB") + "\n" + path + "\n\n" +
                        UiText("首次翻译时自动导入已有译文。游戏运行副本和本地存档会占用额外空间，请勿删除运行目录。"),
                    TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                },
                PrimaryButtonText = UiText("打开资料库"), CloseButtonText = UiText("知道了")
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            GameLibrary.Guard(path);
            Directory.CreateDirectory(path);
            await Windows.System.Launcher.LaunchFolderPathAsync(path);
        }
        catch (Exception ex) { if (!_windowClosed) ShowProjectStoreError(ex.Message); }
    }
}
