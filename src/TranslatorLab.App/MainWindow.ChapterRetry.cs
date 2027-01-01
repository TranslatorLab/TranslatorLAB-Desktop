using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private Task? _chapterRetryTask;
    private CancellationTokenSource? _chapterRetryCancellation;
    private TranslationRuntime? _retryRuntime;
    private string? _retryProjectId, _retryMessageKey;
    private string _retryMessage = "";

    private async void RetryChapterClicked(object sender, RoutedEventArgs args)
    {
        var project = _detailsProject;
        var details = _details;
        var key = _detailsKey;
        if (_previewMode || _windowClosed || _closingRequested || _removingProject || _exportingLanguagePack ||
            _chapterRetryTask != null || project == null || details == null || key == null) return;
        var chapter = ReferenceEquals(sender, RetryFromDetail) ? _chapter
            : sender is Button { DataContext: TranslationGroupItem item } ? item.Row.ChapterNumber : 0;
        if (chapter < 1 || !details.TryGetChapterIdentity(chapter, out var id) || !details.IsFailedChapter(id)) return;
        var runtime = _detailsRuntime;
        if (key != project.Id + "|" + details.SourceLanguage + "|" + details.TargetLanguage ||
            !_projects.Any(p => p.Id == project.Id && p.ExecutablePath == project.ExecutablePath) ||
            runtime == null && (_runningProjectId == project.Id || _queuedProject?.Id == project.Id) ||
            runtime != null && (!ReferenceEquals(runtime.TranslationDetails, details) ||
                runtime != _runtime && runtime != _queuedSession?.Runtime) ||
            _uiState is RuntimeUiState.Stopping or RuntimeUiState.Closing) return;

        using var cancel = new CancellationTokenSource();
        _chapterRetryCancellation = cancel;
        _retryProjectId = project.Id;
        _retryRuntime = runtime;
        _retryMessageKey = key;
        _retryMessage = UiText("正在重新翻译第 {0:N0} 章…", chapter);
        RefreshRemovalButtons();
        try
        {
            var task = _chapterRetryTask = RunSingleRetryAsync(project, key, runtime, details, id, cancel.Token);
            UpdateShellSummary();
            await task;
        }
        finally
        {
            _chapterRetryCancellation = null;
            _chapterRetryTask = null;
            _retryProjectId = null;
            _retryRuntime = null;
            _nextDetailRefresh = 0;
            if (!_closingRequested && !_windowClosed)
            {
                RefreshRemovalButtons();
                UpdateShellSummary();
            }
        }
    }

    private async Task RunSingleRetryAsync(GameProject project, string key, TranslationRuntime? current,
        TranslationGroupDetails previous, TranslationChapterIdentity identity, CancellationToken token)
    {
        try
        {
            var result = current != null
                ? await current.RetryFailedChapterAsync(previous, identity, token)
                : await RetryStoppedChapterAsync(project, key, previous, identity, token);
            _retryMessage = UiText(result switch
            {
                ChapterRetryResult.Completed => "第 {0:N0} 章已重新翻译并保存。",
                ChapterRetryResult.Failed => "第 {0:N0} 章仍有未译行，可再次重试。",
                ChapterRetryResult.Busy => "第 {0:N0} 章正在处理，请稍后再试。",
                _ => "第 {0:N0} 章的内容或状态已改变，请重新查看。"
            }, identity.Chapter);
        }
        catch (OperationCanceledException) { _retryMessage = UiText("已取消第 {0:N0} 章重译。",identity.Chapter); }
        catch (Exception) { _retryMessage = UiText("第 {0:N0} 章重译未完成，请检查模型与项目状态。", identity.Chapter); }
    }

    private async Task<ChapterRetryResult> RetryStoppedChapterAsync(GameProject project, string key,
        TranslationGroupDetails previous, TranslationChapterIdentity identity, CancellationToken token)
    {
        // A history retry owns a short offline writer lease. Do not start the
        // background producer or attach to a game. Honor only a connection
        // explicitly selected for this project and the current language pair.
        var settings = ReadSettings();
        settings.GameExecutable = project.ExecutablePath;
        settings.SourceLanguage = previous.SourceLanguage;
        settings.TargetLanguage = previous.TargetLanguage;
        settings.UseHyTranslation();
        if (!AllOfflineActive && _runtime == null && _uiState == RuntimeUiState.Idle &&
            project.Id == _selectedProject?.Id && previous.SourceLanguage == project.SourceLanguage &&
            previous.TargetLanguage == project.TargetLanguage)
            settings.SessionAdapter = OnlineFor(project)?.AdapterFor(project);
        if (_runtime is { CpuOnly: false } || _uiState != RuntimeUiState.Idle ||
            Volatile.Read(ref _queueAcceleratorOwners) > 0) settings.OfflineTranslationDevice = "cpu";
        bool reserve = settings.SessionAdapter == null && !string.Equals(settings.OfflineTranslationDevice,"cpu",StringComparison.OrdinalIgnoreCase);
        if (reserve) Interlocked.Increment(ref _queueAcceleratorOwners);
        try
        {
            await using var session = await Task.Run(() => TranslationRuntime.StartOfflineAsync(settings, null, token), token);
            var result = await session.RetryFailedChapterAsync(previous, identity, token);
            if (result is ChapterRetryResult.Completed or ChapterRetryResult.Failed)
            {
                _progressHistory.Remember(key, new(session.ProgressSnapshot, session.OfflineProgressSnapshot.Failure,
                    Groups: session.TranslationGroups, Details: session.TranslationDetails), _runtime == null ? null : _progressOwnerKey);
                var remaining = session.OfflineProgressSnapshot.RemainingLines;
                SetProjectIndicator(project.Id, remaining == 0 ? ProjectIndicatorState.Completed
                    : result == ChapterRetryResult.Failed ? ProjectIndicatorState.Failed : ProjectIndicatorState.Stopped);
            }
            return result;
        }
        finally
        {
            if (reserve) Interlocked.Decrement(ref _queueAcceleratorOwners);
        }
    }
}
