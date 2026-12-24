using System.Text.Json;

namespace TranslatorLab.App;

internal sealed record Dlss5DisplaySnapshot(long Sequence, long ControlRevision, bool IsPaused,
    bool IsPending, string FailureReason)
{
    internal bool IsStopped { get; init; }
    internal bool GameNotificationsAvailable { get; init; }
}

internal sealed record Dlss5DisplayAcknowledgement(long ControlRevision, bool DisplayPaused, bool Applied,
    string Scope, string ReasonCode)
{
    internal bool GameNotificationsAvailable { get; init; }
    internal static bool TryParse(JsonElement root, out Dlss5DisplayAcknowledgement acknowledgement)
    {
        acknowledgement = null!;
        if (!Dlss5GameSession.IsProtocolEvent(root)
            || !Dlss5RuntimeSupport.StringEquals(root, "event", "display_state")
            || !root.TryGetProperty("controlRevision", out var revision) || revision.ValueKind != JsonValueKind.Number
            || !revision.TryGetInt64(out var value) || value <= 0
            || !root.TryGetProperty("displayPaused", out var paused) || paused.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !root.TryGetProperty("applied", out var applied) || applied.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !root.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.String
            || scope.GetString() is not ("image" or "video" or "mixed" or "empty" or "frame")) return false;
        var reason = root.TryGetProperty("reason", out var code) && code.ValueKind == JsonValueKind.String
            ? code.GetString() : null;
        acknowledgement = new(value, paused.GetBoolean(), applied.GetBoolean(), scope.GetString()!,
            applied.GetBoolean() ? "" : Dlss5DisplayFailureReason.NormalizeCode(reason))
        {
            GameNotificationsAvailable = root.TryGetProperty("gameNotifications", out var notification)
                && notification.ValueKind == JsonValueKind.True,
        };
        return true;
    }
}

/// <summary>A command is only requested until the same revision is acknowledged by the game's draw path.</summary>
internal sealed class Dlss5DisplayStateStore(bool enabled)
{
    private readonly object _gate = new();
    private Dlss5DisplaySnapshot _snapshot = new(0, 0, false, false, "") { IsStopped = !enabled };
    private bool _desiredPaused;
    private bool _unconfirmedDesired;
    private long _lastControlRevision;
    private long _acknowledgedRevision;
    private Timer? _acknowledgementDeadline;

    internal Dlss5DisplaySnapshot Snapshot { get { lock (_gate) return _snapshot; } }
    internal event Action<Dlss5DisplaySnapshot>? Changed;

    internal void PrepareForAttach() => PrepareForAttach(enabled);

    internal void PrepareForAttach(bool enableDlss5)
    {
        Dlss5DisplaySnapshot changed;
        lock (_gate)
        {
            if (_snapshot.IsStopped == !enableDlss5 && _snapshot.ControlRevision == 0
                && _snapshot.FailureReason.Length == 0) return;
            _acknowledgementDeadline?.Dispose();
            _acknowledgementDeadline = null;
            _desiredPaused = false;
            _unconfirmedDesired = false;
            // Revision zero keeps the UI silent until a command is acknowledged.
            // Never reuse a wire revision from a previous renderer or timer.
            _acknowledgedRevision = _lastControlRevision;
            changed = _snapshot = new(_snapshot.Sequence + 1, 0, false, false, "") { IsStopped = !enableDlss5 };
        }
        Changed?.Invoke(changed);
    }

