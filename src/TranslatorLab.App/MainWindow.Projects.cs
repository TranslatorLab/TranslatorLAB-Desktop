using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private readonly List<GameProject> _projects = new();
    private GameProject? _selectedProject;
    private string? _runningProjectId;
    private string? _runningProjectName;
    private GameProjectStore? _gameProjectStore;
    private bool _projectsInitialized;
    private bool _projectStoreBlocked;
    private bool _projectsDirty;
    private bool _projectStoreStatusIsError;
    private bool _suppressProjectSelection;
    private bool _applyingProjectSelection;
    private long _projectSelectionGeneration;
    private bool _sidebarExpanded = true;
    private bool _sidebarLayoutInitialized;
    private bool _narrowWorkspace;
    private Control? _settingsReturnFocus;

    private void InitializeProjects()
    {
        if (_projectsInitialized)
        {
            return;
        }

        _projectsInitialized = true;
        WorkspaceArea.SizeChanged += WorkspaceAreaSizeChanged;
        RootGrid.KeyDown += WorkspaceKeyDown;
        SettingsOverlay.TabFocusNavigation = KeyboardNavigationMode.Cycle;
        Closed += (_, _) =>
        {
            _ = _projectLanguages.SelectAsync(null);
            WorkspaceArea.SizeChanged -= WorkspaceAreaSizeChanged;
            RootGrid.KeyDown -= WorkspaceKeyDown;
        };
        var previousPath = GamePathTextBox.Text.Trim();
        if (_previewMode)
        {
            // These projects are presentation data; do not construct or load a
            // project store and do not inspect the example executable paths.
            var now = DateTimeOffset.UtcNow;
            _projects.AddRange(new[]
            {
                new GameProject
                {
                    Id = "11111111111111111111111111111111",
                    ExecutablePath = @"C:\Preview\Aurora Tale\Aurora Tale.exe",
                    DisplayName = "Aurora Tale",
                    SourceLanguage = "en",
                    TargetLanguage = "zh-CN",
                    LastOpened = now,
                },
                new GameProject
                {
                    Id = "22222222222222222222222222222222",
                    ExecutablePath = @"C:\Preview\Moonlit Garden\Moonlit Garden.exe",
                    DisplayName = "Moonlit Garden",
                    SourceLanguage = "ja",
                    TargetLanguage = "zh-CN",
                    LastOpened = now.AddHours(-1),
                },
                new GameProject
                {
                    Id = "33333333333333333333333333333333",
                    ExecutablePath = @"C:\Preview\Northbound\Northbound.exe",
                    DisplayName = "Northbound",
                    SourceLanguage = "ru",
                    TargetLanguage = "zh-CN",
                    LastOpened = now.AddDays(-1),
                },
            });
        }
        else
        {
            _gameProjectStore = new GameProjectStore();
            var result = _gameProjectStore.Load();
            _projects.AddRange(result.Projects);
            if (result.Error is not null)
            {
                _projectStoreBlocked = true;
                ShowProjectStoreError(result.Error);
            }
            else if (_projects.Count == 0 && !File.Exists(_gameProjectStore.StorePath) && !string.IsNullOrWhiteSpace(previousPath))
            {
                try
                {
                    _gameProjectStore.GetOrAdd(
                        _projects, previousPath,
                        SelectedTag(SourceLanguageComboBox, "en"),
                        SelectedTag(TargetLanguageComboBox, "zh-CN"));
                    _projectsDirty = true;
                    TrySaveProjects();
                }
                catch (Exception exception) when (IsProjectStoreFailure(exception))
                {
                    ShowProjectStoreError("无法迁入原游戏路径：" + exception.Message);
                }
            }
        }

        if (_previewMode)
        {
            _projectEngines[_projects[0].Id] = ProjectEngine.RenPy;
            _projectEngines[_projects[1].Id] = ProjectEngine.RpgMaker;
            _projectEngines[_projects[2].Id] = ProjectEngine.Unity;
        }
        var initial = _projects.OrderByDescending(project => project.LastOpened).FirstOrDefault();
        ApplyProjectSelection(initial);
        RefreshProjectList();
        UpdateWorkspaceLayout();
        if (initial is not null)
        {
            if (!_previewMode)
            {
                _ = ReadProjectEnginesAsync(_projects);
                TryQueueUi(() => _ = ReadProjectTitlesAsync(_projects));
            }
            var projectId = initial.Id;
            var generation = _projectSelectionGeneration;
            // This runs after construction, when the activity reader and its
            // UI controls have finished their own initialization.
            TryQueueUi(async () =>
            {
                if (_selectedProject?.Id == projectId && generation == _projectSelectionGeneration)
                {
                    await OpenSelectedProjectActivityAsync(_selectedProject, generation);
                }
            });
        }
    }

    private void ProjectSearchChanged(object sender, TextChangedEventArgs eventArgs)
    {
        if (_projectsInitialized && !_windowClosed)
        {
            RefreshProjectList();
        }
    }

    private void RefreshProjectList()
    {
        if (!_projectsInitialized || _windowClosed)
        {
            return;
        }

        var currentIds = _projects.Select(project => project.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var removedId in _projectViewItems.Keys.Where(id => !currentIds.Contains(id)).ToArray())
        {
            _projectViewItems.Remove(removedId);
            _projectIndicators.Remove(removedId);
            _projectEngines.Remove(removedId);
        }

        var visible = ListFilter.Select(_projects, _projectEngines)
            .Select(GetProjectViewItem)
            .ToList();
        _suppressProjectSelection = true;
        try
        {
            if (!ReferenceEquals(ProjectList.ItemsSource, _visibleProjectItems))
            {
                ProjectList.ItemsSource = _visibleProjectItems;
            }
            for (var index = 0; index < visible.Count; index++)
            {
                if (index < _visibleProjectItems.Count && ReferenceEquals(_visibleProjectItems[index], visible[index]))
                {
                    continue;
                }
                var previousIndex = _visibleProjectItems.IndexOf(visible[index]);
                if (previousIndex >= 0) _visibleProjectItems.Move(previousIndex, index);
                else _visibleProjectItems.Insert(index, visible[index]);
            }
            while (_visibleProjectItems.Count > visible.Count)
            {
                _visibleProjectItems.RemoveAt(_visibleProjectItems.Count - 1);
            }
            ProjectList.SelectedItem = visible.FirstOrDefault(item => item.Project.Id == _selectedProject?.Id);
        }
        finally
        {
            _suppressProjectSelection = false;
        }
        SyncEngineFilter();
    }

    private async void ProjectSelectionChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (!_projectsInitialized || _suppressProjectSelection || _closingRequested || _windowClosed
            || ProjectList.SelectedItem is not GameProjectViewItem item)
        {
            return;
        }

        await SelectProjectAsync(item.Project);
    }

    private async Task SelectProjectAsync(GameProject project)
    {
        if (_closingRequested || _windowClosed)
        {
            return;
        }

        var index = _projects.FindIndex(candidate => candidate.Id == project.Id);
        if (index < 0)
        {
            return;
        }

        CommitSelectedProjectSettings();
        var selected = _projects[index] with { LastOpened = DateTimeOffset.UtcNow };
        _projects[index] = selected;
        _projectsDirty = true;
        ApplyProjectSelection(selected);
        var generation = ++_projectSelectionGeneration;
        RefreshProjectList();
        TrySaveProjects();
        _ = ReadProjectTitlesAsync([selected]);
        await OpenSelectedProjectActivityAsync(selected, generation);
    }

    private void ApplyProjectSelection(GameProject? project)
    {
        _applyingProjectSelection = true;
        try
        {
            var changedProject = _selectedProject?.Id != project?.Id;
            _selectedProject = project;
            if (changedProject && WorkspaceViews.SelectedItem == QueueGroupsTab)
                WorkspaceViews.SelectedItem = GroupsTab;
            if (!_previewMode) _dlss5Preference = project?.EnableDlss5 == true;
            RefreshDlss5Ui();
            GamePathTextBox.Text = project?.ExecutablePath ?? string.Empty;
            if (project is not null)
            {
                SelectProjectLanguage(SourceLanguageComboBox, project.SourceLanguage, "en");
                SelectProjectLanguage(TargetLanguageComboBox, project.TargetLanguage, "zh-CN");
                GameNameTextBlock.Text = project.Title;
            }

            DetectionTextBlock.Text = _previewMode
                ? "示例项目，仅用于界面展示；未检测、读取或启动游戏。"
                : project is null ? "尚未选择游戏项目。" : "尚未检测当前项目的游戏引擎。";
            _projectEngineLabel = null;
            GameEngineBadgeTextBlock.Text = UiText(_previewMode ? "示例项目" : "已有译文优先载入");
            CheckProjectLanguage();
            if (changedProject && !_previewMode && _uiState == RuntimeUiState.Idle)
            {
                StatusTextBlock.Text = project is null ? "先添加一个游戏项目。" : "确认语言后开始，已有译文会优先载入。";
            }
            UpdateShellSummary();
        }
        finally
        {
            _applyingProjectSelection = false;
        }
    }

    private void SelectProjectLanguage(ComboBox comboBox, string language, string fallback)
    {
        language = HyLanguageCatalog.Normalize(language, allowAuto: ReferenceEquals(comboBox, SourceLanguageComboBox)) ?? language;
        // Keep a valid persisted language code even when it is not one of the
        // initial UI shortcuts; switching projects must not rewrite it to a fallback.
        if (!comboBox.Items.OfType<ComboBoxItem>().Any(item => string.Equals(
                item.Tag as string, language, StringComparison.OrdinalIgnoreCase)))
        {
            comboBox.Items.Add(new ComboBoxItem { Tag = language, Content = language });
        }

        SelectByTag(comboBox, language, fallback);
    }

    private async Task OpenSelectedProjectActivityAsync(GameProject project, long generation)
    {
        if (_windowClosed || _closingRequested || _selectedProject?.Id != project.Id
            || generation != _projectSelectionGeneration)
        {
            return;
        }

        try
        {
            await OpenProjectActivityAsync(project);
        }
        catch (Exception exception)
        {
            if (!_windowClosed && !_closingRequested && _selectedProject?.Id == project.Id
                && generation == _projectSelectionGeneration)
            {
                ActivityReaderStatusTextBlock.Text = "无法打开此项目的运行记录：" + exception.Message;
                ToolTipService.SetToolTip(ActivityReaderStatusTextBlock, ActivityReaderStatusTextBlock.Text);
            }
        }
    }

    private async Task AddProjectFromPathAsync(string path, bool checkVersion = true)
    {
        if (_windowClosed || _closingRequested)
        {
            return;
        }

        if (_previewMode)
        {
            ShowProjectStoreError("预览模式只使用示例项目，不会读取或保存真实游戏路径。");
            return;
        }

        if (_projectStoreBlocked || _gameProjectStore is null)
        {
            ShowProjectStoreError("项目文件尚未成功载入，原文件保持不变。请修复后重新打开翻译器。");
            return;
        }

        try
        {
            if (checkVersion && !_projects.Any(p => p.ExecutablePath.Equals(path, StringComparison.OrdinalIgnoreCase)))
            {
                var known = _projects.OrderByDescending(p => p.LastOpened).Select(p => p.ExecutablePath).ToArray();
                var candidate = await Task.Run(() => FindVersionCandidate(path, known));
                if (_windowClosed || _closingRequested) return;
                if (candidate != null && !await ConfirmVersionAsync(path, candidate, true)) return;
            }
            var inherited = GameLibrary.Lookup(path)?.Parent;
            var defaults = inherited == null ? null : _projects.FirstOrDefault(
                p => p.ExecutablePath.Equals(inherited, StringComparison.OrdinalIgnoreCase));
            var previousProjectIds = _projects.Select(project => project.Id).ToHashSet(StringComparer.Ordinal);
            var project = _gameProjectStore.GetOrAdd(
                _projects, path,
                ProjectLanguageProbe.NewSource(defaults),
                defaults?.TargetLanguage ?? SelectedTag(TargetLanguageComboBox, "zh-CN"));
            _projectsDirty = true;
            _engineFilter = null;
            ProjectSearchTextBox.Text = string.Empty;
            _projectEngines.Remove(project.Id);
            _ = ReadProjectEnginesAsync([project]);
            await SelectProjectAsync(project);
            if (_windowClosed || _closingRequested || _selectedProject?.Id != project.Id)
            {
                return;
            }

            // Reveal the selected project even when the narrow layout hid the
            // sidebar or the picker was opened from the settings drawer.
            CloseSettingsOverlay();
            _sidebarExpanded = true;
            ApplySidebarVisibility();
            if (ProjectList.SelectedItem is GameProjectViewItem selected)
            {
                ProjectList.UpdateLayout();
                ProjectList.ScrollIntoView(selected);
                ProjectList.Focus(FocusState.Programmatic);
            }

            // Save failures retain the in-memory project and their visible
            // error. Do not imply it will survive a restart until persisted.
            if (!_projectsDirty && !_projectStoreStatusIsError)
            {
                ProjectStoreStatusTextBlock.Text = (previousProjectIds.Contains(project.Id)
                    ? "已切换到已有项目：" : "已添加并保存：") + _selectedProject.Title;
                ProjectStoreStatusTextBlock.Visibility = Visibility.Visible;
                ToolTipService.SetToolTip(ProjectStoreStatusTextBlock, ProjectStoreStatusTextBlock.Text);
            }
        }
        catch (Exception exception) when (IsProjectStoreFailure(exception))
        {
            ShowProjectStoreError("无法添加游戏项目：" + exception.Message);
        }
    }

    private bool CommitSelectedProjectSettings()
    {
        if (!_projectsInitialized || _applyingProjectSelection || _selectedProject is null)
        {
            return true;
        }

        var index = _projects.FindIndex(project => project.Id == _selectedProject.Id);
        if (index < 0)
        {
            return false;
        }

        var previous = _projects[index];
        var updated = previous with
        {
            SourceLanguage = SelectedTag(SourceLanguageComboBox, previous.SourceLanguage),
            TargetLanguage = SelectedTag(TargetLanguageComboBox, previous.TargetLanguage),
        };
        if (updated == previous)
        {
            return !_projectsDirty || TrySaveProjects();
        }

        _projects[index] = updated;
        _selectedProject = updated;
        _projectsDirty = true;
        RefreshProjectList();
        return TrySaveProjects();
    }

    private bool TrySaveProjects()
    {
        if (_previewMode)
        {
            _projectsDirty = false;
            return true;
        }

        if (_projectStoreBlocked || _gameProjectStore is null)
        {
            return false;
        }

        try
        {
            _gameProjectStore.Save(_projects);
            _projectsDirty = false;
            _projectStoreStatusIsError = false;
            ProjectStoreStatusTextBlock.Text = string.Empty;
            ProjectStoreStatusTextBlock.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(ProjectStoreStatusTextBlock, null);
            return true;
        }
        catch (Exception exception) when (IsProjectStoreFailure(exception))
        {
            ShowProjectStoreError("项目设置尚未保存：" + exception.Message);
            return false;
        }
    }

    private static bool IsProjectStoreFailure(Exception exception) => exception is IOException
        or UnauthorizedAccessException
        or System.Security.SecurityException
        or InvalidDataException
        or ArgumentException
        or InvalidOperationException;

    private void ShowProjectStoreError(string message)
    {
        _projectStoreStatusIsError = true;
        ProjectStoreStatusTextBlock.Text = message;
        ProjectStoreStatusTextBlock.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(ProjectStoreStatusTextBlock, message);
        // This status lives in the sidebar; reveal it even on a narrow window
        // rather than attributing a project-file error to the active runtime log.
        _sidebarExpanded = true;
        ApplySidebarVisibility();
    }

    private void WorkspaceSizeChanged(object sender, SizeChangedEventArgs eventArgs)
    {
        if (_componentsReady && !_windowClosed)
        {
            UpdateWorkspaceLayout();
        }
    }

    private void UpdateWorkspaceLayout()
    {
        var width = RootGrid.ActualWidth;
        if (width > 0)
        {
            var narrow = width < 1000;
            if (!_sidebarLayoutInitialized || narrow != _narrowWorkspace)
            {
                _sidebarExpanded = !narrow || _projectStoreStatusIsError;
                _narrowWorkspace = narrow;
                _sidebarLayoutInitialized = true;
            }
        }

        ApplySidebarVisibility();
    }

    private void ApplySidebarVisibility()
    {
        SidebarColumn.Width = new GridLength(_sidebarExpanded ? SidebarWidth : 0);
        SidebarPanel.Visibility = _sidebarExpanded ? Visibility.Visible : Visibility.Collapsed;
        ExpandSidebarButton.Visibility = _sidebarExpanded ? Visibility.Collapsed : Visibility.Visible;
        UpdateSettingsOverlayWidth();
    }

    private void WorkspaceAreaSizeChanged(object sender, SizeChangedEventArgs eventArgs) =>
        UpdateSettingsOverlayWidth();

    private void UpdateSettingsOverlayWidth()
    {
        SettingsOverlay.Width = Math.Min(440, Math.Max(0, WorkspaceArea.ActualWidth));
        UpdateServicePanelLayout();
    }

    private void SidebarToggleClicked(object sender, RoutedEventArgs eventArgs)
    {
        _sidebarExpanded = !_sidebarExpanded;
        ApplySidebarVisibility();
    }

    private void ProjectSettingsClicked(object sender, RoutedEventArgs eventArgs)
    {
        _settingsReturnFocus = sender as Control;
        OpenSettingsOverlay("项目设置");
        TryQueueUi(() =>
        {
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                ProjectSettingsSection.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
                if (!GamePathTextBox.Focus(FocusState.Programmatic))
                {
                    CloseSettingsButton.Focus(FocusState.Programmatic);
                }
            }
        });
    }

    private void ServiceSettingsClicked(object sender, RoutedEventArgs eventArgs)
    {
        _settingsReturnFocus = sender as Control;
        OpenSettingsOverlay("HY 翻译与设置");
        TryQueueUi(() =>
        {
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                OfflineDeviceComboBox.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
                if (!OfflineDeviceComboBox.Focus(FocusState.Programmatic))
                {
                    CloseSettingsButton.Focus(FocusState.Programmatic);
                }
            }
        });
    }

    private string _settingsPanelTitleSource = "HY 翻译与设置";

    private void OpenSettingsOverlay(string title)
    {
        CloseServiceActivity();
        _settingsPanelTitleSource = title;
        SettingsPanelTitle.Text = UiText(title);
        UpdateSettingsOverlayWidth();
        SettingsOverlay.Visibility = Visibility.Visible;
        RefreshModelChoices();
        InspectHyModel();



    }

    private void CloseSettingsClicked(object sender, RoutedEventArgs eventArgs) => CloseSettingsOverlay();

    private void WorkspaceKeyDown(object sender, KeyRoutedEventArgs eventArgs)
    {
        if (eventArgs.Key != Windows.System.VirtualKey.Escape) return;
        if (ServiceOverlay.Visibility == Visibility.Visible)
        {
            eventArgs.Handled = true;
            CloseServiceActivity();
        }
        else if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            eventArgs.Handled = true;
            CloseSettingsOverlay();
        }
    }

    private void CloseSettingsOverlay()
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
        var returnFocus = _settingsReturnFocus;
        _settingsReturnFocus = null;
        if (returnFocus is not null && !returnFocus.Focus(FocusState.Programmatic))
        {
            ActivitySearchTextBox.Focus(FocusState.Programmatic);
        }
    }

    private void AppearanceChanged(object sender, SelectionChangedEventArgs eventArgs)
    {
        if (!_componentsReady)
        {
            return;
        }

        RootGrid.RequestedTheme = SelectedTag(AppearanceComboBox, "dark") switch
        {
            "light" => ElementTheme.Light,
            "system" => ElementTheme.Default,
            _ => ElementTheme.Dark,
        };
        SettingsChanged(sender, eventArgs);
    }

    private void ShowPage(string page)
    {
        if (page is "services" or "settings")
        {
            OpenSettingsOverlay("HY 翻译与设置");
        }
        else
        {
            CloseSettingsOverlay();
        }
    }
}
