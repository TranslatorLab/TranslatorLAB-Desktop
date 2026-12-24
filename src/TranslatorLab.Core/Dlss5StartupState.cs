using System.Text.Json;

namespace TranslatorLab.App;

internal enum Dlss5StartupState
{
    Disabled,
    WaitingForPresentation,
    Succeeded,
    Failed,
    Stopped,
}

internal sealed record Dlss5StartupSnapshot(
    long Sequence, Dlss5StartupState State, string FailureReason, int? GameProcessId)
{
    internal bool GameNotificationsAvailable { get; init; }
}

internal enum Dlss5SessionSignalKind { Prepared, Presented, Failed }
internal sealed record Dlss5SessionSignal(Dlss5SessionSignalKind Kind, string ReasonCode = "",
    bool GameNotificationsAvailable = false);

/// <summary>Retains the newest result for subscribers attached after asynchronous game startup.</summary>
internal sealed class Dlss5StartupStateStore(bool enabled)
{
    private readonly object _gate = new();
    private long _attachmentGeneration;
    private Dlss5StartupSnapshot _snapshot = new(0,
        enabled ? Dlss5StartupState.WaitingForPresentation : Dlss5StartupState.Disabled, "", null);

    internal Dlss5StartupSnapshot Snapshot { get { lock (_gate) return _snapshot; } }
    internal event Action<Dlss5StartupSnapshot>? Changed;

    internal void PrepareForAttach() => PrepareForAttach(enabled);

    internal void PrepareForAttach(bool enableDlss5)
    {
        Dlss5StartupSnapshot changed;
        lock (_gate)
        {
            _attachmentGeneration++;
            var state = enableDlss5 ? Dlss5StartupState.WaitingForPresentation : Dlss5StartupState.Disabled;
            if (_snapshot.State == state && _snapshot.GameProcessId == null) return;
            changed = _snapshot = new(_snapshot.Sequence + 1, state, "", null);
        }
        Changed?.Invoke(changed);
    }

    internal void SetGameProcessId(int processId)
    {
        if (processId <= 0) return;
        lock (_gate)
        {
            if (_snapshot.State is not (Dlss5StartupState.Disabled or Dlss5StartupState.Stopped))
                _snapshot = _snapshot with { GameProcessId = processId };
        }
    }

    internal void Succeed(bool gameNotificationsAvailable = false) =>
        Transition(Dlss5StartupState.Succeeded, "", gameNotificationsAvailable);
    internal void Fail(string? reasonCode, bool gameNotificationsAvailable = false) =>
        Transition(Dlss5StartupState.Failed, Dlss5FailureReason.Describe(reasonCode), gameNotificationsAvailable);
    internal void Stop()
    {
        lock (_gate) _attachmentGeneration++;
        Transition(Dlss5StartupState.Stopped, "");
    }

    internal async Task FailAfterExitGraceAsync(string reasonCode, Task grace, Func<bool> gameEnded)
    {
        long generation;
        lock (_gate) generation = _attachmentGeneration;
        await grace.ConfigureAwait(false);
        // The predicate may acquire the runtime's process gate. Keep it outside
        // this store's gate, then check the attachment atomically at transition.
        if (!gameEnded()) Transition(Dlss5StartupState.Failed, Dlss5FailureReason.Describe(reasonCode),
            expectedAttachmentGeneration: generation);
    }

    private void Transition(Dlss5StartupState next, string reason, bool gameNotificationsAvailable = false,
        long? expectedAttachmentGeneration = null)
    {
        Dlss5StartupSnapshot changed;
        lock (_gate)
        {
            if (expectedAttachmentGeneration is { } expected && expected != _attachmentGeneration) return;
            var current = _snapshot.State;
            if (current is Dlss5StartupState.Disabled or Dlss5StartupState.Stopped || current == next) return;
            if (next == Dlss5StartupState.Succeeded && current != Dlss5StartupState.WaitingForPresentation) return;
            changed = _snapshot = _snapshot with { Sequence = _snapshot.Sequence + 1, State = next,
                FailureReason = reason, GameNotificationsAvailable = gameNotificationsAvailable };
        }
        // A consumer can subscribe, then read Snapshot, and ignore sequence numbers
        // already seen. This also makes queued UI callbacks safe when Stop wins a race.
        Changed?.Invoke(changed);
    }
}

/// <summary>Only actual, verified game presentation completes startup; helper/probe readiness does not.</summary>
internal sealed class Dlss5SessionEvidence
{
    private bool _processed;
    private bool _presented;
    private bool _failed;

    internal Dlss5SessionSignal? Observe(JsonElement root)
    {
        if (_failed || !Dlss5GameSession.IsProtocolEvent(root)) return null;
        if (Dlss5RuntimeSupport.StringEquals(root, "event", "failed"))
            return Fail(root.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                ? reason.GetString() : null,
                root.TryGetProperty("gameNotifications", out var failureNotification) && failureNotification.ValueKind == JsonValueKind.True);
        if (!_processed && Dlss5GameSession.IsVerifiedFrameEvent(root, "frame"))
        {
            _processed = true;
            return new(Dlss5SessionSignalKind.Prepared);
        }
        if (_processed && !_presented && Dlss5GameSession.IsVerifiedFrameEvent(root, "presented"))
        {
            _presented = true;
            return new(Dlss5SessionSignalKind.Presented, GameNotificationsAvailable:
                root.TryGetProperty("gameNotifications", out var notification) && notification.ValueKind == JsonValueKind.True);
        }
        return null;
    }

