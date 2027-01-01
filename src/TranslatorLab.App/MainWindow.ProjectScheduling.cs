namespace TranslatorLab.App;

public partial class MainWindow
{
    private bool _pausePending;

    private TranslatorLab.Adapters.ProjectConnection? RequestedService(GameProject project) =>
        !AllOfflineActive ? OnlineFor(project) : _queueOnline?.Matches(project) == true ? _queueOnline : null;

    private bool CanRequestMenuAction(GameProject project, bool offline) =>
        CanRequestProject(project, offline) && (!offline || _queuedProject?.Id != project.Id);

    private bool CanRequestProject(GameProject project,bool offline)
    {
        if (!_ready || _previewMode || _closingRequested || _windowClosed || _removingProject
            || _projectStoreBlocked || _setupCancellation != null || _liveAttachmentTask != null
            || _allOfflineCancellation?.IsCancellationRequested == true
            || _uiState is RuntimeUiState.Stopping or RuntimeUiState.Closing
            || _exportingLanguagePack && _languagePackExportProjectId == project.Id
            || !_projects.Any(p=>p.Id == project.Id)) return false;
        if (_chapterRetryTask != null && _retryRuntime == null) return false;
        if (WebGameFiles.IsPage(project.ExecutablePath) &&
            (_uiState != RuntimeUiState.Idle || (!offline && AllOfflineActive))) return false;
        if (AllOfflineActive && _queueOnline != null && !_queueOnline.Matches(project)) return false;
        if (AllOfflineActive && !offline && OnlineFor(project) != null && _queueOnline == null) return false;
        if (offline && AllOfflineActive && _filteredQueue && !_queueIds.Contains(project.Id)) return false;
        if ((offline && _pausePending) || (_retryRuntime == null && project.Id == _retryProjectId)) return false;
        if (!offline) return _uiState == RuntimeUiState.Idle ||
            _uiState == RuntimeUiState.Running && _runtime?.SessionMode == TranslationSessionMode.OfflineOnly
            && _runningProjectId == project.Id;
        return (_uiState != RuntimeUiState.Starting || AllOfflineActive)
            && (_runningProjectId != project.Id || _runtime?.UsesApi != true ||
                _runtime.UsesAdapter(RequestedService(project)?.AdapterFor(project)));
    }

