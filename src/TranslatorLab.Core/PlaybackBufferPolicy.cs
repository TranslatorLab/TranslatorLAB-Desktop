namespace TranslatorLab.App;

internal sealed record BridgePlaybackState(bool IsSkipping, string ConnectionId, bool WaitingInput = false, bool Choice = false);
internal sealed record BridgeConnectionState(string ConnectionId, bool Connected);
internal readonly record struct PlaybackStateSnapshot(bool Known, bool IsSkipping, long StartedRevision, DateTimeOffset ChangedAt, bool Disconnected = false, bool WaitingInput = false, bool Choice = false)
{
    internal bool HoldLive => Disconnected || (IsSkipping && !WaitingInput);
}

/// <summary>Coalesces state heartbeats, retaining a start edge even if start/stop arrive in one drain.</summary>
internal sealed class RuntimePlaybackState
{
    private readonly object _gate = new();
    private PlaybackStateSnapshot _state;
    private string? _connection;
    internal bool ObserveConnection(BridgeConnectionState connection, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (connection.Connected)
            {
                if (_connection == connection.ConnectionId && !_state.Disconnected) return false;
                var replacing = _connection is not null;
                _connection = connection.ConnectionId;
                _state = new(false, false, _state.StartedRevision + (replacing ? 1 : 0), now);
                return true;
            }
            if (_connection != connection.ConnectionId || _state.Disconnected) return false;
            _state = new(false, false, _state.StartedRevision + 1, now, true);
            return true;
        }
    }
    internal bool AcceptsConnection(string connection)
    {
        lock (_gate) return !_state.Disconnected && (_connection is null || _connection == connection);
    }
    internal bool Observe(BridgePlaybackState state, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_state.Disconnected || _connection is not null && _connection != state.ConnectionId) return false;
            _connection ??= state.ConnectionId;
            var waiting = state.IsSkipping && state.WaitingInput;
            var choice = waiting && state.Choice;
            if (_state.Known && _state.IsSkipping == state.IsSkipping && _state.WaitingInput == waiting && _state.Choice == choice) return false;
            // Resuming fast travel after a choice invalidates that menu's pending work.
            var started = state.IsSkipping && !waiting && (!_state.IsSkipping || _state.WaitingInput);
            _state = new(true, state.IsSkipping, _state.StartedRevision + (started ? 1 : 0), now, WaitingInput: waiting, Choice: choice);
            return true;
        }
    }
    internal PlaybackStateSnapshot Snapshot { get { lock (_gate) return _state; } }
}

/// <summary>Only new visible positions consume the buffer. Heartbeats and provider completions do not.</summary>
internal sealed class RuntimePlaybackBufferGate
{
    internal static readonly TimeSpan QuietDelay = TimeSpan.FromMilliseconds(500);
    private readonly TimeSpan _quietDelay;
    internal RuntimePlaybackBufferGate(TimeSpan? quietDelay = null) => _quietDelay = quietDelay ?? QuietDelay;
    private TranslationRuntime.RuntimeFocusUpdate? _lastFocus;
    private DateTimeOffset _lastFocusChange;
    private DateTimeOffset _readyAt;
    private PlaybackStateSnapshot _state;
    private bool _inferredSkipping;

    internal void ObserveState(PlaybackStateSnapshot state)
    {
        if (state.ChangedAt != default && state.ChangedAt != _state.ChangedAt)
        {
            _readyAt = state.ChangedAt + _quietDelay > _readyAt ? state.ChangedAt + _quietDelay : _readyAt;
            if (!state.Known) { _lastFocus = null; _inferredSkipping = false; }
        }
        _state = state;
        if (state.Known) _inferredSkipping = false;
    }

    internal bool ObserveFocus(TranslationRuntime.RuntimeFocusUpdate focus, DateTimeOffset now, bool followsPrediction = false)
    {
        if (_lastFocus is not null && TranslationRuntime.RuntimeFocusSettler.SameFocus(_lastFocus, focus)) return false;
        var rapid = !_state.Known && _lastFocus is not null
            && _lastFocus.CurrentScreen.Any(value => value.Observation.Kind == "dialogue")
            && focus.CurrentScreen.Any(value => value.Observation.Kind == "dialogue")
            && now - _lastFocusChange < QuietDelay;
        var started = rapid && !_inferredSkipping;
        _inferredSkipping = rapid || _inferredSkipping && now < _readyAt;
        _lastFocus = focus;
        _lastFocusChange = now;
        // A confirmed normal advance within the accepted horizon must not keep
        // postponing refill. Preserve any existing stop/reconnect quiet deadline.
        if (!followsPrediction || !_state.Known || _state.IsSkipping)
            _readyAt = now + _quietDelay;
        return started;
    }

