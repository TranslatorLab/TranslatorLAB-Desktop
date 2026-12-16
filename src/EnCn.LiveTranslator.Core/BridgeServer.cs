using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EnCn.LiveTranslator.App;

internal sealed record BridgeRuntimeTextObservation(
    string MessageId,
    string Kind,
    string Text,
    string Context,
    string Location,
    string NodeId,
    string BranchPath,
    bool IsRouteAnchor = false,
    string ConnectionId = "",
    string SpeakerKey = "",
    string SpeakerDisplay = "",
    string ScreenId = "",
    long ScreenRevision = 0,
    string LanguageSessionId = "",
    long LanguageRevision = 0);

internal sealed record BridgeRuntimeScreenObservation(
    string ScreenId,
    long ScreenRevision,
    IReadOnlyList<BridgeRuntimeTextObservation> Entries,
    string ConnectionId = "");

// A screen is accepted as one bounded payload. Never salvage individual rows
// from a malformed/oversized page: that would recreate a partially current page.
internal static class RpgMakerScreenProtocol
{
    internal const int MaximumJsonBytes = 384 * 1024;
    internal const int MaximumEntries = 64;
    internal const int MaximumTotalTextChars = 50_000;
    private const long MaximumSafeInteger = 9_007_199_254_740_991;

    internal static bool TryGetSession(string screenId, out string session)
    {
        session = "";
        var parts = screenId.Split(':');
        if (parts.Length != 3 || parts[0] != "rpgm" || parts[1].Length is < 1 or > 96
            || parts[1].Any(c => c < '!' || c > '~')
            || !long.TryParse(parts[2], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var page)
            || page is < 1 or > MaximumSafeInteger) return false;
        session = parts[1];
        return true;
    }

    internal static bool TryParse(string json, string connectionId, out BridgeRuntimeScreenObservation screen)
    {
        screen = null!;
        try
        {
            if (new UTF8Encoding(false, true).GetByteCount(json) > MaximumJsonBytes) return false;
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("screen_id", out var idValue) || idValue.ValueKind != JsonValueKind.String
                || !TryGetSession(idValue.GetString()!, out _)
                || !root.TryGetProperty("screen_revision", out var revisionValue)
                || !revisionValue.TryGetInt64(out var revision) || revision is < 1 or > MaximumSafeInteger
                || !root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array
                || entries.GetArrayLength() > MaximumEntries) return false;
            var id = idValue.GetString()!;
            var result = new List<BridgeRuntimeTextObservation>(entries.GetArrayLength());
            var totalText = 0;
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !Read(entry, "kind", 8, false, out var kind) || kind is not ("dialogue" or "menu")
                    || !Read(entry, "text", MaximumTotalTextChars, false, out var text)
                    || !Read(entry, "context", 2048, true, out var context)
                    || !Read(entry, "location", 512, false, out var location)
                    || !location.StartsWith("rpgm:", StringComparison.Ordinal) || location.Any(char.IsControl)
                    || !Read(entry, "speaker_key", 128, true, out var speakerKey)
                    || !Read(entry, "speaker_display", 256, true, out var speakerDisplay)) return false;
                text = TextIdentity.Canonicalize(text);
                context = TextIdentity.Canonicalize(context);
                if (text.Length == 0 || (totalText += text.Length) > MaximumTotalTextChars) return false;
                result.Add(new(id + ":" + result.Count, kind, text, context, location, location, "",
                    false, connectionId, speakerKey, speakerDisplay, id, revision));
            }
            screen = new(id, revision, result, connectionId);
            return true;
        }
        catch (Exception error) when (error is JsonException or EncoderFallbackException or InvalidOperationException)
        { return false; }
    }

    private static bool Read(JsonElement entry, string name, int limit, bool optional, out string value)
    {
        value = "";
        if (!entry.TryGetProperty(name, out var property)) return optional;
        if (property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString()!;
        return value.Length <= limit && !value.Contains('\0') && (optional || value.Length > 0);
    }
}

internal sealed record BridgeNativeLanguageState(bool Active, string Language, string ExpectedLanguage, string ConnectionId,
    int Version = 1, string LanguageSessionId = "", long LanguageRevision = 0);

internal sealed class BridgeServer : IAsyncDisposable
{
    internal Func<string, bool>? ValidateNativeLanguageTarget { get; set; }
    internal Func<string, string, long, bool>? ValidateNativeLanguageRequest { get; set; }