    private async Task RequestProjectAsync(GameProject project, bool offline)
    {
        if (!CanRequestProject(project,offline)) return;
        try
        {
            if (offline)
            {
                if (!CommitSelectedProjectSettings()) return;
                var selected = _projects.FirstOrDefault(p => p.Id == project.Id);
                if (selected == null) return;
                if (AllOfflineActive)
                {
                    if (_queuedProject?.Id == selected.Id)
                    {
                        if (_webLease is { } webLease)
                        {
                            _manuallyPaused = !_manuallyPaused;
                            webLease.SetPaused(_manuallyPaused);
                            AllOfflineSummary.Text = QueueStatus;
                            SetProjectIndicator(selected.Id, _manuallyPaused ? ProjectIndicatorState.Paused : ProjectIndicatorState.Translating);
                            SyncCommandBarSettings();
                            return;
                        }
                        if (_queuedSession is not { } current) return;
                        _pausePending = true;
                        bool pause = !_manuallyPaused;
                        if (pause) _manuallyPaused = true;
                        try
                        {
                            await Task.Run(() => current.Runtime.SetQueuedTranslationEnabled(!pause));
                            if (_queuedSession != current || current.OwnerStopping
                                || _allOfflineCancellation?.IsCancellationRequested != false) return;
                            _manuallyPaused = pause;
                        }
                        catch { if (_queuedSession == current && !current.OwnerStopping) _manuallyPaused = !pause; throw; }
                        finally { _pausePending = false; SyncCommandBarSettings(); }
                        _queueReport?.Progress(current.Progress, pause);
                        AllOfflineSummary.Text = QueueStatus;
                        // A shared live session retains its own activity indicator.
                        if (_runningProjectId != selected.Id)
                            SetProjectIndicator(selected.Id, pause ? ProjectIndicatorState.Paused : ProjectIndicatorState.Translating);
                        UpdateShellSummary();
                    }
                    else if (_offlineQueue?.Prioritize(selected) == true)
                    {
                        // A paused head yields to explicitly prioritized work.
                        _manuallyPaused = false;
                        _queueIds.Add(selected.Id);
                        if (_queueReport != null) _queueReport.Total = _queueIds.Count;
                        SetProjectIndicator(selected.Id,ProjectIndicatorState.Waiting);
                        AllOfflineSummary.Text = _allOfflineLabel + " → " + selected.Title;
                    }
                    return;
                }
                await StartQueueAsync([selected],manual:true);
                return;
            }

            var requested = RequestedService(project);
            if (_selectedProject?.Id != project.Id) await SelectProjectAsync(project);
            // The queue owns the writer while a project opens or flushes. Wait
            // for its handoff, never race it with a second launch/open.
            while ((_preparingHy || _queuedProject?.Id == project.Id && _queuedSession == null) &&
                   CanRequestProject(project,false) && _selectedProject?.Id == project.Id)
                await Task.Delay(100);
            if (!CanRequestProject(project,false) || _selectedProject?.Id != project.Id ||
                !ReferenceEquals(requested, RequestedService(project))) return;
            if (WebGameFiles.IsPage(project.ExecutablePath))
            {
                if (_selectedProject != null && CommitSelectedProjectSettings())
                    await LaunchWebGameAsync(_selectedProject, requested);
                return;
            }
            if (_queuedProject?.Id == project.Id && _queuedSession is { } currentSession && _runtime == null)
            {
                if (_runtimeGate.CurrentCount == 0 || _uiState != RuntimeUiState.Idle) return;
                currentSession.Foreground = true;
                _runningProjectId = project.Id;
                _runningProjectName = _selectedProject.Title;
                _runningLanguageSummary = project.SourceLanguage + " → " + project.TargetLanguage;
                ResetTranslationProgress();
                BindForegroundRuntime(currentSession.Runtime,++_lifecycleGeneration);
                SetRunningState(true, QueueStatus);
            }
            if (_runtime?.SessionMode == TranslationSessionMode.OfflineOnly)
            {
                await AttachOfflineSessionToGameAsync();
                if (_runtime is { } returned && returned.SessionMode == TranslationSessionMode.OfflineOnly
                    && _liveAttachmentTask == null && _uiState == RuntimeUiState.Running)
                {
                    if (_queuedSession?.Runtime == returned) ReturnForegroundToQueue(returned);
                    else await StopRuntimeAsync("游戏已退出，翻译会话已结束。");
                }
            }
            else await StartSessionAsync(offline:false, adapter:requested?.AdapterFor(project));
        }
        catch (Exception ex)
        {
            if (!_closingRequested && !_windowClosed) UpdateStatus(UiText("游戏项目操作失败：{0}",ex.Message));
        }
    }

    private void ReturnForegroundToQueue(TranslationRuntime runtime)
    {
        if (_queuedSession?.Runtime != runtime || _runtime != runtime || _closingRequested
            || _uiState != RuntimeUiState.Running || _liveAttachmentTask != null) return;
        _queuedSession.Foreground = false;
        if (_runtimeStatusSubscription != null) runtime.StatusChanged -= _runtimeStatusSubscription;
        if (_runtimeDebugSubscription != null) runtime.DebugMessage -= _runtimeDebugSubscription;
        if (_runtimeExitSubscription != null) runtime.GameExited -= _runtimeExitSubscription;
        _runtimeStatusSubscription = null;
        _runtimeDebugSubscription = null;
        _runtimeExitSubscription = null;
        DetachChapterOverlay();
        DetachDlss5Notifications(runtime);
        UpdateDlss5HotkeyActivation(false,0);
        _runtime = null;
        _lifecycleGeneration++;
        ClearPendingRuntimeUi();
        ClearRunningProject();
        _uiState = RuntimeUiState.Idle;
        if (_queuedProject is { } project)
            SetProjectIndicator(project.Id, _manuallyPaused ? ProjectIndicatorState.Paused : ProjectIndicatorState.Translating);
        SetRunningState(false,QueueStatus);
        UpdateShellSummary();
    }
}
