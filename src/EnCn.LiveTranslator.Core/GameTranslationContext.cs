using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EnCn.LiveTranslator.Shared;

namespace EnCn.LiveTranslator.App;

/// <summary>Visible source references, separate from cache identity and executable game code.</summary>
internal sealed record GameTranslationContext(
    [property: JsonPropertyName("previous")] string Previous = "",
    [property: JsonPropertyName("speaker")] string Speaker = "",
    [property: JsonPropertyName("terms")] string Terms = "",
    [property: JsonPropertyName("kind")] string Kind = "dialogue",
    [property: JsonPropertyName("following")] string Following = "",
    [property: JsonPropertyName("related")] string Related = "",
    [property: JsonPropertyName("utterance")] string Utterance = "",
    [property: JsonPropertyName("native_language"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NativeLanguage = null)
{
    internal const int HistoryLines = 8;
    internal const int HistoryCharacters = 2048;
    internal const int LineCharacters = 240;
    internal const int TermCharacters = 384;
    internal const int RelatedCharacters = 768;
    internal const int UtteranceCharacters = 800;

    internal static string Visible(string? value, int limit)
    {
        if (string.IsNullOrEmpty(value) || limit <= 0) return "";
        var protectedText = RenPyTextProtector.Protect(value);
        var text = protectedText.PlaceholderPrefix.Length == 0 ? protectedText.Text
            : Regex.Replace(protectedText.Text, Regex.Escape(protectedText.PlaceholderPrefix) + "[0-9]+__", " ");
        text = Regex.Replace(text, @"\s+", " ").Replace('\0', ' ').Trim();
        if (text.Length <= limit) return text;
        if (char.IsHighSurrogate(text[limit - 1])) limit--;
        return text[..limit];
    }

    internal static string Line(string text, string? speaker)
    {
        var label = Visible(speaker, 64);
        return Visible((label.Length > 0 ? label + ": " : "") + text, LineCharacters);
    }
    internal static string PreviousLines(IEnumerable<string> lines) =>
        string.Join('\n', lines.TakeLast(HistoryLines).Select(line => Visible(line, LineCharacters))
            .Where(line => line.Length > 0));
    internal static string RelatedLines(IEnumerable<string> lines)
    {
        var result = new List<string>();
        var length = 0;
        foreach (var line in lines.Take(8))
        {
            var text = Visible(line, 120);
            if (text.Length == 0 || length + text.Length + result.Count > RelatedCharacters) continue;
            result.Add(text); length += text.Length;
        }
        return string.Join('\n', result);
    }
}

/// <summary>Actual playback and accepted reachable routes supply context; never physical file order.</summary>
internal sealed class GameTranslationContextStore
{
    private const int Capacity = 512;
    private readonly object _gate = new();
    private readonly Dictionary<string, GameTranslationContext> _contexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _observed = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly List<string> _recent = [];
    private readonly List<string> _predictedTail = [];
    private readonly List<(string Key, string Text, string Kind)> _related = [];
    private readonly HashSet<string> _visited = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pageUtterances = new(StringComparer.Ordinal);
    private string _connection = "";
    private string _anchor = "";
    private string _anchorId = "";
    private long _screenRevision;
    private int _predictionPage = -1;
    private string _messagePage = "";
    private string _messagePagePrevious = "";
    private string _messagePageRecentLine = "";
    private long _messagePageRevision;

    internal void ResetLanguage()
    {
        lock (_gate)
        {
            _contexts.Clear(); _observed.Clear(); _order.Clear(); _recent.Clear();
            _predictedTail.Clear(); _related.Clear(); _visited.Clear(); _pageUtterances.Clear();
            _anchor = ""; _anchorId = ""; _predictionPage = -1; _screenRevision++;
            _messagePage = ""; _messagePageRevision = 0;
            _messagePagePrevious = ""; _messagePageRecentLine = "";
        }
    }

    internal void ClearPlaybackHistory(bool retainCurrent)
    {
        lock (_gate)
        {
            _recent.Clear(); _predictedTail.Clear(); _related.Clear(); _visited.Clear();
            _messagePagePrevious = ""; _messagePageRecentLine = "";
            foreach (var key in _contexts.Keys.ToArray())
                _contexts[key] = _contexts[key] with { Previous = "", Following = "", Related = "" };
            if (retainCurrent && _contexts.TryGetValue(_anchor, out var current) && current.Kind == "dialogue")
            {
                var line = GameTranslationContext.Line(current.Utterance, current.Speaker);
                Append(_recent, line);
                if (_pageUtterances.Contains(_anchor)) _messagePageRecentLine = line;
            }
            _predictionPage = -1;
            _screenRevision++;
        }
    }

    internal void Observe(BridgeRuntimeTextObservation observation)
    {
        if (observation.Kind is not ("dialogue" or "menu" or "ui")) return;
        lock (_gate)
        {
            if (_connection != observation.ConnectionId)
            {
                _contexts.Clear(); _observed.Clear(); _order.Clear(); _recent.Clear();
                _predictedTail.Clear(); _related.Clear(); _visited.Clear(); _anchor = ""; _anchorId = "";
                _connection = observation.ConnectionId; _predictionPage = -1; _screenRevision++;
                _pageUtterances.Clear(); _messagePage = ""; _messagePageRevision = 0;
                _messagePagePrevious = ""; _messagePageRecentLine = "";
            }
            var key = Key(observation.Kind, observation.Text, observation.Location);
            var routeAnchor = observation.IsRouteAnchor && (observation.Kind is "dialogue" or "menu");
            if (routeAnchor && (key != _anchor || observation.MessageId != _anchorId))
            {
                // Revisiting an actual node discards the abandoned future history.
                if (_visited.Contains(key)) { _recent.Clear(); _related.Clear(); _screenRevision++; }
                if (observation.Kind == "dialogue") { _related.Clear(); _screenRevision++; }
                _anchor = key; _anchorId = observation.MessageId;
                _visited.Add(key); _predictionPage = -1; _predictedTail.Clear();
                Remember(key, new(GameTranslationContext.PreviousLines(_recent),
                    GameTranslationContext.Visible(observation.SpeakerDisplay, 64), Kind: observation.Kind,
                    Utterance: GameTranslationContext.Visible(observation.Text, GameTranslationContext.UtteranceCharacters)), true);
                if (observation.Kind == "dialogue") Append(_recent, GameTranslationContext.Line(observation.Text, observation.SpeakerDisplay));
            }
            else if (!_observed.TryGetValue(key, out var revision) || revision != _screenRevision)
                Remember(key, new(GameTranslationContext.PreviousLines(_recent),
                    GameTranslationContext.Visible(observation.SpeakerDisplay, 64), Kind: observation.Kind,
                    Utterance: GameTranslationContext.Visible(observation.Text, GameTranslationContext.UtteranceCharacters)), true);

            if (!string.IsNullOrWhiteSpace(observation.NodeId) && observation.NodeId != observation.Location)
                Remember(Key(observation.Kind, observation.Text, observation.NodeId), _contexts[key], true);
            if ((observation.Kind == "menu" || observation.Kind == "ui"
                    && !CommonGameUiTranslations.EnglishToSimplifiedChinese.ContainsKey(observation.Text))
                && !_related.Any(row => row.Key == key))
            {
                _related.Add((key, observation.Text, observation.Kind));
                if (_related.Count(row => row.Kind == observation.Kind) > 8)
                    _related.RemoveAt(_related.FindIndex(row => row.Kind == observation.Kind));
            }
        }
    }

    internal void ObserveScreen(BridgeRuntimeScreenObservation screen)
    {
        if (!screen.ScreenId.StartsWith("rpgm:", StringComparison.Ordinal)
            || screen.ScreenRevision <= 0) return;
        lock (_gate)
        {
            if (_connection != screen.ConnectionId)
            {
                _contexts.Clear(); _observed.Clear(); _order.Clear(); _recent.Clear();
                _predictedTail.Clear(); _related.Clear(); _visited.Clear(); _pageUtterances.Clear();
                _anchor = ""; _anchorId = ""; _predictionPage = -1;
                _messagePage = ""; _messagePageRevision = 0; _messagePageRecentLine = "";
                _connection = screen.ConnectionId;
            }
            if (screen.ScreenRevision <= _messagePageRevision) return;
            _messagePageRevision = screen.ScreenRevision;
            var newPage = _messagePage != screen.ScreenId;
            _messagePage = screen.ScreenId;
            _screenRevision++;
            _predictedTail.Clear(); _predictionPage = -1; _related.Clear();
            var rows = screen.Entries;
            var dialogue = rows.Where(row => row.Kind == "dialogue").ToArray();
            var first = dialogue.FirstOrDefault();
            if (newPage)
            {
                if (first is not null && _visited.Contains(Key(first.Kind, first.Text, first.Location)))
                    _recent.Clear();
                _messagePagePrevious = GameTranslationContext.PreviousLines(_recent);
                _messagePageRecentLine = "";
            }
            var whole = string.Join(" ", dialogue.Select(row => row.Text));
            var speaker = first?.SpeakerDisplay ?? "";
            if (first is not null)
            {
                _anchor = Key(first.Kind, first.Text, first.Location); _anchorId = screen.ScreenId;
                _visited.Add(_anchor);
            }
            else if (rows.Count == 0) { _anchor = ""; _anchorId = ""; }
            for (var index = 0; index < rows.Count; index++)
            {
                var row = rows[index];
                if (row.Kind is not ("dialogue" or "menu" or "ui")) continue;
                var key = Key(row.Kind, row.Text, row.Location);
                // References describe the actual displayed page, while the
                // request and cache retain the original individual line.
                var utterance = row.Kind == "dialogue" ? whole : row.Text;
                if (utterance.Length > GameTranslationContext.UtteranceCharacters)
                    utterance = string.Join(" ", rows.Skip(Math.Max(0, index - 1)).Take(3)
                        .Where(other => other.Kind == row.Kind).Select(other =>
                            GameTranslationContext.Visible(other.Text, other == row ? 540 : 120)));
                var context = new GameTranslationContext(_messagePagePrevious,
                    GameTranslationContext.Visible(row.SpeakerDisplay.Length > 0 ? row.SpeakerDisplay : speaker, 64),
                    Kind: row.Kind,
                    Following: GameTranslationContext.RelatedLines(rows.Skip(index + 1)
                        .Where(other => other.Kind == "dialogue").Take(2).Select(other => other.Text)),
                    Related: GameTranslationContext.RelatedLines(rows.Where(other => other != row
                        && other.Kind == "menu").Select(other => other.Text)),
                    Utterance: GameTranslationContext.Visible(utterance, GameTranslationContext.UtteranceCharacters));
                Remember(key, context, true, row.Kind == "dialogue");
                if (!string.IsNullOrWhiteSpace(row.NodeId) && row.NodeId != row.Location)
                    Remember(Key(row.Kind, row.Text, row.BranchPath.Length > 0
                        ? ScopedCatalogNode(row.NodeId, row.BranchPath) : row.NodeId),
                        context, true, row.Kind == "dialogue");
                if (row.Kind is "menu" or "ui") _related.Add((key, row.Text, row.Kind));
            }
            if (whole.Length > 0)
            {
                var line = GameTranslationContext.Line(whole, speaker);
                if (_messagePageRecentLine.Length > 0 && _recent.LastOrDefault() == _messagePageRecentLine)
                    _recent[^1] = line;
                else Append(_recent, line);
                _messagePageRecentLine = line;
            }
        }
    }

    internal void Observe(BridgeRoutePrediction prediction)
    {
        lock (_gate)
        {
            if (prediction.Anchor.ConnectionId != _connection
                || prediction.Anchor.MessageId != _anchorId
                || Key(prediction.Anchor.Kind, prediction.Anchor.Text, prediction.Anchor.Location) != _anchor
                || prediction.Page > 0 && prediction.Page != _predictionPage + 1) return;
            var previous = (prediction.Page == 0 ? _recent : _predictedTail).ToList();
            var entries = prediction.Entries;
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                // Alternate paths are not earlier conversation on this route.
                if (entry.Confidence != "static") break;
                if (entry.Kind is not ("dialogue" or "menu" or "ui") || string.IsNullOrWhiteSpace(entry.NodeId)) continue;
                var following = entries.Skip(index + 1).TakeWhile(row => row.Confidence == "static" && row.Kind == "dialogue")
                    .Take(2).Select(row => GameTranslationContext.Line(row.Text, row.SpeakerDisplay));
                var related = entry.Kind == "menu" ? entries.Where(row => row.Kind == "menu"
                    && MenuGroup(row.NodeId) == MenuGroup(entry.NodeId) && row.NodeId != entry.NodeId).Select(row => row.Text) : [];
                Remember(Key(entry.Kind, entry.Text, entry.NodeId), new(GameTranslationContext.PreviousLines(previous),
                    GameTranslationContext.Visible(entry.SpeakerDisplay, 64), Kind: entry.Kind,
                    Following: string.Join('\n', following), Related: GameTranslationContext.RelatedLines(related)), false);
                if (entry.Kind == "dialogue") Append(previous, GameTranslationContext.Line(entry.Text, entry.SpeakerDisplay));
            }
            _predictionPage = prediction.Page;
            _predictedTail.Clear(); _predictedTail.AddRange(previous);
        }
    }

    internal GameTranslationContext Resolve(TranslationRequestItem item)
    {
        lock (_gate)
        {
            var key = Key(item.Kind, item.Text, item.NodeId);
            _contexts.TryGetValue(key, out var context);
            // A queued lookahead owner keeps its catalog node when promoted.
            // Only an exact, source-scoped alias verified from the actual page
            // may replace its forecast references; same-text guesses cannot.
            if (item.NodeId.StartsWith("focused-catalog:", StringComparison.Ordinal)
                && item.BranchPath.Length > 0)
            {
                var alias = Key(item.Kind, item.Text,
                    ScopedCatalogNode(item.NodeId["focused-catalog:".Length..], item.BranchPath));
                if (_contexts.TryGetValue(alias, out var pageContext)) { key = alias; context = pageContext; }
            }
            var speaker = GameTranslationContext.Visible(item.SpeakerDisplay, 64);
            var related = context?.Related ?? "";
            if (item.Kind is "menu" or "ui" && _observed.TryGetValue(key, out var revision) && revision == _screenRevision)
                related = GameTranslationContext.RelatedLines(_related.Where(row => row.Key != key
                    && (item.Kind != "menu" || row.Kind == "menu")).Select(row => row.Text));
            return (context ?? new()) with { Kind = item.Kind,
                Speaker = speaker.Length > 0 ? speaker : context?.Speaker ?? "", Related = related,
                Utterance = _pageUtterances.Contains(key) && context is not null ? context.Utterance
                    : GameTranslationContext.Visible(item.Text, GameTranslationContext.UtteranceCharacters) };
        }
    }

    private void Remember(string key, GameTranslationContext context, bool observed, bool pageUtterance = false)
    {
        // Real observations replace forecasts, even when their history differs.
        if (!observed && _observed.ContainsKey(key)) return;
        if (!_contexts.ContainsKey(key)) _order.Enqueue(key);
        _contexts[key] = context;
        if (pageUtterance) _pageUtterances.Add(key); else _pageUtterances.Remove(key);
        if (observed) _observed[key] = _screenRevision;
        while (_order.Count > Capacity)
        {
            var removed = _order.Dequeue();
            // Hundreds of forecast lines must not evict the actual sentence
            // whose failed request may still need its original preceding text.
            if (removed == _anchor) { _order.Enqueue(removed); continue; }
            _contexts.Remove(removed); _observed.Remove(removed); _visited.Remove(removed); _pageUtterances.Remove(removed);
        }
    }
    private static void Append(List<string> rows, string text)
    {
        rows.Add(text);
        if (rows.Count > GameTranslationContext.HistoryLines) rows.RemoveAt(0);
    }
    private static string MenuGroup(string? node) => (node ?? "").Split("#menu:", StringSplitOptions.None)[0];
    private static string ScopedCatalogNode(string node, string source) =>
        "rpgm-catalog:" + TextIdentity.Canonicalize(source).Replace('\\', '/') + '\u001d' + node;
    private static string Key(string kind, string text, string? node)
    {
        node ??= "";
        foreach (var prefix in new[] { "runtime-template:", "focused-catalog:" })
            if (node.StartsWith(prefix, StringComparison.Ordinal)) node = node[prefix.Length..];
        var source = TextIdentity.Canonicalize(text);
        source = RuntimeTextSource.Normalize(kind, source);
        return string.Join('\u001e', kind, source, node);
    }
}
