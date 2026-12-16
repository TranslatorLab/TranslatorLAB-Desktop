using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EnCn.LiveTranslator.App;

internal sealed record RoutePredictionEntry(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("context")] string? Context = null,
    [property: JsonPropertyName("node_id")] string? NodeId = null,
    [property: JsonPropertyName("branch_path")] string? BranchPath = null,
    [property: JsonPropertyName("speaker_key")] string? SpeakerKey = null,
    [property: JsonPropertyName("speaker_display")] string? SpeakerDisplay = null,
    [property: JsonPropertyName("confidence")] string Confidence = "static");

internal sealed record BridgeRoutePrediction(
    BridgeRuntimeTextObservation Anchor,
    IReadOnlyList<RoutePredictionEntry> Entries,
    bool Truncated,
    string Reason)
{
    public IReadOnlyList<RouteMediaEntry> Media { get; init; } = [];
    public string Cursor { get; init; } = "";
    public string RequestId { get; init; } = "";
    public int Page { get; init; }

}

internal sealed record RouteMediaEntry(
    [property: JsonPropertyName("assetKey")] string AssetKey,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("nodeId")] string NodeId,
    [property: JsonPropertyName("branchPath")] string BranchPath,
    [property: JsonPropertyName("position")] int Position);

internal static class RoutePredictionProtocol
{
    internal const int MaximumEntries = 128;
    internal const int MaximumBytes = 60_000;
    internal const int MaximumMedia = 96;
    internal const int MaximumCandidateEntries = 6;

