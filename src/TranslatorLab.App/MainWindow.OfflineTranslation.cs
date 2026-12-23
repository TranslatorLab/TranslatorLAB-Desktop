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
        if (AllOfflineActive) { UpdateStatus(UiText("请先停止全部离线翻译。")); return; }
        if (_runtime?.SessionMode == TranslationSessionMode.OfflineOnly)
            await AttachOfflineSessionToGameAsync();
        else await StartSessionAsync(offline: false);
    }

    private async void OfflineTranslationClicked(object sender, RoutedEventArgs eventArgs)
    {
        if (_previewMode)
        {
            UpdateStatus(UiText("界面预览 · 离线按钮仅作展示，不扫描游戏或加载模型。"));
            return;
        }
        if (AllOfflineActive) { UpdateStatus(UiText("请先停止全部离线翻译。")); return; }
        if (_startingOffline && _uiState == RuntimeUiState.Starting)
        {
            await StopRuntimeAsync(UiText("离线翻译启动已取消；已有译文保留。"));
            return;
        }
        var start = false;
        await _runtimeGate.WaitAsync();
        try
        {
            if (AllOfflineActive || _closingRequested || _windowClosed || _setupCancellation is not null
                || _liveAttachmentTask is not null || _uiState is RuntimeUiState.Starting
                    or RuntimeUiState.Stopping or RuntimeUiState.Closing) return;
            if (_runtime is { } runtime && _uiState == RuntimeUiState.Running)
            {
                if (_selectedProject?.Id != _runningProjectId) return;
                if(runtime.UsesApi){UpdateStatus("API · "+UiText("停止翻译")+" → "+UiText("离线翻译"));return;}
                // Pausing can synchronously cancel provider callbacks; keep that work off XAML's thread.
                var enabled = !runtime.OfflineTranslationEnabled;
                await Task.Run(() => runtime.SetOfflineTranslationEnabled(enabled));
                UpdateStatus(UiText(runtime.OfflineTranslationEnabled
                    ? runtime.SessionMode == TranslationSessionMode.LiveAttached
                        ? "离线续译已启用；当前片段优先，完成后接着当前位置后续。"
                        : "全项目离线翻译已启用；游戏当前文本优先，完成后继续后台任务。"
                    : runtime.SessionMode == TranslationSessionMode.OfflineOnly
                        ? "离线翻译已暂停；已有译文保留，可恢复或启动游戏。"
                        : "离线翻译已暂停；已有译文保留，游戏实时翻译继续。"));
            }
            else start = _uiState == RuntimeUiState.Idle;
        }
        catch (Exception exception) { UpdateStatus(UiText("离线翻译操作失败：{0}", exception.Message)); }
        finally { _runtimeGate.Release(); }
        if (start) await StartSessionAsync(offline: true);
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
            if (AllOfflineActive || _uiState != RuntimeUiState.Running || _runtime is not { } owned
                || owned.SessionMode != TranslationSessionMode.OfflineOnly
                || _selectedProject?.Id != _runningProjectId || _liveAttachmentTask is not null
                || _closingRequested || _windowClosed) return;
            runtime = owned;
            generation = _lifecycleGeneration;
            cancellation = new CancellationTokenSource();
            task = runtime.AttachLiveGameAsync(new LiveAttachmentUiProgress(this, runtime, generation), cancellation.Token);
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
            UpdateStatus(failure ?? UiText(runtime.SessionMode == TranslationSessionMode.OfflineOnly
                ? runtime.OfflineTranslationEnabled ? "游戏已退出，离线翻译继续进行。"
                    : "离线翻译已暂停；已有译文保留，可恢复或启动游戏。"
                : runtime.OfflineTranslationEnabled ? "游戏已连接；当前片段优先，随后接着当前位置续译。"
                    : "游戏已连接，继续实时翻译；全项目离线翻译保持暂停。"));
        }
        finally { _runtimeGate.Release(); }
    }
}
