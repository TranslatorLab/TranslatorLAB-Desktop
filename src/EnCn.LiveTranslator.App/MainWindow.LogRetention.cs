using Microsoft.UI.Xaml;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private DateTimeOffset _activityLogCutoffUtc = DateTimeOffset.MinValue;
    private long _activityLogGeneration;
    private bool _activityLogCleanupBusy;
    private long _completedLogCleanups;

    private void InitializeLogRetention()
    {
        // UI rows are bounded by MaximumActivityRows; disk writers rotate by
        // entry count. Inactivity must not discard latency evidence.
        _activityLogCutoffUtc = DateTimeOffset.MinValue;
    }

    private async Task ClearObservationLogsAsync()
    {
        if (!_activityReady || _windowClosed || _closingRequested || _activityLogCleanupBusy) return;
        _activityLogCleanupBusy = true;
        // This is a display epoch, independent of the running session generation.
        // Timestamp rejection also covers project switches and reader reopen/rotation.
        _activityLogCutoffUtc = DateTimeOffset.UtcNow;
        ++_activityLogGeneration;
        var viewGeneration = _activityViewGeneration;
        try
        {
            _activityPresentationTimer?.Stop();
            _activityReveals.Clear();
            _activityRateSamples.Clear();
            _activityRowsDirty = false;
            _activityViewportFollower?.Reset();
            _serviceViewportFollower?.Reset();
            _visibleActivity.Clear();
            _visibleServiceActivity.Clear();
            _projectActivity.Clear();
            _activityTruncated = false;
            _activitySkippedLines = 0;
            ClearDiagnosticLogs();
            UpdateActivityEmptyState();
            ServiceEmptyTextBlock.Visibility = Visibility.Visible;
            ActivityReaderStatusTextBlock.Text = UiText("日志每 300 条轮换 · 保留上一段记录");

            var reader = _activityReader;
            var token = _activityReadCancellation?.Token ?? CancellationToken.None;
            if (reader is not null) await reader.SkipToEndAsync(token);
            _completedLogCleanups++;
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Rows remain cleared even when a locked/unavailable file cannot be
            // repositioned. The normal reader retries; the timestamp fence holds.
            if (viewGeneration == _activityViewGeneration && !_windowClosed && !_closingRequested)
                ActivityReaderStatusTextBlock.Text = UiText("日志已清空，等待重新读取：") + exception.Message;
        }
        finally { _activityLogCleanupBusy = false; }
    }

    private void ClearDiagnosticLogs()
    {
        lock (_runtimeUiLock)
        {
            _pendingDebugMessages.Clear();
            _lastQueuedDebugText = null;
            // Preserve the latest status mailbox: it describes current work,
            // not historical logging, and must still reach the status display.
        }
        _debugLines.Clear();
        _statusHistoryLines.Clear();
        DebugTextBox.Text = string.Empty;
        StatusHistoryTextBox.Text = string.Empty;
        _diagnosticsDirty = false;
    }

    private void StopLogRetention()
    {
        ++_activityLogGeneration;
    }
}
