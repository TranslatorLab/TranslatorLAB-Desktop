using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private bool _exportingLanguagePack;
    private string? _languagePackExportProjectId;
    private CancellationTokenSource? _languagePackExportCancellation;
    private Task<RenPyNativePackageExportResult>? _languagePackExportTask;

    private async void ExportLanguagePackClicked(object sender, RoutedEventArgs args)
    {
        if (AllOfflineActive) { UpdateStatus(UiText("请先停止全部离线翻译。")); return; }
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
            var key = project.Id + "|" + sourceLanguage + "|" + targetLanguage;
            var progress = _runningProjectId == project.Id && _progressOwnerKey == key ? _runtime?.ProgressSnapshot
                : _progressHistory.TryGetValue(key, out var previous) ? previous.Progress : null;
            await ShowRenPyDeliveryAsync(result.Path, result.TranslatedStrings, result.ConflictingSources,
                result.SkippedEntries, progress);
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

    private ContentDialog RenPyDeliveryDialog(string path, int count, int conflicts, int skipped,
        TranslationProgressSnapshot? progress)
    {
        var panel = new StackPanel { Spacing = 12, MaxWidth = 440 };
        void Add(string text, bool strong = false) => panel.Children.Add(new TextBlock {
            Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            FontSize = strong ? 16 : 14, Opacity = strong ? 1 : 0.88
        });
        Add(UiText("已打包 {0:N0} 条译文", count), true);
        if (progress is { IsCatalogInitialized:true, TotalKnownLines: >0 } &&
            progress.TotalKnownLines > progress.TranslatedLines)
            Add(UiText("上次扫描仍有 {0:N0} 行未译。导出按原文去重，数量可能与进度不同。",
                progress.TotalKnownLines - progress.TranslatedLines));
        if (conflicts > 0 || skipped > 0)
            Add(UiText("有 {0:N0} 个原文存在多个译法，另有 {1:N0} 条记录未导出。", conflicts, skipped));
        if (count > 0)
        {
            Add(UiText("把整个 ZIP 发给对方。缺少译文的部分会保留原文。"));
            Add(UiText("Windows 安装方法"), true);
            Add(UiText("1. 关闭游戏，右键 ZIP 选择「全部解压」。") + "\n" +
                UiText("2. 双击 Install.exe，选择同版本游戏的启动程序，确认安装。") + "\n" +
                UiText("3. 打开游戏，在「设置 → 语言」选择已安装的语言。找不到选项时，在主菜单按 Ctrl + Shift + L 切换或还原。"));
            Add(UiText("收件人无需安装翻译器。手动安装和开发者说明见 README.txt。"));
        }
        else Add(UiText("没有可安装的译文。请检查项目、语言和翻译进度，暂时不要分发此文件。"));
        Add(path);
        var dialog = UpdateDialog(UiText("语言包已导出"), new ScrollViewer {
            Content = panel, MaxHeight = Math.Clamp(RootGrid.ActualHeight-245,160,510),
            HorizontalScrollMode = ScrollMode.Disabled
        }, "在文件夹中显示");
        dialog.CloseButtonText = UiText("关闭");
        return dialog;
    }

    private async Task ShowRenPyDeliveryAsync(string path, int count, int conflicts = 0, int skipped = 0,
        TranslationProgressSnapshot? progress = null)
    {
        if (_previewMode || _closingRequested || _windowClosed) return;
        var answer = await RenPyDeliveryDialog(path, count, conflicts, skipped, progress).ShowAsync();
        if (answer != ContentDialogResult.Primary || _windowClosed || _closingRequested) return;
        try
        {
            var zip = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var folder = await zip.GetParentAsync();
            var options = new Windows.System.FolderLauncherOptions();
            options.ItemsToSelect.Add(zip);
            if (folder != null && await Windows.System.Launcher.LaunchFolderAsync(folder, options)) return;
        }
        catch (Exception) { /* Preserve the successful export and its path. */ }
        if (!_windowClosed && !_closingRequested) UpdateStatus(UiText("语言包已导出：{0}", path));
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
