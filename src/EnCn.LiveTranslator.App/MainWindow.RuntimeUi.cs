using Microsoft.UI.Xaml;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private sealed record RuntimeUiMessage(TranslationRuntime? Source, long Generation, string Text, bool Starting = false);
    private sealed class StartupUiProgress(MainWindow owner, long generation) : IProgress<string>
    {
        public void Report(string value) => owner.QueueStartupStatus(generation, value);
    }
    private readonly object _runtimeUiLock = new();
    private readonly Queue<RuntimeUiMessage> _pendingDebugMessages = new();
    private RuntimeUiMessage? _pendingRuntimeStatus;
    private string? _lastQueuedDebugText;
    private DispatcherTimer? _runtimeUiTimer;
    private bool _diagnosticsDirty;
    private bool _lastNativeLanguagePaused;

    private void InitializeRuntimeUi()
    {
        // Producers only write this bounded mailbox. In particular, never queue
        // one dispatcher callback or re-layout a TextBox for each provider event.
        _runtimeUiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _runtimeUiTimer.Tick += RuntimeUiTick;
        _runtimeUiTimer.Start();
    }

    private void QueueRuntimeUiMessage(TranslationRuntime? source, long generation, string text, bool debug)
    {
        lock (_runtimeUiLock)
        {
            if (!ReferenceEquals(_runtime, source) || _lifecycleGeneration != generation
                || _uiState != RuntimeUiState.Running || _closingRequested || _windowClosed) return;
            // Diagnostic output is a short observation tail, not translation work.
            var message = new RuntimeUiMessage(source, generation, ActivityRow.Clip(text, 1_024));
            if (!debug) _pendingRuntimeStatus = message;
            else
            {
                if (string.Equals(_lastQueuedDebugText, message.Text, StringComparison.Ordinal)) return;
                _lastQueuedDebugText = message.Text;
                while (_pendingDebugMessages.Count >= 120) _pendingDebugMessages.Dequeue();
                _pendingDebugMessages.Enqueue(message with { Text = $"[{DateTime.Now:HH:mm:ss.fff}] {message.Text}" });
            }
        }
    }

    private void ClearPendingRuntimeUi()
    {
        lock (_runtimeUiLock)
        {
            _pendingRuntimeStatus = null;
            _pendingDebugMessages.Clear();
            _lastQueuedDebugText = null;
        }
    }

    private void QueueStartupStatus(long generation, string text)
    {
        lock (_runtimeUiLock)
        {
            if (_lifecycleGeneration != generation || _uiState != RuntimeUiState.Starting
                || _closingRequested || _windowClosed) return;
            _pendingRuntimeStatus = new(null, generation, ActivityRow.Clip(text, 1_024), Starting: true);
        }
    }

    private void RuntimeUiTick(object? sender, object args) => FlushRuntimeUi();

    private void FlushRuntimeUi()
    {
        if (_windowClosed || _closingRequested) return;
        RuntimeUiMessage? status;
        RuntimeUiMessage[] debug;
        lock (_runtimeUiLock)
        {
            status = _pendingRuntimeStatus;
            _pendingRuntimeStatus = null;
            debug = _pendingDebugMessages.ToArray();
            _pendingDebugMessages.Clear();
        }
        bool Current(RuntimeUiMessage message) => message.Generation == _lifecycleGeneration
            && (message.Starting ? _uiState == RuntimeUiState.Starting
                : ReferenceEquals(message.Source, _runtime) && _uiState == RuntimeUiState.Running);
        if (status is not null && Current(status))
        {
            // Provider details already have timeline rows. Avoid synthesizing
            // duplicate lifecycle rows and rebuilding every composer control.
            UpdateStatus(status.Text, refreshShell: false, appendActivity: false);
            UpdateCurrentWorkAndServices();
        }
        foreach (var message in debug)
        {
            if (!Current(message)) continue;
            _debugLines.Enqueue(message.Text);
            while (_debugLines.Count > TranslationTimeline.DefaultMaximumEntries) _debugLines.Dequeue();
            _diagnosticsDirty = true;
        }
        RefreshDiagnosticsIfVisible();
        var languagePaused = _uiState == RuntimeUiState.Running
            && _runtime?.SessionMode == TranslationSessionMode.LiveAttached && _runtime.NativeLanguagePaused;
        if (_lastNativeLanguagePaused != languagePaused)
        {
            _lastNativeLanguagePaused = languagePaused;
            UpdateShellSummary();
        }
        if (SettingsOverlay.Visibility == Visibility.Visible) RefreshDlss5Ui();
        else if (_uiState == RuntimeUiState.Running && _runtime is { IsDlss5DisplayControlAvailable: true })
            // Ren'Py can create or replace its HWND after StartAsync returns.
            // Bind it even while settings are closed and no enhanced frame has
            // yet been presented (a cold original frame may stay latched).
            UpdateDlss5HotkeyFromRuntime();
    }

    private void DiagnosticsExpanded(object sender, object args)
    {
        _diagnosticsDirty = true;
        RefreshDiagnosticsIfVisible();
    }

    private void RefreshDiagnosticsIfVisible()
    {
        if (!_componentsReady || !_diagnosticsDirty || DiagnosticsExpander.IsExpanded != true
            || SettingsOverlay.Visibility != Visibility.Visible) return;
        _diagnosticsDirty = false;
        // Keep the editable native text control small between the 30-second
        // log resets, including when diagnostics has been hidden for a long time.
        DebugTextBox.Text = DiagnosticTail(_debugLines, 12_000);
        StatusHistoryTextBox.Text = DiagnosticTail(_statusHistoryLines, 8_000);
        ScrollTextToEnd(DebugTextBox);
        ScrollTextToEnd(StatusHistoryTextBox);
    }

    private static string DiagnosticTail(IEnumerable<string> lines, int maximumCharacters)
    {
        var text = string.Join(Environment.NewLine, lines);
        if (text.Length <= maximumCharacters) return text;
        var prefix = "…" + Environment.NewLine;
        var start = text.Length - maximumCharacters + prefix.Length;
        if (char.IsLowSurrogate(text[start])) start++;
        return prefix + text[start..];
    }

    private void StopRuntimeUi()
    {
        _runtimeUiTimer?.Stop();
        if (_runtimeUiTimer is not null) _runtimeUiTimer.Tick -= RuntimeUiTick;
        ClearPendingRuntimeUi();
    }
}