    internal bool BlocksLive(DateTimeOffset now) => _state.HoldLive || _inferredSkipping && now < _readyAt;
    internal bool CanPrefetch(DateTimeOffset now) => !_state.Disconnected && !_state.IsSkipping && now >= _readyAt;
    internal TimeSpan TimeUntilPrefetch(DateTimeOffset now) => _state.Disconnected || _state.IsSkipping ? _quietDelay
        : _readyAt > now ? _readyAt - now : _quietDelay;
}

/// <summary>A bounded accepted route window; only actual progress advances its refill point.</summary>
internal sealed class RuntimeRouteBufferWindow
{
    internal const int MaximumAhead = 30;
    internal const int RefillAdvance = 5;
    private readonly int _maximumAhead;
    private readonly int _refillAdvance;
    internal RuntimeRouteBufferWindow(int maximumAhead = MaximumAhead, int refillAdvance = RefillAdvance)
    {
        _maximumAhead = Math.Clamp(maximumAhead, 1, RoutePredictionProtocol.MaximumEntries);
        _refillAdvance = Math.Clamp(refillAdvance, 1, _maximumAhead);
    }
    private BridgeRoutePrediction? _buffer;
    internal void Reset() => _buffer = null;
    internal void Accept(BridgeRoutePrediction prediction) => _buffer = prediction with { Entries = prediction.Entries.Take(_maximumAhead).ToArray() };
    internal bool NeedsRefill(BridgeRuntimeTextObservation anchor)
    {
        if (_buffer is null || _buffer.Anchor.ConnectionId != anchor.ConnectionId) return true;
        if (SamePosition(_buffer.Anchor, anchor)) return false;
        for (var index = 0; index < _buffer.Entries.Count; index++)
            if (Matches(_buffer.Entries[index], anchor)) return _buffer.Entries[index].Confidence == "candidate"
                || index + 1 >= _refillAdvance || index + 1 == _buffer.Entries.Count;
        return true;
    }
    internal bool Contains(BridgeRuntimeTextObservation anchor) => _buffer is not null
        && _buffer.Anchor.ConnectionId == anchor.ConnectionId
        && (SamePosition(_buffer.Anchor, anchor) || _buffer.Entries.Any(entry => Matches(entry, anchor)));

    internal IReadOnlyList<RouteMediaEntry> MediaAt(BridgeRoutePrediction current)
    {
        if (_buffer is null || _buffer.Anchor.ConnectionId != current.Anchor.ConnectionId) return [];
        var advance = SamePosition(_buffer.Anchor, current.Anchor) ? 0 : -1;
        if (advance < 0)
            for (var index = 0; index < _buffer.Entries.Count; index++)
                if (Matches(_buffer.Entries[index], current.Anchor)) { advance = index + 1; break; }
        if (advance < 0) return [];
        // Current resource resolution is refreshed on each real capture. Only
        // the accepted horizon supplies future work; completions cannot extend it.
        return current.Media.Where(item => item.Position == 0)
            .Concat(_buffer.Media.Where(item => item.Position > advance)
                .Select(item => item with { Position = item.Position - advance }))
            .Where(RoutePredictionProtocol.IsValidMedia).Distinct()
            .OrderBy(item => item.Position).Take(RoutePredictionProtocol.MaximumMedia).ToArray();
    }
    private static bool SamePosition(BridgeRuntimeTextObservation left, BridgeRuntimeTextObservation right) =>
        left.ConnectionId == right.ConnectionId && left.Kind == right.Kind && left.Text == right.Text
        && left.Context == right.Context && left.Location == right.Location;
    private static bool Matches(RoutePredictionEntry entry, BridgeRuntimeTextObservation anchor) =>
        entry.Kind == anchor.Kind && TextIdentity.Canonicalize(entry.Text) == TextIdentity.Canonicalize(anchor.Text)
        && TextIdentity.Canonicalize(entry.Context ?? "") == TextIdentity.Canonicalize(anchor.Context)
        && !string.IsNullOrWhiteSpace(entry.NodeId) && entry.NodeId == anchor.Location;
}
