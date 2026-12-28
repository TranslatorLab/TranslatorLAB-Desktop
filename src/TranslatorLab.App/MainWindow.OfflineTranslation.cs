using Microsoft.UI.Xaml;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private bool _startingOffline;
    private Task? _liveAttachmentTask;
    private CancellationTokenSource? _liveAttachmentCancellation;
    private SessionCommandPresentation? _offlinePreviewCommands;

    private SessionCommandPresentation SessionCommands() => _offlinePreviewCommands
        ?? SessionCommandPresentation.Create(_selectedProject is not null,
            _uiState == RuntimeUiState.Idle, _uiState == RuntimeUiState.Starting,
            _uiState is RuntimeUiState.Stopping or RuntimeUiState.Closing,
            _uiState == RuntimeUiState.Running && _runtime?.SessionMode == TranslationSessionMode.OfflineOnly,
            _runtime?.OfflineTranslationEnabled == true, _liveAttachmentTask is not null,
            _selectedProject?.Id == _runningProjectId, _startingOffline,
            _closingRequested || _windowClosed || _setupCancellation is not null);

    private async void LaunchClicked(object sender, RoutedEventArgs eventArgs)
    {
        if (_previewMode)
        {
            UpdateStatus(UiText("界面预览 · 开始按钮仅作展示，不启动游戏或调用翻译服务。"));
            return;
        }
        if (_selectedProject is { } game) await RequestProjectAsync(game,offline:false);
    }

    private async void OfflineTranslationClicked(object sender, RoutedEventArgs eventArgs)
    {
        if (!_previewMode && _selectedProject is { } game)
            await RequestProjectAsync(game,offline:true);
    }

    private sealed class LiveAttachmentUiProgress(MainWindow owner, TranslationRuntime runtime, long generation)
        : IProgress<string>
    {
        public void Report(string value) => owner.QueueRuntimeUiMessage(runtime, generation, value, debug: false);
    }

    private async Task AttachOfflineSessionToGameAsync()
    {
        TranslationRuntime runtime;
        CancellationTokenSource cancellation;
        Task task;
        long generation;
        await _runtimeGate.WaitAsync();
        try
        {
            if (_uiState != RuntimeUiState.Running || _runtime is not { } owned
                || owned.SessionMode != TranslationSessionMode.OfflineOnly
                || _selectedProject?.Id != _runningProjectId || _liveAttachmentTask is not null
                || _closingRequested || _windowClosed) return;
            runtime = owned;
            generation = _lifecycleGeneration;
            cancellation = new CancellationTokenSource();
            task = runtime.AttachLiveGameAsync(new LiveAttachmentUiProgress(this, runtime, generation), cancellation.Token,
                enableDlss5: _selectedProject?.EnableDlss5 == true);
            _liveAttachmentCancellation = cancellation;
            _liveAttachmentTask = task;
            UpdateStatus(UiText("正在启动游戏；离线会话与已有译文继续保留。"));
        }
        finally { _runtimeGate.Release(); }

        string? failure = null;
        try { await task; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { failure = UiText("游戏连接已取消；离线会话保留。"); }
        catch (Exception exception) { failure = UiText("游戏启动失败，离线会话保留：{0}", exception.Message); }
        await _runtimeGate.WaitAsync();
        try
        {
            // A stop/close owns cancellation and disposal after detaching these fields.
            if (!ReferenceEquals(_liveAttachmentTask, task) || !ReferenceEquals(_runtime, runtime)
                || _lifecycleGeneration != generation) return;
            _liveAttachmentTask = null;
            _liveAttachmentCancellation = null;
            cancellation.Dispose();
            if (failure == null) _ = ReadAttachedTitleAsync(runtime, generation);
            UpdateStatus(failure ?? UiText(runtime.SessionMode == TranslationSessionMode.OfflineOnly
                ? runtime.OfflineTranslationEnabled ? "游戏已退出，离线翻译继续进行。"
                    : "离线翻译已暂停；已有译文保留，可恢复或启动游戏。"
                : runtime.OfflineTranslationEnabled ? "游戏已连接；当前片段优先，随后接着当前位置续译。"
                    : "游戏已连接，继续实时翻译；全项目离线翻译保持暂停。"));
        }
        finally { _runtimeGate.Release(); }
    }
}