    internal bool Toggle(Func<bool, long, bool> publish)
    {
        Dlss5DisplaySnapshot changed;
        bool sent;
        lock (_gate)
        {
            if (_snapshot.IsStopped) return false;
            // A timeout means the game's state is unknown. Further presses still
            // invert the last requested target until a definitive acknowledgement.
            var requested = _unconfirmedDesired ? !_desiredPaused : !_snapshot.IsPaused;
            var revision = _lastControlRevision + 1;
            try { sent = publish(requested, revision); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { sent = false; }
            if (sent)
            {
                _lastControlRevision = revision;
                _desiredPaused = requested;
                _unconfirmedDesired = true;
                changed = _snapshot = _snapshot with { Sequence = _snapshot.Sequence + 1,
                    ControlRevision = revision, IsPending = true, FailureReason = "", GameNotificationsAvailable = false };
                _acknowledgementDeadline?.Dispose();
                _acknowledgementDeadline = new Timer(_ => ExpirePending(revision), null,
                    TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);
            }
            else
            {
                changed = _snapshot = _snapshot with { Sequence = _snapshot.Sequence + 1,
                    FailureReason = Dlss5DisplayFailureReason.Describe("control_write_failed") };
            }
        }
        Changed?.Invoke(changed);
        return sent;
    }

    internal void Acknowledge(Dlss5DisplayAcknowledgement acknowledgement)
    {
        Dlss5DisplaySnapshot changed;
        lock (_gate)
        {
            if (_snapshot.IsStopped || acknowledgement.ControlRevision != _snapshot.ControlRevision
                || acknowledgement.ControlRevision <= _acknowledgedRevision
                || acknowledgement.DisplayPaused != _desiredPaused) return;
            if (!acknowledgement.Applied && acknowledgement.ReasonCode == "pending") return;
            _acknowledgedRevision = acknowledgement.ControlRevision;
            _unconfirmedDesired = false;
            _acknowledgementDeadline?.Dispose();
            _acknowledgementDeadline = null;
            changed = _snapshot = _snapshot with { Sequence = _snapshot.Sequence + 1, IsPending = false,
                IsPaused = acknowledgement.Applied ? acknowledgement.DisplayPaused : _snapshot.IsPaused,
                GameNotificationsAvailable = acknowledgement.Applied && acknowledgement.GameNotificationsAvailable,
                FailureReason = acknowledgement.Applied ? "" : Dlss5DisplayFailureReason.Describe(acknowledgement.ReasonCode) };
        }
        Changed?.Invoke(changed);
    }

    internal void ExpirePending(long controlRevision)
    {
        Dlss5DisplaySnapshot changed;
        lock (_gate)
        {
            if (_snapshot.IsStopped || !_snapshot.IsPending || controlRevision != _snapshot.ControlRevision) return;
            _acknowledgementDeadline?.Dispose();
            _acknowledgementDeadline = null;
            // Do not consume this revision: a late matching ACK can still tell
            // us what actually reached the game. A newer request supersedes it.
            changed = _snapshot = _snapshot with { Sequence = _snapshot.Sequence + 1,
                IsPending = false, FailureReason = Dlss5DisplayFailureReason.Describe("control_timeout") };
        }
        Changed?.Invoke(changed);
    }

    internal void Stop()
    {
        Dlss5DisplaySnapshot changed;
        lock (_gate)
        {
            if (_snapshot.IsStopped) return;
            _acknowledgementDeadline?.Dispose();
            _acknowledgementDeadline = null;
            changed = _snapshot = _snapshot with { Sequence = _snapshot.Sequence + 1,
                IsPending = false, FailureReason = "", IsStopped = true };
        }
        Changed?.Invoke(changed);
    }
}

internal static class Dlss5DisplayFailureReason
{
    internal static string NormalizeCode(string? code) => code switch
    {
        "pending" or "video_seek_unsupported" or "video_seek_failed" or "display_unsupported" or "display_switch_failed"
        or "control_write_failed" or "control_timeout" => code,
        _ => "display_switch_failed",
    };

    internal static string Describe(string? code) => NormalizeCode(code) switch
    {
        "video_seek_unsupported" => "当前视频暂不支持在播放中切换。",
        "video_seek_failed" => "当前视频未能完成画面切换。",
        "display_unsupported" => "当前画面暂不支持即时切换。",
        "control_write_failed" => "无法发送 DLSS5 画面切换请求。",
        "control_timeout" => "未收到游戏画面切换确认，请重试。",
        _ => "DLSS5 画面切换失败。",
    };
}
