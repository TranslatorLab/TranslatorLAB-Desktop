using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private bool _removingProject;
    private string? _removalRunningId;

    private void RefreshRemovalButtons()
    {
        _removalRunningId = _runningProjectId;
        foreach (var item in _projectViewItems.Values) UpdateRemovalButton(item);
    }

    private void UpdateRemovalButton(GameProjectViewItem item)
    {
        var busy = _webStop!=null || AllOfflineActive || item.Project.Id == _runningProjectId || item.Project.Id == _retryProjectId;
        item.UpdateRemoval(!_removingProject && !_previewMode && !_projectStoreBlocked && !busy,
            AllOfflineActive ? UiText("请先停止全部离线翻译。")
                : UiText(busy ? "请先停止 {0} 的翻译" : "删除 {0} 的译文，无译文时移除项目", item.DisplayName));
    }

    private async void RemoveGameClicked(object sender, RoutedEventArgs args)
    {
        // Bind to the actual row, never the selected project: users can clear a
        // different game while keeping their selection and active session.
        if (sender is not Button { DataContext: GameProjectViewItem row } || !row.CanRemove
            || _webStop!=null || _removingProject || _previewMode || _filePickerOpen || _exportingLanguagePack
            || _windowClosed || _closingRequested || _projectStoreBlocked || _gameProjectStore == null)
            return;
        var project = _projects.FirstOrDefault(p => p.Id == row.Project.Id);
        if (project == null || project.Id == _runningProjectId || !CommitSelectedProjectSettings()) return;
        _removingProject = true;
        _filePickerOpen = true;
        RefreshRemovalButtons();
        try
        {
            using var plan = await Task.Run(() => new GameLibrary.ProjectRemoval(project.ExecutablePath));
            var clear = plan.HasTranslations;
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.ActualTheme,
                Title = UiText(clear ? "删除此游戏的本机译文？" : "从列表中移除此游戏？"),
                Content = new TextBlock
                {
                    Text = project.Title + "\n" + project.ExecutablePath + "\n\n" +
                        UiText(clear
                            ? "将永久删除此安装各版本、所有语言的本机译文（含校订）、历史候选、修复备份和翻译记录。项目仍留在列表中。"
                            : "没有找到本机译文。将移除此项目，重新添加时从空白译库开始。") +
                        "\n\n" + UiText("保留原游戏、运行副本和存档。不会自动导入旧译文。"),
                    TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                },
                PrimaryButtonText = UiText(clear ? "删除译文" : "移除项目"),
                CloseButtonText = UiText("取消"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || _windowClosed || _closingRequested
                || _runningProjectId == project.Id || !_projects.Any(p => p.Id == project.Id
                    && p.ExecutablePath == project.ExecutablePath)) return;

            // Validate the project-store fingerprint before touching any file.
            _gameProjectStore.Save(_projects);
            await Task.Run(plan.Confirm);
            if (!clear)
            {
                // Save the proposed list first. If another process modified it,
                // keep this row visible and let the user reload and retry.
                _gameProjectStore.Save(_projects.Where(p => p.Id != project.Id).ToList());
                _projects.RemoveAll(p => p.Id == project.Id);
                _projectsDirty = false;
            }
            await RefreshAfterProjectRemovalAsync(project.Id, clear);
            _projectStoreStatusIsError = false;
            ProjectStoreStatusTextBlock.Text = UiText(clear
                ? "已删除 {0} 的译文。再次点击可移除项目。" : "已从列表移除 {0}。", project.Title);
            ProjectStoreStatusTextBlock.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(ProjectStoreStatusTextBlock, ProjectStoreStatusTextBlock.Text);
        }
        catch (Exception ex)
        {
            if (!_windowClosed && !_closingRequested)
            {
                ShowProjectStoreError(UiText("删除未完成。请关闭该游戏并停止相关翻译，检查文件是否被占用后重试。"));
                ToolTipService.SetToolTip(ProjectStoreStatusTextBlock, ex.Message);
            }
        }
        finally
        {
            _filePickerOpen = false;
            _removingProject = false;
            RefreshRemovalButtons();
        }
    }

    private async Task RefreshAfterProjectRemovalAsync(string id, bool retained)
    {
        _projectIndicators.Remove(id);
        if (_retryMessageKey?.StartsWith(id + "|", StringComparison.Ordinal) == true) _retryMessageKey = null;
        foreach (var key in _progressHistory.Keys.Where(k => k.StartsWith(id + "|", StringComparison.Ordinal)).ToArray())
            _progressHistory.Remove(key);
        _projectActivity.Remove(id);
        var selected = _selectedProject?.Id == id;
        if (selected)
        {
            ++_activityViewGeneration;
            _activityTimer?.Stop();
            _activityReadCancellation?.Cancel();
            _activityReaderCleanup = Task.WhenAll(_activityReaderCleanup,
                DisposeActivityReaderAsync(_activityReader, _activityReadCancellation));
            _activityReader = null;
            _activityReadCancellation = null;
            ++_projectSelectionGeneration;
            if (!retained)
            {
                ApplyProjectSelection(_projects.OrderByDescending(p => p.LastOpened).FirstOrDefault());
                SaveSettings();
            }
            ActivityReaderStatusTextBlock.Text = "";
            RebuildVisibleActivity();
        }
        RefreshProjectList();
        UpdateShellSummary();
        if (selected && _selectedProject != null)
            await OpenSelectedProjectActivityAsync(_selectedProject, _projectSelectionGeneration);
    }
}