    internal Dlss5SessionSignal? Fail(string? reasonCode, bool gameNotificationsAvailable = false)
    {
        if (_failed) return null;
        _failed = true;
        return new(Dlss5SessionSignalKind.Failed, Dlss5FailureReason.NormalizeCode(reasonCode), gameNotificationsAvailable);
    }
}

internal sealed class Dlss5StartupException(string reasonCode)
    : InvalidOperationException(Dlss5FailureReason.Describe(reasonCode))
{
    internal string ReasonCode { get; } = Dlss5FailureReason.NormalizeCode(reasonCode);
}

/// <summary>Only known reason codes reach a toast. External messages can contain paths or credentials.</summary>
internal static class Dlss5FailureReason
{
    internal static string NormalizeCode(string? code) => code switch
    {
        "engine_unsupported" or "renpy_version_unsupported" or "renpy_api_unsupported" or "existing_game" or "platform_unsupported" or "runtime_missing"
        or "python_dependency_missing" or "nvidia_unavailable" or "gpu_unsupported"
        or "runtime_busy" or "session_directory_in_use" or "invalid_session_directory" or "invalid_session"
        or "runtime_module_conflict" or "runtime_initialization_failed" or "probe_start_failed"
        or "probe_invalid" or "probe_unverified" or "timeout" or "startup_timeout" or "helper_start_failed"
        or "bridge_timeout" or "bridge_disconnected" or "renderer_unsupported" or "helper_exited"
        or "nr_processing_failed" or "video_processing_failed" or "nr_unverified" or "output_invalid" or "cleanup_failed" or "runtime_io_failed"
        or "frame_protocol_invalid" or "frame_dimensions" or "frame_source_mismatch"
        or "frame_budget" or "memory_pressure" or "frame_timeout"
        or "frame_capture_failed" or "frame_upload_failed" or "frame_size_unsupported"
        or "frame_identity_mismatch" or "frame_protocol_failed" or "frame_wait_interrupted"
        or "result_write_failed" or "render_failed" => code,
        _ => "render_failed",
    };

    internal static string Describe(string? code) => NormalizeCode(code) switch
    {
        "engine_unsupported" => "当前游戏引擎暂不支持。",
        "renpy_version_unsupported" => "当前 Ren’Py 版本暂不支持画面增强，需要 Ren’Py 7.3 或更高的 7/8 版本。",
        "renpy_api_unsupported" => "当前游戏的 Ren’Py 渲染接口无法接入，继续使用原始画面。",
        "existing_game" => "请从翻译器重新启动游戏后再启用。",
        "platform_unsupported" => "需要 Windows 64 位运行环境。",
        "runtime_missing" or "python_dependency_missing" => "DLSS5 运行组件缺失或不完整。",
        "nvidia_unavailable" => "NVIDIA 显卡或驱动不可用。",
        "gpu_unsupported" => "未找到兼容的 RTX 显卡。",
        "runtime_busy" or "session_directory_in_use" => "DLSS5 运行组件正被占用。",
        "invalid_session_directory" or "invalid_session" or "runtime_module_conflict" => "DLSS5 会话配置无效。",
        "runtime_initialization_failed" => "DLSS5 渲染组件初始化失败。",
        "probe_start_failed" or "helper_start_failed" => "无法启动 DLSS5 渲染进程。",
        "probe_invalid" => "DLSS5 检测程序未返回有效结果。",
        "probe_unverified" or "nr_unverified" => "DLSS5 实际试渲染未通过。",
        "timeout" => "DLSS5 实际试渲染超时。",
        "startup_timeout" => "DLSS5 渲染组件启动超时。",
        "bridge_timeout" => "游戏画面桥连接超时。",
        "bridge_disconnected" => "游戏画面桥连接已中断。",
        "renderer_unsupported" => "当前游戏渲染器暂不支持。",
        "helper_exited" => "DLSS5 渲染进程意外退出。",
        "nr_processing_failed" => "DLSS5 画面处理失败。",
        "video_processing_failed" => "视频增强中断，已恢复原始播放；请查看诊断日志。",
        "runtime_io_failed" => "DLSS5 运行文件读写失败，请查看诊断日志。",
        "output_invalid" => "DLSS5 返回的画面格式无效。",
        "frame_protocol_invalid" or "frame_source_mismatch" or "frame_identity_mismatch" or "frame_protocol_failed" => "游戏画面数据校验失败，DLSS5 已停止。",
        "frame_dimensions" or "frame_size_unsupported" => "当前游戏画面尺寸超出 DLSS5 支持范围。",
        "frame_capture_failed" => "无法读取游戏合成画面，DLSS5 已停止。",
        "frame_upload_failed" => "无法将增强画面交回游戏，DLSS5 已停止。",
        "frame_wait_interrupted" => "DLSS5 画面处理意外中断。",
        "frame_budget" => "DLSS5 画面缓冲空间不足。",
        "memory_pressure" => "系统可用内存不足，DLSS5 已停止。",
        "frame_timeout" => "DLSS5 处理当前画面超时。",
        "cleanup_failed" => "DLSS5 检测进程未正常退出。",
        "result_write_failed" => "无法保存 DLSS5 检测结果。",
        _ => "DLSS5 渲染组件发生错误。",
    };

    internal static string FromException(Exception error) => error switch
    {
        Dlss5StartupException startup => startup.ReasonCode,
        TimeoutException => "startup_timeout",
        FileNotFoundException or DirectoryNotFoundException => "runtime_missing",
        System.ComponentModel.Win32Exception => "helper_start_failed",
        UnauthorizedAccessException => "invalid_session_directory",
        _ => "render_failed",
    };
}
