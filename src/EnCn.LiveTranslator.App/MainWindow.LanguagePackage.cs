using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private bool _exportingLanguagePack;
    private string? _languagePackExportProjectId;
    private CancellationTokenSource? _languagePackExportCancellation;
    private Task<RenPyNativePackageExportResult>? _languagePackExportTask;

    private async void ExportLanguagePackClicked(object sender, RoutedEventArgs args)
    {
        if (_previewMode || _filePickerOpen || _exportingLanguagePack || _closingRequested) return;
        if (_selectedProject is null)
        {
            await ShowLanguagePackageMessageAsync(UiText("导出语言包"), UiText("请先从左侧选择一个 Ren'Py 游戏项目。"));
            return;
        }

        var project = _selectedProject;
        var sourceLanguage = SelectedTag(SourceLanguageComboBox, "en");
        var targetLanguage = SelectedTag(TargetLanguageComboBox, "zh-CN");
        _exportingLanguagePack = true;
        _languagePackExportProjectId = project.Id;
        ExportLanguagePackMenuItem.IsEnabled = false;
        try
        {
            var game = GameDetector.Detect(project.ExecutablePath);
            if (game.Engine != GameEngineKind.RenPy)
            {
                await ShowLanguagePackageMessageAsync(UiText("导出语言包"), UiText("独立语言包目前支持 Ren'Py 游戏。"));
                return;
            }
            if (IsLanguageExportTransitioning(project.Id))
            {
                await ShowLanguagePackageMessageAsync(UiText("导出语言包"), UiText("请等待当前游戏的翻译会话启动或停止完成，再导出语言包。"));
                return;
            }
            _filePickerOpen = true;
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = SafePackageFileName(project.DisplayName) + "-" + targetLanguage,
                SuggestedStartLocation = PickerLocationId.Downloads,
                CommitButtonText = UiText("导出语言包"),
            };
            picker.FileTypeChoices.Add("ZIP", new List<string> { ".zip" });
            var destination = await picker.PickSaveFileAsync();
            _filePickerOpen = false;
            if (destination is null || _windowClosed || _closingRequested) return;
            // The game can exit while the save picker is open. Resolve the
            // current cache now, never write through a stale runtime instance.
            if (IsLanguageExportTransitioning(project.Id))
            {
                await ShowLanguagePackageMessageAsync(UiText("导出语言包"), UiText("请等待当前游戏的翻译会话启动或停止完成，再导出语言包。"));
                return;
            }
            var activeCache = _runningProjectId == project.Id ? _runtime?.TranslationCache : null;
            if (activeCache != null && _runtime?.MatchesPair(sourceLanguage, targetLanguage) != true)
            {
                await ShowLanguagePackageMessageAsync(UiText("导出语言包"), UiText("翻译语言已更改，请重新选择要导出的语言包。"));
                return;
            }
            UpdateStatus(UiText("正在整理已保存的译文并生成独立语言包…"));
            _languagePackExportCancellation = new CancellationTokenSource();
            var cancellationToken = _languagePackExportCancellation.Token;
            _languagePackExportTask = Task.Run(async () =>
            {
                return await LibraryExport.ExportAsync(game, activeCache, sourceLanguage, targetLanguage,
                    destination.Path, cancellationToken);
            }, cancellationToken);
            var result = await _languagePackExportTask;
            if (_windowClosed || _closingRequested) return;
            UpdateStatus(UiText("语言包已导出：{0}", result.Path));
            var summary = UiText("已导出 {0:N0} 条译文。将 ZIP 解压到同版本游戏的根目录，让 game 文件夹合并；重新打开游戏后，在语言菜单中选择目标语言。无需安装翻译器或配置 API。", result.TranslatedStrings);
            if (result.ConflictingSources > 0)
                summary += "\n\n" + UiText("另有 {0:N0} 条同源文本存在上下文译文冲突，独立包保留原文；全部候选仍保存在工作语言包中。", result.ConflictingSources);
            await ShowLanguagePackageMessageAsync(UiText("语言包已导出"), summary + "\n\n" + result.Path);
        }
        catch (OperationCanceledException) when (_closingRequested || _languagePackExportCancellation?.IsCancellationRequested == true)
        {
        }
        catch (Exception exception)
        {
            if (!_windowClosed && !_closingRequested)
            {
                UpdateStatus(UiText("导出语言包失败：{0}", exception.Message));
                await ShowLanguagePackageMessageAsync(UiText("导出语言包失败"), exception.Message);
            }
        }
        finally
        {
            _filePickerOpen = false;
            _exportingLanguagePack = false;
            _languagePackExportProjectId = null;
            _languagePackExportTask = null;
            _languagePackExportCancellation?.Dispose();
            _languagePackExportCancellation = null;
            if (!_windowClosed) ExportLanguagePackMenuItem.IsEnabled = true;
        }
    }

    private bool IsLanguageExportTransitioning(string projectId) => _runningProjectId == projectId
        && (_uiState is RuntimeUiState.Starting or RuntimeUiState.Stopping or RuntimeUiState.Closing);

    private async Task CancelLanguagePackageExportAsync()
    {
        var task = _languagePackExportTask;
        _languagePackExportCancellation?.Cancel();
        if (task is null) return;
        // Closing waits for the writer's temporary-file cleanup, then the
        // normal runtime shutdown can flush its final translation snapshot.
        try { await task; }
        catch (Exception) when (_closingRequested) { }
    }

    private async Task ShowLanguagePackageMessageAsync(string title, string text)
    {
        if (_windowClosed || _closingRequested) return;
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.ActualTheme,
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            CloseButtonText = UiText("关闭"),
        };
        await dialog.ShowAsync();
    }

    private static string SafePackageFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return string.IsNullOrEmpty(safe) ? "Translation" : safe[..Math.Min(safe.Length, 80)];
    }
}