    private sealed class ConnectionLanguageState
    {
        private readonly object _gate = new();
        private BridgeNativeLanguageState? _state;
        internal bool Observe(BridgeNativeLanguageState state)
        {
            lock (_gate)
            {
                if (_state is { Version: 2 } previous)
                {
                    if (state.Version != 2 || state.LanguageSessionId != previous.LanguageSessionId
                        || state.LanguageRevision <= previous.LanguageRevision) return false;
                }
                _state = state;
                return true;
            }
        }
        internal bool Accepts(string session, long revision)
        {
            lock (_gate) return (_state is null || _state is { Version: 1, Active: true }) && string.IsNullOrEmpty(session) && revision == 0
                || _state is { Version: 2 } state && session == state.LanguageSessionId && revision == state.LanguageRevision;
        }
        internal bool AcceptsContext(string? context)
        {
            lock (_gate) return _state is not { Version: 2 } state
                || RenPyNativeLanguageContext.TryRead(context, out var language, out _) && language == state.Language;
        }
    }

    internal static bool ValidLanguageSession(string? value) => value is { Length: > 0 and <= 64 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    private readonly record struct AwaitingApplyReceipt(
        string TraceId,
        string TextId,
        DateTimeOffset RequestStartedAt,
        DateTimeOffset SentAt,
        string Kind,
        string Text,
        string Context,
        string Translation,
        bool HadRetryableFailure);

    private const int MaximumTextLength = 50_000;
    private const int MaximumContextLength = 2_048;
    private const int MaximumSpeakerKeyLength = 128;
    private const int MaximumSpeakerDisplayLength = 256;
    private const int MaximumNodeIdLength = 256;
    private const int MaximumBranchPathLength = 256;
    private const int MaximumMessageIdLength = 256;
    private const int MaximumAckStatusLength = 32;
    private const int MaximumAckReasonLength = 512;
    private const int MaximumAckCount = 1_000_000;
    private const int MaximumOutstandingApplyReceipts = 4_096;
    private const int MaximumBridgeMessageLength = 64_000;
    private static readonly TimeSpan ApplyReceiptRetention = TimeSpan.FromMinutes(5);

    private readonly TranslationCoordinator _coordinator;
    private readonly TranslationTimeline? _timeline;
    private TcpListener _listener;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly List<Task> _connections = [];
    private Task? _acceptLoop;
    private readonly TaskCompletionSource _firstReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _readyConnections;
    private readonly ConcurrentDictionary<string, Func<RouteContinuationRequest, CancellationToken, Task<bool>>> _routeSenders = new();
    internal Task<bool> ContinueRouteAsync(RouteContinuationRequest request, CancellationToken cancellationToken) =>
        _routeSenders.TryGetValue(request.Anchor.ConnectionId, out var send)
            ? send(request, cancellationToken) : Task.FromResult(false);

    public BridgeServer(
        TranslationCoordinator coordinator,
        int port = 0,
        TranslationTimeline? timeline = null)
    {
        _coordinator = coordinator;
        _timeline = timeline;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public event Action<string>? StatusChanged;
    public event Action<string>? DebugMessage;
    public event Action<int>? BridgeProcessIdentified;
    public event Action<BridgeRuntimeTextObservation>? RuntimeTextObserved;
    public event Action<BridgeRuntimeScreenObservation>? RuntimeScreenObserved;
    public event Action<BridgeRoutePrediction>? RoutePredictionObserved;
    public event Action<BridgePlaybackState>? PlaybackStateObserved;
    public event Action<BridgeNativeLanguageState>? NativeLanguageStateObserved;
    public event Action<BridgeConnectionState>? ConnectionStateObserved;
    public Func<int, bool>? ValidateBridgeProcess { get; set; }
    public bool HasReadyBridge => Volatile.Read(ref _readyConnections) > 0;
    public Task FirstReady => _firstReady.Task;

    internal void ConfigurePort(int port)
    {
        if (_acceptLoop is not null) throw new InvalidOperationException("文字桥已启动，不能更改端口。");
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public int Start()
    {
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
        return ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _listener.Stop();

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop;
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException) when (_shutdown.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested)
            {
            }
        }

        Task[] connections;
        lock (_connections)
        {
            connections = _connections.ToArray();
        }

        try
        {
            await Task.WhenAll(connections);
        }
        catch when (_shutdown.IsCancellationRequested)
        {
        }

        _shutdown.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException) when (_shutdown.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested)
            {
                // Stop may dispose the listener after the loop's token check
                // but before AcceptAsync has registered its cancellation.
                break;
            }
            catch (InvalidOperationException) when (_shutdown.IsCancellationRequested)
            {
                // TcpListener also reports "not listening" if Stop wins before
                // AcceptTcpClientAsync reaches the underlying socket.
                break;
            }

            var task = HandleConnectionAsync(client, _shutdown.Token);
            lock (_connections)
            {
                _connections.Add(task);
            }

            _ = task.ContinueWith(
                completed =>
                {
                    lock (_connections)
                    {
                        _connections.Remove(completed);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        using (var stream = client.GetStream())
        using (var reader = new StreamReader(stream, new UTF8Encoding(false), false, 16 * 1024, leaveOpen: true))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 16 * 1024, leaveOpen: true)
               {
                   AutoFlush = true,
                   NewLine = "\n",
               })
        using (var connectionShutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        using (var writerGate = new SemaphoreSlim(1, 1))
        {
            var inFlight = new HashSet<Task>();
            var connectionId = Guid.NewGuid().ToString("N");
            var languageState = new ConnectionLanguageState();
            bool AcceptsLanguage(BridgeLookup lookup) => languageState.Accepts(lookup.LanguageSessionId, lookup.LanguageRevision)
                && (ValidateNativeLanguageRequest?.Invoke(connectionId, lookup.LanguageSessionId, lookup.LanguageRevision) ?? true);
            BridgeRuntimeTextObservation? routeAnchor = null;
            var inFlightGate = new object();
            var awaitingApply = new ConcurrentDictionary<string, AwaitingApplyReceipt>(StringComparer.Ordinal);
            var ready = false;
            async Task<bool> SendContinuation(RouteContinuationRequest request, CancellationToken token)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, connectionShutdown.Token);
                try
                {
                    await writerGate.WaitAsync(linked.Token);
                    try
                    {
                        if (!ready || routeAnchor != request.Anchor) return false;
                        await writer.WriteLineAsync(JsonSerializer.Serialize(new
                        {
                            type = "prediction_continue", version = 1, anchorId = request.Anchor.MessageId,
                            cursor = request.Cursor, id = request.Id,
                            language_session_id = request.Anchor.LanguageSessionId,
                            language_revision = request.Anchor.LanguageRevision,
                        }).AsMemory(), linked.Token);
                        return true;
                    }
                    finally { writerGate.Release(); }
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException
                    or OperationCanceledException) { return false; }
            }
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(cancellationToken);
                    }
                    catch (IOException)
                    {
                        break;
                    }

                    if (line is null)
                    {
                        break;
                    }

                    if (line.Length > RpgMakerScreenProtocol.MaximumJsonBytes)
                    {
                        DebugMessage?.Invoke("桥消息超过安全长度上限，已忽略。");
                        continue;
                    }

                    BridgeLookup? lookup;
                    try
                    {
                        lookup = JsonSerializer.Deserialize<BridgeLookup>(line);
                    }
                    catch (JsonException)
                    {
                        continue;
                    }

                    if (lookup is null)
                    {
                        continue;
                    }
                    lookup.LanguageSessionId ??= "";

                    if (lookup.Type != "capture_screen" && line.Length > MaximumBridgeMessageLength)
                        continue;

                    if (string.Equals(lookup.Type, "prediction", StringComparison.Ordinal))
                    {
                        if (AcceptsLanguage(lookup) && RoutePredictionProtocol.TryParse(line, routeAnchor, out var prediction)
                            && prediction.Entries.All(entry => languageState.AcceptsContext(entry.Context)))
                            RoutePredictionObserved?.Invoke(prediction);
                        continue;
                    }

                    if (string.Equals(lookup.Type, "bridge_hello", StringComparison.Ordinal))
                    {
                        if (lookup.ProcessId <= 0 || ValidateBridgeProcess?.Invoke(lookup.ProcessId) == false)
                        {
                            DebugMessage?.Invoke("忽略未通过当前游戏进程校验的桥接握手。");
                            continue;
                        }
                        if (lookup.ProcessId > 0)
                        {
                            BridgeProcessIdentified?.Invoke(lookup.ProcessId);
                        }

                        await writerGate.WaitAsync(cancellationToken);
                        try
                        {
                            await writer.WriteLineAsync(
                                "{\"type\":\"bridge_reset\"}".AsMemory(),
                                cancellationToken);
                        }
                        finally
                        {
                            writerGate.Release();
                        }

                        if (!ready)
                        {
                            ready = true;
                            _routeSenders[connectionId] = SendContinuation;
                            Interlocked.Increment(ref _readyConnections);
                            ConnectionStateObserved?.Invoke(new(connectionId, true));
                            _firstReady.TrySetResult();
                            _timeline?.Record("bridge_connected");
                            StatusChanged?.Invoke("游戏文字桥已连接，正在读取当前画面。");
                        }
                        DebugMessage?.Invoke("桥状态：热修连接已同步，未完成文本将重新排队。");
                        continue;
                    }

                    // Apply acknowledgements are intentionally handled before the
                    // normal text-required validation. A game can report an
                    // unbound/failed apply by ID alone.
                    if (ValidateBridgeProcess is not null && !ready) continue;
                    if (lookup.Type == "capture_screen")
                    {
                        if (RpgMakerScreenProtocol.TryParse(line, connectionId, out var screen))
                        {
                            _timeline?.Record("capture_screen", new TranslationTimelineFields(
                                Outcome: screen.Entries.Count == 0 ? "clear" : "complete_page",
                                Detail: screen.ScreenId + "@" + screen.ScreenRevision,
                                Counts: new Dictionary<string, long> { ["entries"] = screen.Entries.Count }));
                            RuntimeScreenObserved?.Invoke(screen);
                        }
                        else DebugMessage?.Invoke("忽略无效或超过完整消息页预算的桥快照。原游戏文字保持。");
                        continue;
                    }
                    if (lookup.Type == "playback_state")
                    {
                        if (ready && lookup.Version == 1 && lookup.Skipping is { } skipping
                            && AcceptsLanguage(lookup))
                            PlaybackStateObserved?.Invoke(new(skipping, connectionId));
                        continue;
                    }
                    if (lookup.Type == "native_language_state")
                    {
                        if (ready && lookup.Active is { } active
                            && lookup.Language is { Length: <= 128 } language
                            && lookup.ExpectedLanguage is { Length: > 0 and <= 128 } expected
                            && !language.Any(char.IsControl) && !expected.Any(char.IsControl)
                            && (ValidateNativeLanguageTarget?.Invoke(expected) ?? true)
                            && (lookup.Version == 1 && active == string.Equals(language, expected, StringComparison.Ordinal)
                                || lookup.Version == 2 && active && ValidLanguageSession(lookup.LanguageSessionId)
                                && lookup.LanguageRevision is > 0 and <= 9_007_199_254_740_991))
                        {
                            var state = new BridgeNativeLanguageState(active, language, expected, connectionId,
                                lookup.Version, lookup.LanguageSessionId, lookup.LanguageRevision);
                            if (languageState.Observe(state))
                            {
                                routeAnchor = null;
                                NativeLanguageStateObserved?.Invoke(state);
                            }
                        }
                        continue;
                    }
                    if (IsTranslationAcknowledgement(lookup.Type))
                    {
                        // Serialize the receipt with socket writes so even an
                        // immediate game acknowledgement is logged after the
                        // corresponding "sent" event, never before it.
                        await writerGate.WaitAsync(cancellationToken);
                        try
                        {
                            ProcessTranslationAcknowledgement(lookup, awaitingApply);
                        }
                        finally
                        {
                            writerGate.Release();
                        }
                        continue;
                    }

                    if (string.Equals(lookup.Type, "lookup_priority", StringComparison.Ordinal))
                    {
                        if (!AcceptsLanguage(lookup) || !languageState.AcceptsContext(lookup.Context)) continue;
                        if (string.IsNullOrWhiteSpace(lookup.Id)
                            || lookup.Id.Length > MaximumMessageIdLength
                            || !string.Equals(lookup.Priority, "live", StringComparison.OrdinalIgnoreCase)
                            || string.IsNullOrEmpty(lookup.Text)
                            || lookup.Text.Length > MaximumTextLength
                            || ExceedsLength(lookup.Context, MaximumContextLength)
                            || (lookup.Kind is not "dialogue" and not "menu" and not "ui"))
                        {
                            continue;
                        }

                        var promoted = _coordinator.PromotePriority(
                            lookup.Kind,
                            lookup.Text,
                            lookup.Context ?? string.Empty);
                        DebugMessage?.Invoke(promoted
                            ? $"已提升为运行时优先 [{lookup.Kind}] {ShortDebugText(lookup.Text)}"
                            : $"运行时优先提升未命中待处理项 [{lookup.Kind}] {ShortDebugText(lookup.Text)}");
                        continue;
                    }

                    if (string.IsNullOrEmpty(lookup.Text)
                        || lookup.Text.Length > MaximumTextLength
                        || ExceedsLength(lookup.Context, MaximumContextLength))
                    {
                        continue;
                    }

                    lookup.SpeakerKey = TruncateMetadata(
                        lookup.SpeakerKey,
                        MaximumSpeakerKeyLength,
                        preserveTail: false);
                    lookup.SpeakerDisplay = TruncateMetadata(
                        lookup.SpeakerDisplay,
                        MaximumSpeakerDisplayLength,
                        preserveTail: false);
                    lookup.NodeId = TruncateMetadata(
                        lookup.NodeId,
                        MaximumNodeIdLength,
                        preserveTail: true);
                    lookup.BranchPath = TruncateMetadata(
                        lookup.BranchPath,
                        MaximumBranchPathLength,
                        preserveTail: true);

                    if (string.Equals(lookup.Type, "bridge_status", StringComparison.Ordinal))
                    {
                        DebugMessage?.Invoke("桥状态：" + lookup.Text);
                        continue;
                    }

                    if (string.Equals(lookup.Type, "capture", StringComparison.Ordinal)
                        && (lookup.Kind is "dialogue" or "menu" or "ui"))
                    {
                        if (!AcceptsLanguage(lookup) || !languageState.AcceptsContext(lookup.Context)) continue;
                        DebugMessage?.Invoke($"捕获 [{lookup.Kind}] {lookup.Text}");
                        var context = lookup.Context ?? string.Empty;
                        var location = FirstNonEmpty(
                            lookup.NodeId,
                            lookup.BranchPath,
                            context,
                            "bridge-visible-" + lookup.Kind);
                        var textId = _coordinator.TextId(lookup.Kind, lookup.Text, context);
                        _timeline?.Record(
                            "capture",
                            new TranslationTimelineFields(
                                TextId: textId,
                                Text: lookup.Text,
                                Kind: lookup.Kind,
                                Context: context,
                                Source: lookup.BranchPath,
                                Node: lookup.NodeId,
                                Location: location,
                                Priority: TranslationCoordinator.RequestPriority.Live.ToString(),
                                BridgeMessageId: lookup.Id));
                        var observation = new BridgeRuntimeTextObservation(
                            lookup.Id,
                            lookup.Kind,
                            lookup.Text,
                            context,
                            location,
                            lookup.NodeId,
                            lookup.BranchPath,
                            lookup.RouteAnchor && (lookup.Kind is "dialogue" or "menu"),
                            connectionId, lookup.SpeakerKey, lookup.SpeakerDisplay,
                            LanguageSessionId: lookup.LanguageSessionId, LanguageRevision: lookup.LanguageRevision);
                        if (observation.IsRouteAnchor && !RoutePredictionProtocol.IsValidAnchor(observation))
                            observation = observation with { IsRouteAnchor = false };
                        if (observation.IsRouteAnchor) routeAnchor = observation;
                        RuntimeTextObserved?.Invoke(observation);
                        continue;
                    }

                    if (!string.Equals(lookup.Type, "lookup", StringComparison.Ordinal)
                        || string.IsNullOrWhiteSpace(lookup.Id)
                        || lookup.Id.Length > MaximumMessageIdLength
                        || (lookup.Kind is not "dialogue" and not "menu" and not "ui"))
                    {
                        continue;
                    }
                    if (!AcceptsLanguage(lookup) || !languageState.AcceptsContext(lookup.Context)) continue;

                    var task = ProcessLookupAsync(
                        lookup,
                        writer,
                        writerGate,
                        awaitingApply,
                        languageState,
                        connectionId,
                        connectionShutdown.Token);
                    lock (inFlightGate)
                    {
                        inFlight.Add(task);
                    }

                    _ = task.ContinueWith(
                        completed =>
                        {
                            lock (inFlightGate)
                            {
                                inFlight.Remove(completed);
                            }
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
            catch (IOException) when (!cancellationToken.IsCancellationRequested)
            {
                DebugMessage?.Invoke("游戏文字桥通信已断开，等待重新连接。");
            }
            finally
            {
                _routeSenders.TryRemove(connectionId, out _);
                if (ready) ConnectionStateObserved?.Invoke(new(connectionId, false));
                if (ready && Interlocked.Decrement(ref _readyConnections) == 0)
                {
                    StatusChanged?.Invoke("游戏文字桥已断开，暂停提交新文本；正在等待重新连接。");
                }
                connectionShutdown.Cancel();
                Task[] remaining;
                lock (inFlightGate)
                {
                    remaining = inFlight.ToArray();
                }

                try
                {
                    await Task.WhenAll(remaining);
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    if (ready) _timeline?.Record("bridge_disconnected");
                }
            }
        }
    }

    private async Task ProcessLookupAsync(
        BridgeLookup lookup,
        StreamWriter writer,
        SemaphoreSlim writerGate,
        ConcurrentDictionary<string, AwaitingApplyReceipt> awaitingApply,
        ConnectionLanguageState languageState,
        string connectionId,
        CancellationToken cancellationToken)
    {
        try
        {
            bool AcceptsLanguage() => languageState.Accepts(lookup.LanguageSessionId, lookup.LanguageRevision)
                && (ValidateNativeLanguageRequest?.Invoke(connectionId, lookup.LanguageSessionId, lookup.LanguageRevision) ?? true);
            if (!AcceptsLanguage()) return;
            var responseContext = lookup.Context ?? string.Empty;
            var priority = string.Equals(
                lookup.Priority,
                "background",
                StringComparison.OrdinalIgnoreCase)
                ? TranslationCoordinator.RequestPriority.Background
                : TranslationCoordinator.RequestPriority.Live;
            var request = _coordinator.RequestWithState(
                lookup.Kind,
                lookup.Text,
                responseContext,
                lookup.SpeakerKey,
                lookup.SpeakerDisplay,
                lookup.NodeId,
                lookup.BranchPath,
                priority);
            var priorityLabel = priority == TranslationCoordinator.RequestPriority.Live
                ? "现场"
                : "后台";
            DebugMessage?.Invoke(request.Disposition switch
            {
                TranslationCoordinator.RequestDisposition.CacheHit =>
                    $"缓存命中 [{lookup.Kind}] {ShortDebugText(lookup.Text)}（{priorityLabel}）",
                TranslationCoordinator.RequestDisposition.JoinedPending =>
                    $"等待已有批次 [{lookup.Kind}] {ShortDebugText(lookup.Text)}（{priorityLabel}）",
                TranslationCoordinator.RequestDisposition.Queued =>
                    $"加入待翻译批次 [{lookup.Kind}] {ShortDebugText(lookup.Text)}（{priorityLabel}）",
                _ => $"已停止 [{lookup.Kind}] {ShortDebugText(lookup.Text)}",
            });
            var translation = await request.Completion.WaitAsync(cancellationToken);
            if (!AcceptsLanguage()) return;
            if (translation is null)
            {
                _timeline?.Record(
                    "translation_failed",
                    new TranslationTimelineFields(
                        TraceId: request.TraceId,
                        TextId: request.TextId,
                        Text: lookup.Text,
                        Kind: lookup.Kind,
                        Context: responseContext,
                        Priority: priority.ToString(),
                        DurationMs: ElapsedMilliseconds(request.RequestedAtUtc),
                        Outcome: "no_translation",
                        BridgeMessageId: lookup.Id));
                var failureResponse = JsonSerializer.Serialize(new
                {
                    type = "translation_failed",
                    id = lookup.Id,
                    kind = lookup.Kind,
                    text = lookup.Text,
                    context = responseContext,
                    language_session_id = lookup.LanguageSessionId,
                    language_revision = lookup.LanguageRevision,
                });

                await writerGate.WaitAsync(cancellationToken);
                try
                {
                    if (!AcceptsLanguage()) return;
                    await writer.WriteLineAsync(failureResponse.AsMemory(), cancellationToken);
                }
                finally
                {
                    writerGate.Release();
                }

                DebugMessage?.Invoke($"已向游戏发送翻译失败通知 [{lookup.Kind}] {ShortDebugText(lookup.Text)}");
                return;
            }

            var response = JsonSerializer.Serialize(new
            {
                type = "translation",
                id = lookup.Id,
                kind = lookup.Kind,
                text = lookup.Text,
                context = responseContext,
                translation,
                language_session_id = lookup.LanguageSessionId,
                language_revision = lookup.LanguageRevision,
            });

            await writerGate.WaitAsync(cancellationToken);
            try
            {
                if (!AcceptsLanguage()) return;
                RegisterAwaitingApply(
                    awaitingApply,
                    lookup.Id,
                    request,
                    lookup,
                    responseContext,
                    translation);
                try
                {
                    await writer.WriteLineAsync(response.AsMemory(), cancellationToken);
                }
                catch
                {
                    awaitingApply.TryRemove(lookup.Id, out _);
                    throw;
                }
                DebugMessage?.Invoke(
                    $"返回 [{lookup.Kind}] / 译文已发送给游戏，等待画面应用回执：" +
                    $"{ShortDebugText(lookup.Text)} → {ShortDebugText(translation)}");
                _timeline?.Record(
                    "translation_sent",
                    new TranslationTimelineFields(
                        TraceId: request.TraceId,
                        TextId: request.TextId,
                        Text: lookup.Text,
                        Translation: translation,
                        Kind: lookup.Kind,
                        Context: responseContext,
                        Priority: priority.ToString(),
                        DurationMs: ElapsedMilliseconds(request.RequestedAtUtc),
                        Outcome: "awaiting_game_ack",
                        BridgeMessageId: lookup.Id));
            }
            finally
            {
                writerGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static bool ExceedsLength(string? value, int maximumLength) =>
        value is not null && value.Length > maximumLength;

    private static bool IsTranslationAcknowledgement(string type) =>
        string.Equals(type, "translation_applied", StringComparison.Ordinal)
        || string.Equals(type, "translation_apply_failed", StringComparison.Ordinal)
        || string.Equals(type, "translation_failed", StringComparison.Ordinal);

    private void ProcessTranslationAcknowledgement(
        BridgeLookup lookup,
        ConcurrentDictionary<string, AwaitingApplyReceipt> awaitingApply)
    {
        var id = TruncateMetadata(lookup.Id, MaximumMessageIdLength, preserveTail: true);
        var cacheReceipt = string.Equals(id, "cache", StringComparison.Ordinal);
        AwaitingApplyReceipt receipt = default;
        if (!cacheReceipt
            && (id.Length == 0 || !awaitingApply.TryGetValue(id, out receipt)))
        {
            DebugMessage?.Invoke(
                "已忽略未关联或重复的游戏画面回执" +
                (id.Length > 0 ? $" ID={id}。" : "。"));
            return;
        }

        var status = TruncateMetadata(
            lookup.Status,
            MaximumAckStatusLength,
            preserveTail: false).ToLowerInvariant();
        var reason = TruncateMetadata(
            lookup.Reason,
            MaximumAckReasonLength,
            preserveTail: false);
        var applied = Math.Clamp(lookup.Applied, 0, MaximumAckCount);
        var total = Math.Clamp(lookup.Total, 0, MaximumAckCount);
        var failed = Math.Clamp(lookup.Failed, 0, MaximumAckCount);
        if (status.Length == 0)
        {
            status = string.Equals(lookup.Type, "translation_applied", StringComparison.Ordinal)
                ? "applied"
                : "failed";
        }

        var retryableFailure = string.Equals(status, "failed", StringComparison.Ordinal)
            && lookup.Retryable;
        if (!cacheReceipt && retryableFailure)
        {
            var failedReceipt = receipt with { HadRetryableFailure = true };
            awaitingApply.TryUpdate(id, failedReceipt, receipt);
        }
        else if (!cacheReceipt)
        {
            awaitingApply.TryRemove(id, out _);
        }

        var counts = total > 0 || applied > 0 || failed > 0
            ? $"（应用 {applied}/{total}，失败 {failed}）"
            : string.Empty;
        var identity = id.Length > 0 ? $" ID={id}" : string.Empty;
        var kind = lookup.Kind is "dialogue" or "menu" or "ui"
            ? $" [{lookup.Kind}]"
            : string.Empty;
        var detail = reason.Length > 0 ? "，原因：" + reason : string.Empty;
        var now = DateTimeOffset.UtcNow;
        var traceId = cacheReceipt ? null : receipt.TraceId;
        var text = lookup.Text.Length > 0 ? lookup.Text : receipt.Text;
        var context = lookup.Context.Length > 0 ? lookup.Context : receipt.Context;
        var receiptKind = lookup.Kind is "dialogue" or "menu" or "ui"
            ? lookup.Kind
            : receipt.Kind;
        var textId = cacheReceipt
            && text.Length > 0
            && receiptKind is "dialogue" or "menu" or "ui"
                ? _coordinator.TextId(receiptKind, text, context)
                : receipt.TextId;
        IReadOnlyDictionary<string, long> timelineCounts = cacheReceipt
            ? new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["applied"] = applied,
                ["total"] = total,
                ["failed"] = failed,
            }
            : new Dictionary<string, long>(StringComparer.Ordinal)
            {
                ["applied"] = applied,
                ["total"] = total,
                ["failed"] = failed,
                ["endToEndMs"] = ElapsedMilliseconds(receipt.RequestStartedAt, now),
            };
        _timeline?.Record(
            "translation_ack",
            new TranslationTimelineFields(
                TraceId: traceId,
                TextId: textId,
                Text: text,
                Translation: receipt.Translation,
                Kind: receiptKind,
                Context: context,
                DurationMs: cacheReceipt ? null : ElapsedMilliseconds(receipt.SentAt, now),
                Outcome: status,
                Detail: reason,
                BridgeMessageId: id,
                Counts: timelineCounts));
        switch (status)
        {
            case "applied":
                DebugMessage?.Invoke($"游戏确认画面已应用{kind}{identity}{counts}。");
                if (receipt.HadRetryableFailure)
                {
                    StatusChanged?.Invoke("游戏已确认重试写入成功，译文现在已经应用到对应文字控件。");
                }
                break;
            case "unbound":
                DebugMessage?.Invoke($"游戏回执：译文已送达但原文字控件已失效或未绑定{kind}{identity}{counts}{detail}。");
                var backgroundCacheOnly = total == 0
                    && applied == 0
                    && failed == 0
                    && string.Equals(reason, "cache", StringComparison.OrdinalIgnoreCase);
                if (!backgroundCacheOnly)
                {
                    StatusChanged?.Invoke("译文已发送，但游戏报告原文字控件已失效或未绑定；该句不会误报为已应用。");
                }
                break;
            default:
                DebugMessage?.Invoke($"游戏回执：画面应用失败{kind}{identity}{counts}{detail}。");
                StatusChanged?.Invoke("译文已发送，但游戏报告画面应用失败；请查看调试日志中的回执原因。");
                break;
        }
    }

    private static void RegisterAwaitingApply(
        ConcurrentDictionary<string, AwaitingApplyReceipt> awaitingApply,
        string id,
        TranslationCoordinator.RequestHandle request,
        BridgeLookup lookup,
        string context,
        string translation)
    {
        var now = DateTimeOffset.UtcNow;
        if (awaitingApply.Count >= MaximumOutstandingApplyReceipts)
        {
            foreach (var pair in awaitingApply)
            {
                if (now - pair.Value.SentAt >= ApplyReceiptRetention)
                {
                    awaitingApply.TryRemove(pair.Key, out _);
                }
            }
        }

        if (awaitingApply.Count >= MaximumOutstandingApplyReceipts)
        {
            var oldest = awaitingApply
                .OrderBy(pair => pair.Value.SentAt)
                .Take(awaitingApply.Count - MaximumOutstandingApplyReceipts + 1)
                .Select(pair => pair.Key)
                .ToArray();
            foreach (var staleId in oldest)
            {
                awaitingApply.TryRemove(staleId, out _);
            }
        }

        awaitingApply[id] = new AwaitingApplyReceipt(
            request.TraceId,
            request.TextId,
            request.RequestedAtUtc,
            now,
            lookup.Kind,
            lookup.Text,
            context,
            translation,
            HadRetryableFailure: false);
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static long ElapsedMilliseconds(DateTimeOffset startedAt) =>
        ElapsedMilliseconds(startedAt, DateTimeOffset.UtcNow);

    private static long ElapsedMilliseconds(DateTimeOffset startedAt, DateTimeOffset endedAt) =>
        Math.Max(0, (long)(endedAt - startedAt).TotalMilliseconds);

    private static string ShortDebugText(string value)
    {
        var compact = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length <= 240 ? compact : compact[..240] + "…";
    }

    private static string TruncateMetadata(
        string? value,
        int maximumLength,
        bool preserveTail)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maximumLength)
        {
            return value ?? string.Empty;
        }

        const string truncationMarker = ".../";
        if (preserveTail && maximumLength > truncationMarker.Length)
        {
            return truncationMarker + value[^(maximumLength - truncationMarker.Length)..];
        }

        return value[..maximumLength];
    }

    private sealed class BridgeLookup
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;

        [JsonPropertyName("text")]
        public string Text { get; set; } = string.Empty;

        [JsonPropertyName("context")]
        public string Context { get; set; } = string.Empty;

        [JsonPropertyName("speaker_key")]
        public string SpeakerKey { get; set; } = string.Empty;

        [JsonPropertyName("speaker_display")]
        public string SpeakerDisplay { get; set; } = string.Empty;

        [JsonPropertyName("node_id")]
        public string NodeId { get; set; } = string.Empty;

        [JsonPropertyName("branch_path")]
        public string BranchPath { get; set; } = string.Empty;

        [JsonPropertyName("priority")]
        public string Priority { get; set; } = string.Empty;

        [JsonPropertyName("route_anchor")]
        public bool RouteAnchor { get; set; }

        [JsonPropertyName("version")]
        public int Version { get; set; }

        [JsonPropertyName("skipping")]
        public bool? Skipping { get; set; }

        [JsonPropertyName("active")]
        public bool? Active { get; set; }

        [JsonPropertyName("language")]
        public string Language { get; set; } = string.Empty;

        [JsonPropertyName("expected_language")]
        public string ExpectedLanguage { get; set; } = string.Empty;

        [JsonPropertyName("language_session_id")]
        public string LanguageSessionId { get; set; } = string.Empty;

        [JsonPropertyName("language_revision")]
        public long LanguageRevision { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("reason")]
        public string Reason { get; set; } = string.Empty;

        [JsonPropertyName("retryable")]
        public bool Retryable { get; set; }

        [JsonPropertyName("applied")]
        public int Applied { get; set; }

        [JsonPropertyName("total")]
        public int Total { get; set; }

        [JsonPropertyName("failed")]
        public int Failed { get; set; }

        [JsonPropertyName("pid")]
        public int ProcessId { get; set; }
    }
}