    internal static bool TryParse(string? json, BridgeRuntimeTextObservation? anchor,
        out BridgeRoutePrediction prediction)
    {
        prediction = null!;
        if (string.IsNullOrEmpty(json) || !IsValidAnchor(anchor)
            || Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            return false;
        try
        {
            var message = JsonSerializer.Deserialize<Envelope>(json);
            if (message is null || message.Type != "prediction" || message.Version != 1
                || message.AnchorId != anchor!.MessageId || message.AnchorKind != anchor.Kind
                || message.AnchorText != anchor.Text || (message.AnchorContext ?? "") != anchor.Context
                || (message.AnchorLocation ?? "") != anchor.Location
                || message.Entries is null || message.Entries.Count > MaximumEntries
                || !ValidMetadata(message.Reason, 128)
                || !ValidMetadata(message.Cursor, 128) || !ValidMetadata(message.RequestId, 128)
                || message.Page is < 0 or > 512
                || message.Page == 0 && !string.IsNullOrEmpty(message.RequestId)
                || message.Page > 0 && string.IsNullOrEmpty(message.RequestId))
                return false;
            var entries = new List<RoutePredictionEntry>();
            var identities = new HashSet<string>(StringComparer.Ordinal);
            var candidateCount = 0;
            foreach (var entry in message.Entries)
            {
                if (entry is null || entry.Kind is not ("dialogue" or "menu" or "ui" or "name")
                    || string.IsNullOrWhiteSpace(entry.Text) || entry.Text.Length > 50_000
                    || entry.Text.Contains('\0') || !ValidMetadata(entry.Context, 2_048)
                    || !ValidMetadata(entry.NodeId, 256) || !ValidMetadata(entry.BranchPath, 256)
                    || !ValidMetadata(entry.SpeakerKey, 128) || !ValidMetadata(entry.SpeakerDisplay, 256)
                    || entry.Confidence is not ("static" or "candidate")
                    || entry.Confidence == "candidate" && ++candidateCount > MaximumCandidateEntries)
                    return false;
                var identity = string.Join('\u001e', entry.Kind,
                    TranslationCache.IdentityContext(entry.Kind, entry.Context ?? ""), entry.Text);
                if (identities.Add(identity)) entries.Add(entry);
            }
            // Media is optional in the existing v1 text envelope. Invalid media
            // never grants file access and must not disable valid text prediction.
            var media = message.Media is { Count: <= MaximumMedia }
                && message.Media.All(IsValidMedia)
                ? message.Media.Select(item => item!).Distinct().ToArray() : [];
            prediction = new(anchor, entries.ToArray(), message.Truncated, message.Reason ?? "")
            { Media = media, Cursor = message.Cursor ?? "", RequestId = message.RequestId ?? "", Page = message.Page };
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static bool IsValidAnchor(BridgeRuntimeTextObservation? anchor) =>
        anchor is { IsRouteAnchor: true, Kind: "dialogue" or "menu" }
        && !string.IsNullOrWhiteSpace(anchor.MessageId)
        && ValidMetadata(anchor.MessageId, 256)
        && !string.IsNullOrWhiteSpace(anchor.Text)
        && ValidMetadata(anchor.Text, 50_000)
        && !string.IsNullOrWhiteSpace(anchor.Location)
        && ValidMetadata(anchor.Location, 2_048)
        && ValidMetadata(anchor.Context, 2_048)
        && ValidMetadata(anchor.NodeId, 256)
        && ValidMetadata(anchor.BranchPath, 256);

    private static bool ValidMetadata(string? value, int maximumLength) =>
        value is null || value.Length <= maximumLength && !value.Contains('\0');

    internal static bool IsValidMedia(RouteMediaEntry? item) => item is not null
        && item.Kind is "image" or "video" && IsSafeResourcePath(item.Path)
        && item.AssetKey == item.Kind + ":" + item.Path
        && !string.IsNullOrWhiteSpace(item.NodeId) && ValidMetadata(item.NodeId, 256)
        && !string.IsNullOrWhiteSpace(item.BranchPath) && ValidMetadata(item.BranchPath, 256)
        && item.Position is >= 0 and <= RuntimeRouteBufferWindow.MaximumAhead;

    internal static bool IsSafeResourcePath(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= 512 && value == value.Trim() && !value.StartsWith('/')
        && !value.Any(character => char.IsControl(character) || "\\:*?\"<>|".Contains(character))
        && value.Split('/').All(part => part.Length != 0 && part is not "." and not "..");

    private sealed class Envelope
    {
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("anchorId")] public string? AnchorId { get; set; }
        [JsonPropertyName("anchorKind")] public string? AnchorKind { get; set; }
        [JsonPropertyName("anchorText")] public string? AnchorText { get; set; }
        [JsonPropertyName("anchorContext")] public string? AnchorContext { get; set; }
        [JsonPropertyName("anchorLocation")] public string? AnchorLocation { get; set; }
        [JsonPropertyName("entries")] public List<RoutePredictionEntry?>? Entries { get; set; }
        [JsonPropertyName("truncated")] public bool Truncated { get; set; }
        [JsonPropertyName("reason")] public string? Reason { get; set; }
        [JsonPropertyName("media")] public List<RouteMediaEntry?>? Media { get; set; }
        [JsonPropertyName("cursor")] public string? Cursor { get; set; }
        [JsonPropertyName("requestId")] public string? RequestId { get; set; }
        [JsonPropertyName("page")] public int Page { get; set; }
    }
}

internal sealed record RouteContinuationRequest(BridgeRuntimeTextObservation Anchor, string Cursor, string Id, int Page);

internal sealed record RuntimeRouteSnapshot(
    BridgeRuntimeTextObservation Anchor, BridgeRoutePrediction? Prediction, long Revision);

/// <summary>One bounded route, tied to a real capture occurrence, never to text alone.</summary>
internal sealed class RuntimeRoutePredictionInbox
{
    private readonly object _gate = new();
    private RuntimeRouteSnapshot? _current;
    private DateTimeOffset _observedAt;
    private long _revision;
    private long _pendingCaptureRevision;
    private RouteContinuationRequest? _pending;
    private DateTimeOffset _requestedAt;
    private int _attempts;
    private IReadOnlyList<RouteMediaEntry> _media = [];

    internal void CancelContinuation() { lock (_gate) { _pending = null; _attempts = 3; } }
    internal void ResetLanguage()
    {
        lock (_gate)
        {
            _current = null; _pending = null; _media = [];
            _pendingCaptureRevision = 0; _attempts = 0; _revision++;
        }
    }

    internal bool TryContinue(BridgeRoutePrediction page, DateTimeOffset now, out RouteContinuationRequest request)
    {
        request = null!;
        lock (_gate)
        {
            if (_current?.Prediction != page || string.IsNullOrEmpty(page.Cursor) || page.Page >= 512) return false;
            if (_pending is null)
            {
                if (_attempts >= 3) return false;
                _pending = new(page.Anchor, page.Cursor, Guid.NewGuid().ToString("N"), page.Page + 1);
            }
            else if (now - _requestedAt < TimeSpan.FromSeconds(2) || _attempts >= 3) return false;
            request = _pending; _requestedAt = now; _attempts++;
            return true;
        }
    }

    internal void ObserveAnchor(BridgeRuntimeTextObservation anchor, DateTimeOffset now) =>
        ObserveAnchor(anchor, now, pendingCapture: false);

    internal long ObservePendingAnchor(BridgeRuntimeTextObservation anchor, DateTimeOffset now) =>
        ObserveAnchor(anchor, now, pendingCapture: true);

    private long ObserveAnchor(BridgeRuntimeTextObservation anchor, DateTimeOffset now, bool pendingCapture)
    {
        if (!anchor.IsRouteAnchor) return 0;
        lock (_gate)
        {
            _current = new(anchor, null, ++_revision);
            _pendingCaptureRevision = pendingCapture ? _revision : 0;
            _observedAt = now; _pending = null; _attempts = 0; _media = [];
            return _pendingCaptureRevision;
        }
    }

    internal void CompleteCapture(long revision)
    {
        lock (_gate)
            if (_pendingCaptureRevision == revision) _pendingCaptureRevision = 0;
    }

    internal void CancelPendingCapture() { lock (_gate) _pendingCaptureRevision = 0; }

    internal bool Offer(BridgeRoutePrediction prediction)
    {
        lock (_gate)
        {
            if (_current is null || _current.Anchor != prediction.Anchor) return false;
            if (_current.Prediction is null)
            {
                if (prediction.Page != 0 || prediction.RequestId.Length > 0) return false;
                _media = prediction.Media;
            }
            else if (_pending is null || prediction.Page != _pending.Page
                || prediction.RequestId != _pending.Id) return false;
            _pending = null; _attempts = 0;
            _current = new(_current.Anchor, prediction.Page == 0 ? prediction : prediction with { Media = _media }, ++_revision);
            return true;
        }
    }

    internal RuntimeRouteSnapshot? Match(
        IEnumerable<TranslationRuntime.RuntimeProgressEntry> currentScreen, DateTimeOffset now) =>
        Match(currentScreen, now, out _);

    internal RuntimeRouteSnapshot? Match(
        IEnumerable<TranslationRuntime.RuntimeProgressEntry> currentScreen, DateTimeOffset now,
        out bool awaitingCaptureDrain)
    {
        lock (_gate)
        {
            awaitingCaptureDrain = false;
            if (_current is null) return null;
            var expired = now - _observedAt > TimeSpan.FromSeconds(1);
            // Even an arrived prediction must not indefinitely retain this
            // guard if its corresponding progress is lost or discarded.
            if (expired) _pendingCaptureRevision = 0;
            var anchor = _current.Anchor;
            var matches = currentScreen.Any(item => item.Kind == anchor.Kind
                && TextIdentity.Canonicalize(item.Text) == TextIdentity.Canonicalize(anchor.Text)
                && TextIdentity.Canonicalize(item.Context) == TextIdentity.Canonicalize(anchor.Context)
                && TextIdentity.Canonicalize(item.Location) == TextIdentity.Canonicalize(anchor.Location));
            // A capture may replace the inbox after the monitor has drained
            // progress. Only that still-undrained capture makes its old screen
            // stale; a drained-but-overridden row is a real route mismatch.
            awaitingCaptureDrain = !matches && _pendingCaptureRevision != 0;
            return matches && !(_current.Prediction is null && expired) ? _current : null;
        }
    }
}

/// <summary>Coalesces wakeups without accumulating waits when a request finishes first.</summary>
internal sealed class RuntimeProgressSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource _signal = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task WaitTask { get { lock (_gate) return _signal.Task; } }
    internal void Notify() { lock (_gate) _signal.TrySetResult(); }
    internal void BeginDrain() { lock (_gate) if (_signal.Task.IsCompleted) _signal = NewSignal(); }
}
