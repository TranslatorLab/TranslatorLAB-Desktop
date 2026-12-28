namespace TranslatorLab.App;

public partial class MainWindow
{
    // Do not make project list loading, validation or a UI selection wait on
    // game disks. Reconcile each result against the current project by ID.
    private async Task ReadProjectTitlesAsync(IEnumerable<GameProject> candidates)
    {
        if (_previewMode || _projectStoreBlocked || _closingRequested || _windowClosed) return;
        var pending = candidates.Where(GameProjectTitle.NeedsTitle).ToArray();
        if (pending.Length == 0) return;
        var changes = await Task.Run(() => pending.Select(project =>
            (project, title: GameProjectTitle.FromFiles(project.ExecutablePath))).ToArray());
        ApplyProjectTitles(changes);
    }

    private void ApplyProjectTitles(IEnumerable<(GameProject Project, string? Title)> results)
    {
        if (_previewMode || _projectStoreBlocked || _closingRequested || _windowClosed) return;
        bool changed = false;
        foreach (var (snapshot, title) in results)
        {
            if (title == null) continue;
            int index = _projects.FindIndex(p => p.Id == snapshot.Id);
            if (index < 0 || !GameProjectTitle.TryApply(_projects[index], snapshot, title, out var updated)) continue;
            _projects[index] = updated;
            if (_selectedProject?.Id == updated.Id) _selectedProject = updated;
            if (_runningProjectId == updated.Id) _runningProjectName = updated.Title;
            if (_queuedProject?.Id == updated.Id)
            {
                _queuedProject = updated;
                if (_allOfflineCancellation?.IsCancellationRequested == false)
                    UpdateQueuedProjectLabel(updated);
            }
            changed = true;
        }
        if (!changed) return;
        _projectsDirty = true;
        RefreshProjectList();
        UpdateShellSummary();
        TrySaveProjects();
    }

    private async Task ReadAttachedTitleAsync(TranslationRuntime runtime, long generation)
    {
        if (_previewMode || _projectStoreBlocked || !runtime.CanReadRpgTitle) return;
        var project = _projects.FirstOrDefault(p => p.Id == _runningProjectId);
        if (project == null || !GameProjectTitle.NeedsTitle(project)) return;

        bool Current() => !_closingRequested && !_windowClosed && _lifecycleGeneration == generation
            && ReferenceEquals(_runtime, runtime) && runtime.CanReadRpgTitle && _runningProjectId == project.Id
            && _projects.Any(p => p.Id == project.Id && p.DisplayName == project.DisplayName);

        // A launcher can briefly show a splash caption. Prefer the database
        // title and require two stable observations from the same bound process.
        if (await Task.Run(() => GameProjectTitle.FromFiles(project.ExecutablePath)) is { } staticTitle)
        {
            if (Current()) ApplyProjectTitles([(project, staticTitle)]);
            return;
        }
        (int ProcessId, string Title)? previous = null;
        foreach (int delay in new[] { 500, 750, 1000, 1500, 2000, 3000, 3000 })
        {
            await Task.Delay(delay);
            if (!Current()) return;
            var observed = await Task.Run(runtime.ReadAttachedRpgTitle);
            if (!Current()) return;
            if (observed is { } stable && previous == stable)
            {
                ApplyProjectTitles([(project, stable.Title)]);
                return;
            }
            previous = observed;
        }
    }
}
