using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading.Channels;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

internal sealed record Dlss5LaunchConfiguration(int Port, string Token, string BridgeDirectory, string PlanPath = "");

/// <summary>Bounded, asynchronous stdout metadata journal. Pixels/credentials never enter it.</summary>
internal sealed class Dlss5SessionJournal : IAsyncDisposable
{
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal) {
        "protocolVersion", "event", "mode", "sequence", "lastSequence", "requestId", "generation", "controlRevision",
        "width", "height", "processedFrames", "feature18Verified", "processMs", "reservedBytes", "peakReservedBytes",
        "reason", "message", "stage", "exceptionType", "exitCode", "renderer", "displayPaused", "applied", "scope",
        "enhancedVisible", "sourceAgeMs", "roundtripMs", "port", "canvasWidth", "canvasHeight", "sourceHash",
        "transport", "sourceToken", "workerPid", "fenceValue", "verifiedFenceValue", "displayRevision", "gameNotifications"
    };
    private readonly string _path;
    private readonly string _secret;
    private readonly long _maximumBytes;
    private readonly Channel<string> _records = Channel.CreateBounded<string>(new BoundedChannelOptions(256) {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false,
        AllowSynchronousContinuations = false
    });
    private readonly Task _writer;
    private int _writeFailures;
    internal int WriteFailures => Volatile.Read(ref _writeFailures);

    internal Dlss5SessionJournal(string directory, string secret, long maximumBytes = 1_048_576)
    {
        _path = Path.Combine(directory, "logs", "host-events.jsonl");
        _secret = secret;
        _maximumBytes = Math.Clamp(maximumBytes, 4096, 1_048_576);
        _writer = Task.Run(WriteAsync);
    }

    internal void Record(JsonElement value)
    {
        try
        {
            if (value.ValueKind != JsonValueKind.Object) return;
            var record = new Dictionary<string, object?> { ["recordedUtc"] = DateTimeOffset.UtcNow };
            foreach (var item in value.EnumerateObject())
            {
                if (!Fields.Contains(item.Name)) continue;
                record[item.Name] = item.Value.ValueKind switch {
                    JsonValueKind.String => SafeText(item.Value.GetString() ?? "", 2048),
                    JsonValueKind.Number when item.Value.TryGetInt64(out var integer) => integer,
                    JsonValueKind.Number when item.Value.TryGetDouble(out var number) && double.IsFinite(number) => number,
                    JsonValueKind.True => true, JsonValueKind.False => false, _ => null,
                };
            }
            _records.Writer.TryWrite(JsonSerializer.Serialize(record));
        }
        catch (Exception) { Interlocked.Increment(ref _writeFailures); }
    }

    internal void RecordLocal(string eventName, string? reason = null, string? message = null)
    {
        try
        {
            using var value = JsonSerializer.SerializeToDocument(new { @event = eventName, reason, message });
            Record(value.RootElement);
        }
        catch (Exception) { Interlocked.Increment(ref _writeFailures); }
    }

    private string SafeText(string text, int limit)
    {
        if (_secret.Length > 0) text = text.Replace(_secret, "[redacted]", StringComparison.Ordinal);
        text = Regex.Replace(text, @"(?i)(token\s*[:=]\s*)[^\s,;]+", "$1[redacted]");
        text = Regex.Replace(text, @"[A-Za-z0-9+/=_-]{256,}", "[payload omitted]");
        // Values here are protocol metadata, never opaque binary/base64 payloads.
        return text.Length <= limit ? text : text[..limit] + " [truncated]";
    }

    private async Task WriteAsync()
    {
        await foreach (var first in _records.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var batch = new List<string> { first };
            while (batch.Count < 32 && _records.Reader.TryRead(out var next)) batch.Add(next);
            foreach (var line in batch)
            {
                try
                {
                    var data = Encoding.UTF8.GetBytes(line + "\n");
                    if (data.Length > _maximumBytes) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    if (File.Exists(_path) && new FileInfo(_path).Length + data.Length > _maximumBytes)
                        File.Move(_path, _path + ".1", overwrite: true);
                    using var file = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    await file.WriteAsync(data).ConfigureAwait(false);
                }
                catch (Exception) { Interlocked.Increment(ref _writeFailures); }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _records.Writer.TryComplete();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (Exception) { Interlocked.Increment(ref _writeFailures); }
    }
}

/// <summary>Publishes one complete, replaceable horizon; never a historical work queue.</summary>
internal sealed class Dlss5BufferPlanWriter(string sessionDirectory)
{
    private readonly object _gate = new();
    private string? _content;
    private long _revision;
    private long _generation;
    private string _connectionId = "";
    private string _anchorId = "";
    private bool _paused = true;
    private RouteMediaEntry[] _media = [];
    private bool _displayPaused;
    private long _controlRevision;
    private bool _closed;
    internal string PlanPath { get; } = Path.Combine(Path.GetFullPath(sessionDirectory), "buffer-plan.json");

    internal bool Update(long generation, BridgeRuntimeTextObservation? anchor, bool paused,
        IReadOnlyList<RouteMediaEntry> media)
    {
        lock (_gate)
        {
            if (_closed || generation < _generation) return false;
            paused |= generation <= 0 || !RoutePredictionProtocol.IsValidAnchor(anchor);
            var accepted = paused ? [] : media.Where(RoutePredictionProtocol.IsValidMedia)
                .Distinct().OrderBy(item => item.Position).Take(RoutePredictionProtocol.MaximumMedia).ToArray();
            return Write(generation, anchor?.ConnectionId ?? "", anchor?.MessageId ?? "", paused, accepted);
        }
    }

    internal bool SetDisplayPaused(bool displayPaused, long controlRevision)
    {
        lock (_gate)
        {
            if (_closed || controlRevision <= _controlRevision) return false;
            return Write(_generation, _connectionId, _anchorId, _paused, _media, displayPaused, controlRevision);
        }
    }

    private bool Write(long generation, string connectionId, string anchorId, bool paused, RouteMediaEntry[] media,
        bool? displayPaused = null, long? controlRevision = null)
    {
        var displayIsPaused = displayPaused ?? _displayPaused;
        var displayRevision = controlRevision ?? _controlRevision;
        var content = JsonSerializer.Serialize(new { generation, connectionId, anchorId, paused, media,
            displayPaused = displayIsPaused, controlRevision = displayRevision });
        if (content == _content) return false;
        var json = JsonSerializer.Serialize(new
        {
            protocolVersion = 2, revision = _revision + 1, generation, connectionId, anchorId, paused, media,
            displayPaused = displayIsPaused, controlRevision = displayRevision,
        });
        var temporary = PlanPath + ".tmp";
        try
        {
            File.WriteAllText(temporary, json, new System.Text.UTF8Encoding(false));
            File.Move(temporary, PlanPath, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        _content = content;
        _revision++;
        _generation = generation;
        _connectionId = connectionId;
        _anchorId = anchorId;
        _paused = paused;
        _media = media;
        _displayPaused = displayIsPaused;
        _controlRevision = displayRevision;
        return true;
    }

    internal void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            Write(_generation + 1, "", "", true, [], true, _controlRevision + 1);
        }
    }
}

/// <summary>Owns only the rendering helper it creates, never the game process.</summary>
internal sealed class Dlss5GameSession : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Action<string> _status;
    private readonly Action<Dlss5SessionSignal>? _startup;
    private readonly Action<Dlss5DisplayAcknowledgement>? _displayChanged;
    private readonly Dlss5SessionEvidence _evidence = new();
    private readonly string _sessionDirectory;
    private readonly string _sessionRoot;
    private readonly Dlss5BufferPlanWriter _bufferPlan;
    private readonly Dlss5SessionJournal _journal;
    private readonly TaskCompletionSource<int> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _output = Task.CompletedTask;
    private Task<string> _error = Task.FromResult(string.Empty);
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private int _disposed;
    private int _terminated;
    private bool _planWriteFailed;
    internal Dlss5LaunchConfiguration? LaunchConfiguration { get; private set; }
    internal int OwnedProcessId => _process.Id;
    internal bool IsDisplayControlAvailable => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _terminated) == 0;

    private Dlss5GameSession(Process process, Action<string> status, string sessionDirectory,
        Action<Dlss5SessionSignal>? startup, Action<Dlss5DisplayAcknowledgement>? displayChanged, string token)
    {
        (_process, _status, _sessionDirectory, _sessionRoot) = (process, status, sessionDirectory, Path.GetDirectoryName(sessionDirectory)!);
        _startup = startup;
        _displayChanged = displayChanged;
        _bufferPlan = new(sessionDirectory);
        _journal = new(sessionDirectory, token);
    }

    internal static async Task<Dlss5GameSession> StartAsync(Dlss5Capability capability, Action<string> status,
        CancellationToken cancellationToken, Action<Dlss5SessionSignal>? startup = null,
        Action<Dlss5DisplayAcknowledgement>? displayChanged = null)
    {
        if (!capability.IsSupported || capability.RuntimeDirectory is null)
            throw new Dlss5StartupException("probe_unverified");
        var runtime = capability.RuntimeDirectory;
        var script = PackagePaths.ResolveResourceFile("dlss5/scripts/host.py");
        var directory = Dlss5RuntimeSupport.NewSessionDirectory("game");
        var start = Dlss5RuntimeSupport.CreateStartInfo(
            Path.Combine(runtime, "bin", "python-3.13.15-embed-amd64", "python.exe"), script, runtime, directory);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        start.Environment["EN_CN_LT_DLSS5_TOKEN"] = token;
        // Render admission is independent of the translation lookahead plan.
        start.ArgumentList.Add("--mode");
        start.ArgumentList.Add("render");
        start.ArgumentList.Add("--parent-pid");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var session = new Dlss5GameSession(new Process { StartInfo = start }, status, directory, startup, displayChanged, token);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            session._bufferPlan.Update(0, null, true, []);
            if (!session._process.Start()) throw new Dlss5StartupException("helper_start_failed");
            session._output = session.ReadEventsAsync();
            session._error = session.ReadErrorAsync();
            var port = await session._ready.Task.WaitAsync(TimeSpan.FromSeconds(25), cancellationToken).ConfigureAwait(false);
            var bridgeDirectory = GameLauncher.PrepareRenPyBridgeDirectory(Path.Combine(directory, "bridge"));
            // These are a single source contract. Fail before game launch if a future
            // package omitted an adapter, rather than silently loading only the main.
            foreach (var bridgeFile in new[] { "dlss5_notifications.rpy", "dlss5_compat.rpy", "dlss5_video.rpy", "dlss5.rpy" })
                File.Copy(PackagePaths.ResolveResourceFile("bridge/" + bridgeFile), Path.Combine(bridgeDirectory, bridgeFile));
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref session._terminated) != 0 || session._process.HasExited)
                throw new Dlss5StartupException("helper_exited");
            session.LaunchConfiguration = new(port, token, bridgeDirectory, session._bufferPlan.PlanPath);
            status("DLSS 5：渲染组件已就绪，等待游戏画面连接。");
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReadEventsAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > 16_384 || !line.StartsWith('{')) continue;
                try
                {
                    using var json = JsonDocument.Parse(line);
                    var root = json.RootElement;
                    if (!IsProtocolEvent(root)) continue;
                    _journal.Record(root);
                    if (Dlss5RuntimeSupport.StringEquals(root, "event", "ready")
                        && Dlss5RuntimeSupport.TryInt32(root, "port", out var number) && number is > 0 and <= 65535)
                        _ready.TrySetResult(number);
                    else if (Dlss5DisplayAcknowledgement.TryParse(root, out var acknowledgement))
                    {
                        if (Volatile.Read(ref _disposed) == 0) _displayChanged?.Invoke(acknowledgement);
                    }
                    else if (_evidence.Observe(root) is { } signal) ReportSignal(signal);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
            }
        }
        catch (IOException error) { _journal.RecordLocal("stdout_read_failed", "runtime_io_failed", error.ToString()); }
        finally
        {
            Volatile.Write(ref _terminated, 1);
            _journal.RecordLocal("stdout_closed", Volatile.Read(ref _disposed) == 0 ? "unexpected_end" : "normal_stop");
            _ready.TrySetException(new Dlss5StartupException("helper_exited"));
            if (Volatile.Read(ref _disposed) == 0 && _evidence.Fail("helper_exited") is { } signal)
                ReportSignal(signal);
        }
    }

    private async Task<string> ReadErrorAsync()
    {
        var text = await Dlss5RuntimeSupport.DrainBoundedAsync(_process.StandardError, 32_768).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(text)) _journal.RecordLocal("host_stderr", message: text);
        return text;
    }

    internal static bool IsProtocolEvent(JsonElement root)
        => Dlss5RuntimeSupport.TryInt32(root, "protocolVersion", out var protocol) && protocol is 1 or 2
            && !root.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal).Any(group => group.Count() != 1);

    private void ReportSignal(Dlss5SessionSignal signal)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _journal.RecordLocal("session_signal", signal.ReasonCode, signal.Kind.ToString());
        if (signal.Kind == Dlss5SessionSignalKind.Failed)
            _ready.TrySetException(new Dlss5StartupException(signal.ReasonCode));
        _startup?.Invoke(signal);
        Report(signal.Kind switch
        {
            Dlss5SessionSignalKind.Prepared => "DLSS 5：已完成增强处理，等待游戏显示画面。",
            Dlss5SessionSignalKind.Presented => "DLSS 5：已接入游戏场景，后台增强持续生效。",
            _ when signal.ReasonCode == "helper_exited" => "DLSS 5：渲染进程已退出，游戏继续显示原始画面。",
            _ => "DLSS 5：渲染不可用，游戏继续显示原始画面。",
        });
    }

    internal void UpdateBufferPlan(long generation, BridgeRuntimeTextObservation? anchor, bool paused,
        IReadOnlyList<RouteMediaEntry> media)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _bufferPlan.Update(generation, anchor, paused, media); _planWriteFailed = false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A failed atomic replacement never exposes a partial JSON file.
            if (!_planWriteFailed) Report("DLSS 5：缓冲计划更新暂时失败。");
            _planWriteFailed = true;
        }
    }

    internal bool SetDisplayPaused(bool paused, long controlRevision)
    {
        if (!IsDisplayControlAvailable) return false;
        return _bufferPlan.SetDisplayPaused(paused, controlRevision);
    }

    internal void RecordNotification(string detail) =>
        _journal.RecordLocal("notification", message: detail);

    internal static bool IsVerifiedFrameEvent(JsonElement root, string eventName)
        => IsProtocolEvent(root) && Dlss5RuntimeSupport.StringEquals(root, "event", eventName)
            && root.TryGetProperty("feature18Verified", out var verified) && verified.ValueKind == JsonValueKind.True
            && root.TryGetProperty("processedFrames", out var frames) && frames.ValueKind == JsonValueKind.Number
            && frames.TryGetInt64(out var count) && count > 0;

    private void Report(string text)
    {
        if (Volatile.Read(ref _disposed) == 0) _status(text);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        Volatile.Write(ref _disposed, 1);
        try
        {
            try { _bufferPlan.Close(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            await Dlss5RuntimeSupport.StopAndCleanupOwnedSessionAsync(_process, _sessionDirectory, _sessionRoot, requestGracefulStop: true).ConfigureAwait(false);
            try { await Task.WhenAll(_output, _error).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException) { }
        }
        finally { _process.Dispose(); await _journal.DisposeAsync().ConfigureAwait(false); }
    }
}
