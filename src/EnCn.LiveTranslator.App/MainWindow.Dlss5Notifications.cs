using Microsoft.UI.Dispatching;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private Dlss5ToastWindow? _dlss5ToastWindow;
    private Action<Dlss5StartupSnapshot>? _runtimeDlss5StartupSubscription;
    private Action<Dlss5DisplaySnapshot>? _runtimeDlss5DisplaySubscription;
    private long _dlss5ToastLastSequence = -1;
    private long _dlss5DisplayLastSequence = -1;

    private void AttachDlss5Notifications(TranslationRuntime runtime, long generation)
    {
        _dlss5ToastLastSequence = -1;
        _dlss5DisplayLastSequence = -1;
        _runtimeDlss5StartupSubscription = snapshot =>
            RuntimeDlss5StartupChanged(runtime, generation, snapshot);
        runtime.Dlss5StartupChanged += _runtimeDlss5StartupSubscription;
        _runtimeDlss5DisplaySubscription = snapshot =>
            RuntimeDlss5DisplayChanged(runtime, generation, snapshot);
        runtime.Dlss5DisplayChanged += _runtimeDlss5DisplaySubscription;
        // StartAsync can finish a failed capability/helper attempt before this
        // window subscribes. Replay the state, with the same sequence gate.
        RuntimeDlss5StartupChanged(runtime, generation, runtime.Dlss5StartupSnapshot);
        RuntimeDlss5DisplayChanged(runtime, generation, runtime.Dlss5DisplaySnapshot);
        UpdateDlss5HotkeyFromRuntime();
    }

    private void RuntimeDlss5StartupChanged(TranslationRuntime runtime, long generation,
        Dlss5StartupSnapshot snapshot) => TryQueueUi(() =>
    {
        if (_windowClosed || _closingRequested || !ReferenceEquals(_runtime, runtime)
            || _lifecycleGeneration != generation || _uiState != RuntimeUiState.Running)
            return;

        // A newer failure/stop may already exist while an earlier callback is
        // queued on the dispatcher. Never show that stale success first.
        var latest = runtime.Dlss5StartupSnapshot;
        if (latest.Sequence > snapshot.Sequence) snapshot = latest;
        if (snapshot.Sequence <= _dlss5ToastLastSequence) return;
        _dlss5ToastLastSequence = snapshot.Sequence;
        UpdateDlss5HotkeyFromRuntime();
        if (snapshot.State is Dlss5StartupState.Disabled or Dlss5StartupState.Stopped)
        {
            _dlss5ToastWindow?.Hide();
            return;
        }
        if (snapshot.State is not (Dlss5StartupState.Succeeded or Dlss5StartupState.Failed)) return;
        runtime.RecordDlss5Notification($"startup state={snapshot.State} gameNotifications={snapshot.GameNotificationsAvailable}");
        if (snapshot.GameNotificationsAvailable)
        {
            // The final game draw owns this notice, including full-screen modes.
            // Success comes from verified presentation; failures require the
            // already prepared bridge to explicitly accept notification ownership.
            _dlss5ToastWindow?.Hide();
            return;
        }
        try
        {
            ShowDlss5Notification(snapshot.State == Dlss5StartupState.Succeeded,
                snapshot.FailureReason, runtime.TryGetDlss5GameWindowHandle());
        }
        catch (Exception error)
        {
            _dlss5ToastWindow?.Hide();
            runtime.RecordDlss5Notification("desktop_show_failed " + error.GetType().Name + ": " + error.Message);
            // A desktop notification must not interrupt translation or the game.
            RuntimeDebugMessage(runtime, generation,
                "DLSS5 屏幕提示未能显示：" + error.GetType().Name);
        }
    }, DispatcherQueuePriority.Normal);

    private void ShowDlss5Notification(bool success, string? reason, nint targetWindow)
    {
        _dlss5ToastWindow ??= new Dlss5ToastWindow();
        _dlss5ToastWindow.Diagnostic = message => _runtime?.RecordDlss5Notification(message);
        _dlss5ToastWindow.SetUiLanguage(_effectiveUiLanguage);
        _dlss5ToastWindow.Show(success,
            UiText(success ? "DLSS5成功启动" : "DLSS5启动失败："),
            success ? null : UiStrings.TranslateDlss5Error(string.IsNullOrWhiteSpace(reason)
                ? "渲染组件未能完成初始化。" : reason, _effectiveUiLanguage), targetWindow);
    }

    private void DetachDlss5Notifications(TranslationRuntime? runtime)
    {
        if (runtime is not null && _runtimeDlss5StartupSubscription is not null)
            runtime.Dlss5StartupChanged -= _runtimeDlss5StartupSubscription;
        if (runtime is not null && _runtimeDlss5DisplaySubscription is not null)
            runtime.Dlss5DisplayChanged -= _runtimeDlss5DisplaySubscription;
        _runtimeDlss5StartupSubscription = null;
        _runtimeDlss5DisplaySubscription = null;
        _dlss5ToastLastSequence = -1;
        _dlss5DisplayLastSequence = -1;
        UpdateDlss5HotkeyActivation(false, 0);
        _dlss5ToastWindow?.Hide();
    }

    private void UpdateDlss5HotkeyFromRuntime()
    {
        var runtime = _runtime;
        var enabled = !_windowClosed && !_closingRequested && _uiState == RuntimeUiState.Running
            && runtime is { IsDlss5DisplayControlAvailable: true };
        UpdateDlss5HotkeyActivation(enabled, enabled ? runtime!.TryGetDlss5GameWindowHandle() : 0);
    }

    private void ToggleDlss5DisplayRequested()
    {
        var runtime = _runtime;
        if (runtime is null || _windowClosed || _closingRequested || _uiState != RuntimeUiState.Running) return;
        // The request itself never claims the game has changed. The bridge's
        // draw acknowledgement below is the only source of pause/resume notices.
        runtime.ToggleDlss5Display();
    }

    private void RuntimeDlss5DisplayChanged(TranslationRuntime runtime, long generation,
        Dlss5DisplaySnapshot snapshot) => TryQueueUi(() =>
    {
        if (_windowClosed || _closingRequested || !ReferenceEquals(_runtime, runtime)
            || _lifecycleGeneration != generation || _uiState != RuntimeUiState.Running) return;
        var latest = runtime.Dlss5DisplaySnapshot;
        if (latest.Sequence > snapshot.Sequence) snapshot = latest;
        if (snapshot.Sequence <= _dlss5DisplayLastSequence) return;
        _dlss5DisplayLastSequence = snapshot.Sequence;
        UpdateDlss5HotkeyFromRuntime();
        RefreshDlss5Ui();
        if (snapshot.IsStopped) return;
        // A write can fail before revision 1, or while an earlier revision is
        // pending. Those failures still need a visible explanation.
        if (string.IsNullOrWhiteSpace(snapshot.FailureReason)
            && (snapshot.IsPending || snapshot.ControlRevision <= 0)) return;
        runtime.RecordDlss5Notification($"display revision={snapshot.ControlRevision} paused={snapshot.IsPaused} gameNotifications={snapshot.GameNotificationsAvailable}");
        if (string.IsNullOrWhiteSpace(snapshot.FailureReason) && snapshot.GameNotificationsAvailable)
        {
            _dlss5ToastWindow?.Hide();
            return;
        }
        try
        {
            _dlss5ToastWindow ??= new Dlss5ToastWindow();
            _dlss5ToastWindow.Diagnostic = runtime.RecordDlss5Notification;
            _dlss5ToastWindow.SetUiLanguage(_effectiveUiLanguage);
            if (!string.IsNullOrWhiteSpace(snapshot.FailureReason))
                _dlss5ToastWindow.Show(false, UiText("DLSS5切换失败："),
                    UiStrings.TranslateDlss5Error(snapshot.FailureReason, _effectiveUiLanguage),
                    runtime.TryGetDlss5GameWindowHandle());
            else
                _dlss5ToastWindow.ShowDisplayState(snapshot.IsPaused,
                    UiText(snapshot.IsPaused ? "DLSS5暂停中" : "DLSS5已恢复"), runtime.TryGetDlss5GameWindowHandle());
        }
        catch (Exception error)
        {
            _dlss5ToastWindow?.Hide();
            runtime.RecordDlss5Notification("desktop_show_failed " + error.GetType().Name + ": " + error.Message);
            RuntimeDebugMessage(runtime, generation, "DLSS5 屏幕提示未能显示：" + error.GetType().Name);
        }
    }, DispatcherQueuePriority.Normal);

    private void DisposeDlss5Notifications()
    {
        DetachDlss5Notifications(_runtime);
        _dlss5ToastWindow?.Dispose();
        _dlss5ToastWindow = null;
    }
}
