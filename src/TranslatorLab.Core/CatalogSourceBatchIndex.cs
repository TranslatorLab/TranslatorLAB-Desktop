using System.Globalization;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed record CatalogPositionedEntry(int Ordinal, CatalogEntry Entry);

internal sealed class CatalogSourceBatch
{
    public CatalogSourceBatch(
        string source,
        IReadOnlyList<CatalogPositionedEntry> positionedEntries)
    {
        Source = source;
        PositionedEntries = positionedEntries;
        Entries = positionedEntries.Select(static value => value.Entry).ToArray();
    }

    public string Source { get; }
    public IReadOnlyList<CatalogPositionedEntry> PositionedEntries { get; }
    public IReadOnlyList<CatalogEntry> Entries { get; }
}

internal sealed record CatalogSourceAnchor(
    CatalogSourceBatch Batch,
    int Ordinal,
    bool SourceResolvedFromLocation);

internal sealed record CatalogSourceWindow(
    CatalogSourceBatch Batch,
    int StartOrdinal,
    int EndOrdinalExclusive,
    IReadOnlyList<CatalogPositionedEntry> Entries);

/// <summary>
/// Resolves current-screen progress to one unambiguous catalog source and a
/// stable zero-based ordinal within that source. Runtime hints are matched only
/// against locations already present in the read-only catalog; no
/// bridge-supplied value is ever opened as a filesystem path.
/// </summary>
internal sealed class CatalogSourceBatchIndex
{
    private readonly record struct IndexedEntry(CatalogEntry Entry, int OriginalIndex);

    private readonly record struct RpgMakerRuntimePosition(
        string CommandNode,
        string? ExactNode);

    private readonly record struct SourceOrderKey(
        int Kind,
        long Major,
        long Secondary,
        long Tertiary,
        long Quaternary,
        long Quinary,
        int OriginalIndex) : IComparable<SourceOrderKey>
    {
        public int CompareTo(SourceOrderKey other)
        {
            var kind = Kind.CompareTo(other.Kind);
            if (kind != 0)
            {
                return kind;
            }

            var major = Major.CompareTo(other.Major);
            if (major != 0)
            {
                return major;
            }

            var secondary = Secondary.CompareTo(other.Secondary);
            if (secondary != 0)
            {
                return secondary;
            }

            var tertiary = Tertiary.CompareTo(other.Tertiary);
            if (tertiary != 0)
            {
                return tertiary;
            }

            var quaternary = Quaternary.CompareTo(other.Quaternary);
            if (quaternary != 0)
            {
                return quaternary;
            }

            var quinary = Quinary.CompareTo(other.Quinary);
            return quinary != 0
                ? quinary
                : OriginalIndex.CompareTo(other.OriginalIndex);
        }
    }

    private readonly Dictionary<string, CatalogSourceBatch> _batchesBySource;
    private readonly Dictionary<string, string?> _sourceByExactText;
    private readonly Dictionary<(string Kind, string Text), string?> _sourceByKindAndExactText;
    private readonly Dictionary<string, HashSet<string>> _sourcesByLogicalLocation;
    private readonly Dictionary<(string Source, int Header), List<CatalogPositionedEntry>> _choices = [];

    internal IReadOnlyCollection<CatalogSourceBatch> Sources => _batchesBySource.Values;

    public CatalogSourceBatchIndex(IEnumerable<CatalogEntry> entries) : this(entries, default) { }

    internal CatalogSourceBatchIndex(IEnumerable<CatalogEntry> entries, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(entries);
        token.ThrowIfCancellationRequested();
        // Keep the original first source spelling and occurrence index. Avoid
        // staging a second array of all rows before partitioning by source.
        var buckets = new Dictionary<string,List<IndexedEntry>>(StringComparer.OrdinalIgnoreCase);
        List<IndexedEntry>? bucket = null;
        string? previousSource = null;
        int ordinal = 0, usable = 0;
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            int original = ordinal++;
            var text = TextIdentity.Canonicalize(entry.Text);
            if (text.Length == 0) continue;
            if (entry.Source != previousSource || previousSource == null)
            {
                previousSource = entry.Source;
                bucket = null;
                if (!IsCatalogFileSource(entry.Source)) continue;
                if (!buckets.TryGetValue(entry.Source, out bucket))
                    buckets.Add(entry.Source, bucket = []);
            }
            if (bucket == null) continue;
            var kind = NormalizeKind(entry.Kind);
            var row = entry.Context == string.Empty && text == entry.Text && kind == entry.Kind
                ? entry : entry with { Kind = kind, Text = text, Context = string.Empty };
            bucket.Add(new(row, original));
            usable++;
        }

        var capacity = CatalogCachePlan.Current.Capacity(usable, 192);
        _batchesBySource = new(buckets.Count, StringComparer.OrdinalIgnoreCase);
        _sourceByExactText = new(capacity, StringComparer.Ordinal);
        _sourceByKindAndExactText = new(capacity);
        _sourcesByLogicalLocation = new(StringComparer.OrdinalIgnoreCase);

        foreach (var group in buckets.Values)
        {
            token.ThrowIfCancellationRequested();
            var source = group[0].Entry.Source;
            var ordered = group
                .OrderBy(static value => CreateSourceOrderKey(value.Entry.Node, value.OriginalIndex))
                .Select(static (value, ordinal) => new CatalogPositionedEntry(
                    ordinal,
                    value.Entry))
                .ToArray();
            var batch = new CatalogSourceBatch(source, ordered);
            _batchesBySource[source] = batch;
            foreach (var positioned in ordered)
            {
                token.ThrowIfCancellationRequested();
                AddUniqueSource(_sourceByExactText, positioned.Entry.Text, source);
                AddUniqueSource(
                    _sourceByKindAndExactText,
                    (positioned.Entry.Kind, positioned.Entry.Text),
                    source);
                if (positioned.Entry is { Kind: "menu", ChoiceMenu: > 0 } choice
                    && TryNodeLine(choice.Node, out var line) && line >= choice.ChoiceMenu)
                {
                    var key = (source, choice.ChoiceMenu);
                    if (!_choices.TryGetValue(key, out var groupChoices))
                        _choices.Add(key, groupChoices = []);
                    groupChoices.Add(positioned);
                }
            }

            if (TryCatalogLogicalLocation(source, out var logicalLocation))
            {
                if (!_sourcesByLogicalLocation.TryGetValue(logicalLocation, out var sources))
                {
                    sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _sourcesByLogicalLocation[logicalLocation] = sources;
                }

                sources.Add(source);
            }
        }
    }

    internal int SourceCount => _batchesBySource.Count;

    internal bool TryResolveAnchor(
        string kind,
        string sourceText,
        string? locationHint,
        out CatalogSourceAnchor anchor)
    {
        var canonical = TextIdentity.Canonicalize(sourceText ?? string.Empty);
        var normalizedKind = NormalizeKind(kind);
        if (TryRenPyTuple(locationHint, out var path, out var line, out var menu))
        {
            if (menu.Length > 0)
                return TryResolveMenuHeader(path, line, menu.Equals("narration", StringComparison.OrdinalIgnoreCase),
                    normalizedKind, canonical, out anchor);
            locationHint = path + ":" + line.ToString(CultureInfo.InvariantCulture);
        }
        var sourceFromLocation = TryResolveHint(locationHint, out var source, normalizedKind, canonical);
        if (!sourceFromLocation
            && !TryResolveUniqueTextSource(normalizedKind, canonical, out source))
        {
            anchor = null!;
            return false;
        }

        if (!_batchesBySource.TryGetValue(source, out var batch))
        {
            anchor = null!;
            return false;
        }

        int? runtimeLine = null;
        RpgMakerRuntimePosition? rpgMakerPosition = null;
        if (sourceFromLocation)
        {
            TryRuntimeLogicalLocation(locationHint, out _, out runtimeLine, out rpgMakerPosition);
        }
        if (TryResolveOrdinal(
                batch,
                normalizedKind,
                canonical,
                runtimeLine,
                rpgMakerPosition,
                out var ordinal))
        {
            anchor = new CatalogSourceAnchor(batch, ordinal, sourceFromLocation);
            return true;
        }

        anchor = null!;
        return false;
    }

    // The bridge appends Ren'Py's (filename, timestamp, serial) node name to
    // the actual file:line. The timestamp is not a second source position.
    private static readonly Regex RenPyTuple = new(
        @"\A(?:renpy:)?(?<file>[^:#!\r\n]+\.rpyc?):(?<line>[1-9][0-9]*):" +
        @"(?<name>[^:#!\r\n]+\.rpyc?):[1-9][0-9]{9}:[0-9]+(?:#(?:say|menu:(?<menu>narration|[0-9]+)))?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static bool TryRenPyTuple(string? hint, out string path, out int line, out string menu)
    {
        path = menu = string.Empty;
        line = 0;
        if (hint == null || hint.IndexOf(".rpy", StringComparison.OrdinalIgnoreCase) ==
            hint.LastIndexOf(".rpy", StringComparison.OrdinalIgnoreCase)) return false;
        var match = RenPyTuple.Match(hint.Replace('\\', '/'));
        if (!match.Success || !int.TryParse(match.Groups["line"].ValueSpan, NumberStyles.None,
                CultureInfo.InvariantCulture, out line)) return false;
        var file = match.Groups["file"].Value;
        var name = match.Groups["name"].Value;
        if (!Relative(file) || !Relative(name) || !TryNormalizeRenPyLocation(file, out path)
            || !TryNormalizeRenPyLocation(name, out var second)
            || !path.Equals(second, StringComparison.OrdinalIgnoreCase)) return false;
        menu = match.Groups["menu"].Value;
        return true;

        static bool Relative(string value) => !value.StartsWith('.') &&
            value.Split('/').All(segment => segment is not ("" or "." or ".."));
    }

    private bool TryResolveMenuHeader(string path, int line, bool narration, string kind, string text,
        out CatalogSourceAnchor anchor)
    {
        anchor = null!;
        if (kind != (narration ? "dialogue" : "menu") || text.Length == 0
            || !_sourcesByLogicalLocation.TryGetValue(path, out var sources)) return false;
        // A menu's runtime line is its header, not the caption line. The
        // displayed order is unreliable, so require one exact occurrence.
        CatalogSourceAnchor? found = null;
        foreach (var source in sources)
        {
            if (!_choices.TryGetValue((source, line), out var choices)) continue;
            var batch = _batchesBySource[source];
            if (narration)
            {
                // A prompt has no ChoiceMenu of its own. Only accept a
                // single line directly after the header in the same branch
                // as the first choice, with no other catalog row between.
                var first = choices[0];
                if (first.Ordinal == 0 || first.Entry.ChoiceFlow <= 0 || first.Entry.StoryChapter <= 0) continue;
                var prompt = batch.Entries[first.Ordinal - 1];
                if (prompt.Kind != kind || prompt.Text != text || prompt.ChoiceFlow != first.Entry.ChoiceFlow
                    || prompt.StoryChapter != first.Entry.StoryChapter || !TryNodeLine(prompt.Node, out var number)
                    || number - 1 != line || AtLine(batch, number).Skip(1).Any()) continue;
                if (found != null) return false;
                found = new(batch, first.Ordinal - 1, true);
                continue;
            }
            foreach (var choice in choices)
            {
                if (choice.Entry.Text != text) continue;
                if (found != null) return false;
                found = new(batch, choice.Ordinal, true);
            }
        }
        if (found == null) return false;
        anchor = found;
        return true;
    }

    internal CatalogSourceWindow CreateUniqueWindow(
        CatalogSourceBatch batch,
        int startOrdinal,
        int maximumUniqueTexts,
        int? endOrdinalExclusive = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (maximumUniqueTexts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumUniqueTexts));
        }

        var end = Math.Clamp(endOrdinalExclusive ?? batch.PositionedEntries.Count,
            0, batch.PositionedEntries.Count);
        var start = Math.Clamp(startOrdinal, 0, end);
        var selected = new List<CatalogPositionedEntry>(maximumUniqueTexts);
        var seen = new HashSet<(string Kind, string Text)>();
        var cursor = start;
        while (cursor < end
               && selected.Count < maximumUniqueTexts)
        {
            var positioned = batch.PositionedEntries[cursor++];
            if (seen.Add((positioned.Entry.Kind, positioned.Entry.Text)))
            {
                selected.Add(positioned);
            }
        }

        return new CatalogSourceWindow(batch, start, cursor, selected);
    }

    internal static int GetPredictionScopeEnd(CatalogSourceBatch batch, int anchorOrdinal)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var count = batch.PositionedEntries.Count;
        var start = Math.Clamp(anchorOrdinal, 0, count);
        if (start == count || !TryCreateRpgMakerSourceOrderKey(
                batch.PositionedEntries[start].Entry.Node, start, out var anchorOrder))
        {
            return count;
        }

        var end = start + 1;
        while (end < count
               && TryCreateRpgMakerSourceOrderKey(
                   batch.PositionedEntries[end].Entry.Node, end, out var nextOrder)
               && SameRpgMakerScope(anchorOrder, nextOrder))
        {
            end++;
        }
        return end;
    }

    private static bool SameRpgMakerScope(SourceOrderKey left, SourceOrderKey right) =>
        left.Major == right.Major && left.Secondary == right.Secondary;

    // Compatibility helper retained for callers that need only a safe source.
    internal bool TryResolve(
        string sourceText,
        string? locationHint,
        out CatalogSourceBatch batch)
    {
        if (TryResolveHint(locationHint, out var hintedSource)
            && _batchesBySource.TryGetValue(hintedSource, out batch!))
        {
            return true;
        }

        var canonical = TextIdentity.Canonicalize(sourceText ?? string.Empty);
        if (canonical.Length > 0
            && _sourceByExactText.TryGetValue(canonical, out var exactSource)
            && exactSource is not null
            && _batchesBySource.TryGetValue(exactSource, out batch!))
        {
            return true;
        }

        batch = null!;
        return false;
    }

    // CreateSourceOrderKey puts numbered nodes first in ascending order.
    // Do not walk an entire chapter for each line of live dialogue.
    private static IEnumerable<CatalogPositionedEntry> AtLine(CatalogSourceBatch batch, int line)
    {
        var rows = batch.PositionedEntries;
        int lo = 0, hi = rows.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (TryNodeLine(rows[mid].Entry.Node, out var value) && value < line) lo = mid + 1;
            else hi = mid;
        }
        while (lo < rows.Count && TryNodeLine(rows[lo].Entry.Node, out var number) && number == line)
            yield return rows[lo++];
    }

    private static bool TryResolveOrdinal(
        CatalogSourceBatch batch,
        string kind,
        string text,
        int? runtimeLine,
        RpgMakerRuntimePosition? rpgMakerPosition,
        out int ordinal)
    {
        if (rpgMakerPosition is { } runtimePosition)
        {
            // A known event/page cursor must never fall through to a matching
            // sentence in some other event when its own occurrence is absent.
            return TryResolveRpgMakerOrdinal(
                batch,
                kind,
                text,
                runtimePosition,
                out ordinal);
        }

        if (runtimeLine is { } currentLine)
        {
            var atLine = AtLine(batch, currentLine).Where(value => value.Entry.Kind == kind).ToArray();
            var exactAtLine = atLine.Where(value =>
                string.Equals(value.Entry.Text, text, StringComparison.Ordinal)).ToArray();
            if (exactAtLine.Length == 1 || atLine.Length == 1)
            {
                ordinal = (exactAtLine.Length == 1 ? exactAtLine[0] : atLine[0]).Ordinal;
                return true;
            }
            if (atLine.Length > 1)
            {
                ordinal = -1;
                return false;
            }
        }

        var kindMatches = batch.PositionedEntries
            .Where(value => string.Equals(value.Entry.Kind, kind, StringComparison.Ordinal)
                            && string.Equals(value.Entry.Text, text, StringComparison.Ordinal))
            .ToArray();
        if (kindMatches.Length > 0)
        {
            return TrySelectUnambiguousOrdinal(kindMatches, runtimeLine, out ordinal);
        }

        var textMatches = batch.PositionedEntries
            .Where(value => string.Equals(value.Entry.Text, text, StringComparison.Ordinal))
            .ToArray();
        if (textMatches.Length > 0)
        {
            return TrySelectUnambiguousOrdinal(textMatches, runtimeLine, out ordinal);
        }

        if (runtimeLine is { } line)
        {
            var lineMatches = AtLine(batch, line).ToArray();
            if (lineMatches.Length == 1)
            {
                ordinal = lineMatches[0].Ordinal;
                return true;
            }
        }

        ordinal = -1;
        return false;
    }

    private static bool TryResolveRpgMakerOrdinal(
        CatalogSourceBatch batch,
        string kind,
        string text,
        RpgMakerRuntimePosition runtimePosition,
        out int ordinal)
    {
        var exactKindMatches = batch.PositionedEntries
            .Where(value => string.Equals(value.Entry.Kind, kind, StringComparison.Ordinal)
                            && string.Equals(value.Entry.Text, text, StringComparison.Ordinal)
                            && MatchesRpgMakerRuntimeNode(value.Entry.Node, runtimePosition))
            .ToArray();
        if (exactKindMatches.Length == 1)
        {
            ordinal = exactKindMatches[0].Ordinal;
            return true;
        }

        if (exactKindMatches.Length > 1)
        {
            ordinal = -1;
            return false;
        }

        var exactTextMatches = batch.PositionedEntries
            .Where(value => string.Equals(value.Entry.Text, text, StringComparison.Ordinal)
                            && MatchesRpgMakerRuntimeNode(value.Entry.Node, runtimePosition))
            .ToArray();
        if (exactTextMatches.Length == 1)
        {
            ordinal = exactTextMatches[0].Ordinal;
            return true;
        }

        if (exactTextMatches.Length > 1)
        {
            ordinal = -1;
            return false;
        }

        if (!TryCreateRpgMakerSourceOrderKey(
                runtimePosition.CommandNode,
                originalIndex: -1,
                out var runtimeOrder))
        {
            ordinal = -1;
            return false;
        }

        foreach (var positioned in batch.PositionedEntries)
        {
            if (!TryCreateRpgMakerSourceOrderKey(
                    positioned.Entry.Node,
                    positioned.Ordinal,
                    out var entryOrder)
                || !SameRpgMakerScope(entryOrder, runtimeOrder))
            {
                continue;
            }

            if (entryOrder.CompareTo(runtimeOrder) >= 0)
            {
                ordinal = positioned.Ordinal;
                return true;
            }
        }

        ordinal = -1;
        return false;
    }

    private static bool MatchesRpgMakerRuntimeNode(
        string node,
        RpgMakerRuntimePosition runtimePosition)
    {
        if (runtimePosition.ExactNode is { } exactNode)
        {
            return string.Equals(node, exactNode, StringComparison.Ordinal);
        }

        return string.Equals(node, runtimePosition.CommandNode, StringComparison.Ordinal)
               || node.StartsWith(
                   runtimePosition.CommandNode + ".parameters[",
                   StringComparison.Ordinal);
    }

    private static bool TrySelectUnambiguousOrdinal(
        IReadOnlyList<CatalogPositionedEntry> matches,
        int? runtimeLine,
        out int ordinal)
    {
        if (runtimeLine is { } line)
        {
            var lineMatches = matches
                .Where(value => TryNodeLine(value.Entry.Node, out var nodeLine)
                                && nodeLine == line)
                .ToArray();
            if (lineMatches.Length == 1)
            {
                ordinal = lineMatches[0].Ordinal;
                return true;
            }
            if (matches.Any(value => TryNodeLine(value.Entry.Node, out _)))
            {
                ordinal = -1;
                return false;
            }
        }

        // Compiled pickles have no recoverable source line. Keep the existing
        // unique-text fallback, but never invent a line for repeated values.
        if (matches.Count == 1)
        {
            ordinal = matches[0].Ordinal;
            return true;
        }

        ordinal = -1;
        return false;
    }

    private bool TryResolveUniqueTextSource(string kind, string text, out string source)
    {
        source = string.Empty;
        if (text.Length == 0)
        {
            return false;
        }

        if (_sourceByKindAndExactText.TryGetValue(
                (kind, text),
                out var kindSource)
            && kindSource is not null)
        {
            source = kindSource;
            return true;
        }

        if (_sourceByExactText.TryGetValue(text, out var exactSource)
            && exactSource is not null)
        {
            source = exactSource;
            return true;
        }

        return false;
    }

    private static void AddUniqueSource<TKey>(
        Dictionary<TKey, string?> index,
        TKey key,
        string source) where TKey : notnull
    {
        if (!index.TryGetValue(key, out var current))
        {
            index[key] = source;
        }
        else if (current is not null
                 && !string.Equals(current, source, StringComparison.OrdinalIgnoreCase))
        {
            index[key] = null;
        }
    }

    private bool TryResolveHint(string? locationHint, out string source,
        string? kind = null, string? text = null)
    {
        source = string.Empty;
        if (!TryRuntimeLogicalLocation(
                locationHint,
                out var runtimeLocation,
                out var line,
                out _))
        {
            return false;
        }

        // Use the longest path suffix, including when a bridge reports an
        // absolute location. A filename lookup should not scan every source.
        var suffix = runtimeLocation;
        HashSet<string>? matches;
        while (!_sourcesByLogicalLocation.TryGetValue(suffix, out matches))
        {
            var separator = suffix.IndexOf('/');
            if (separator < 0) return false;
            suffix = suffix[(separator + 1)..];
        }

        if (matches.Count != 1)
        {
            // An RPA may contain both source and bytecode for one logical path.
            // Only the exact occurrence can disambiguate overlapping sources.
            if (line is not { } number || kind is null || string.IsNullOrEmpty(text)) return false;
            string? found = null;
            foreach (var candidate in matches)
            {
                if (!AtLine(_batchesBySource[candidate], number)
                    .Any(row => row.Entry.Kind == kind && row.Entry.Text == text)) continue;
                if (found != null) return false;
                found = candidate;
            }
            if (found == null) return false;
            source = found;
            return true;
        }

        source = matches.Single();
        return true;
    }

    private static SourceOrderKey CreateSourceOrderKey(string node, int originalIndex)
    {
        if (TryNodeLine(node, out var line))
        {
            return new SourceOrderKey(0, line, 0, 0, 0, 0, originalIndex);
        }

        if (TryPickleOrder(node, out var offset, out var literal))
        {
            return new SourceOrderKey(1, offset, literal, 0, 0, 0, originalIndex);
        }

        if (TryCreateRpgMakerSourceOrderKey(node, originalIndex, out var rpgMakerOrder))
        {
            return rpgMakerOrder;
        }

        return new SourceOrderKey(3, originalIndex, 0, 0, 0, 0, originalIndex);
    }

    private static bool TryCreateRpgMakerSourceOrderKey(
        string? node,
        int originalIndex,
        out SourceOrderKey order)
    {
        order = default;
        if (string.IsNullOrWhiteSpace(node))
        {
            return false;
        }

        var cursor = 0;
        long primary;
        long page;
        if (node.StartsWith("$.events[", StringComparison.Ordinal))
        {
            cursor = "$.events[".Length;
            if (!TryReadBracketedIndex(node, ref cursor, out primary)
                || !TryConsume(node, ref cursor, ".pages[")
                || !TryReadBracketedIndex(node, ref cursor, out page))
            {
                return false;
            }
        }
        else if (node.StartsWith("$[", StringComparison.Ordinal))
        {
            cursor = "$[".Length;
            if (!TryReadBracketedIndex(node, ref cursor, out primary))
            {
                return false;
            }

            if (TryConsume(node, ref cursor, ".pages["))
            {
                if (!TryReadBracketedIndex(node, ref cursor, out page))
                {
                    return false;
                }
            }
            else
            {
                page = -1;
            }
        }
        else
        {
            return false;
        }

        if (!TryConsume(node, ref cursor, ".list[")
            || !TryReadBracketedIndex(node, ref cursor, out var command))
        {
            return false;
        }

        long parameter = -1;
        long nested = -1;
        if (TryConsume(node, ref cursor, ".parameters["))
        {
            if (!TryReadBracketedIndex(node, ref cursor, out parameter))
            {
                return false;
            }

            if (cursor < node.Length && node[cursor] == '[')
            {
                cursor++;
                if (!TryReadBracketedIndex(node, ref cursor, out nested))
                {
                    return false;
                }
            }
        }

        order = new SourceOrderKey(
            2,
            primary,
            page,
            command,
            parameter,
            nested,
            originalIndex);
        return true;
    }

    private static bool TryConsume(string value, ref int cursor, string expected)
    {
        if (cursor < 0
            || cursor + expected.Length > value.Length
            || !value.AsSpan(cursor, expected.Length).Equals(
                expected,
                StringComparison.Ordinal))
        {
            return false;
        }

        cursor += expected.Length;
        return true;
    }

    private static bool TryReadBracketedIndex(
        string value,
        ref int cursor,
        out long index)
    {
        index = 0;
        var start = cursor;
        while (cursor < value.Length && char.IsAsciiDigit(value[cursor]))
        {
            cursor++;
        }

        if (cursor == start
            || cursor >= value.Length
            || value[cursor] != ']'
            || !long.TryParse(
                value.AsSpan(start, cursor - start),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out index))
        {
            return false;
        }

        cursor++;
        return true;
    }

    private static bool TryNodeLine(string? node, out int line)
    {
        line = 0;
        if (string.IsNullOrWhiteSpace(node))
        {
            return false;
        }

        var marker = node.LastIndexOf("line:", StringComparison.OrdinalIgnoreCase);
        return marker >= 0 && TryReadPositiveDecimal(node.AsSpan(marker + 5), out line);
    }

    private static bool TryPickleOrder(string? node, out long offset, out int literal)
    {
        offset = 0;
        literal = 0;
        if (string.IsNullOrWhiteSpace(node))
        {
            return false;
        }

        var marker = node.IndexOf("pickle@0x", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
        {
            return false;
        }

        var span = node.AsSpan(marker + 9);
        var length = 0;
        while (length < span.Length && Uri.IsHexDigit(span[length]))
        {
            length++;
        }

        if (length == 0
            || !long.TryParse(
                span[..length],
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out offset))
        {
            return false;
        }

        var literalMarker = node.IndexOf("/literal:", StringComparison.OrdinalIgnoreCase);
        if (literalMarker >= 0)
        {
            TryReadPositiveDecimal(node.AsSpan(literalMarker + 9), out literal);
        }

        return true;
    }

    private static bool TryReadPositiveDecimal(ReadOnlySpan<char> value, out int result)
    {
        result = 0;
        var length = 0;
        while (length < value.Length && char.IsAsciiDigit(value[length]))
        {
            length++;
        }

        return length > 0
               && int.TryParse(
                   value[..length],
                   NumberStyles.None,
                   CultureInfo.InvariantCulture,
                   out result)
               && result > 0;
    }

    private static bool TryCatalogLogicalLocation(string source, out string location)
    {
        var normalized = NormalizeSlashes(source);
        var archiveSeparator = normalized.LastIndexOf('!');
        if (archiveSeparator >= 0 && archiveSeparator + 1 < normalized.Length)
        {
            normalized = normalized[(archiveSeparator + 1)..];
        }

        return TryNormalizeRenPyLocation(normalized, out location)
               || TryNormalizeRpgMakerCatalogLocation(normalized, out location);
    }

    private static bool TryRuntimeLogicalLocation(
        string? hint,
        out string location,
        out int? line,
        out RpgMakerRuntimePosition? rpgMakerPosition)
    {
        location = string.Empty;
        line = null;
        rpgMakerPosition = null;
        if (string.IsNullOrWhiteSpace(hint))
        {
            return false;
        }

        var normalized = NormalizeSlashes(hint.Trim());
        if (TryParseRpgMakerRuntimeLocation(
                normalized,
                out location,
                out var parsedRpgMakerPosition))
        {
            rpgMakerPosition = parsedRpgMakerPosition;
            return true;
        }

        var extensionIndex = normalized.LastIndexOf(".rpy", StringComparison.OrdinalIgnoreCase);
        if (extensionIndex < 0)
        {
            return false;
        }

        var end = extensionIndex + 4;
        if (end < normalized.Length && normalized[end] is 'c' or 'C')
        {
            end++;
        }

        if (end < normalized.Length && normalized[end] == ':'
            && TryReadPositiveDecimal(normalized.AsSpan(end + 1), out var parsedLine))
        {
            line = parsedLine;
        }

        normalized = normalized[..end];
        var metadataPrefix = normalized.LastIndexOf(':');
        if (metadataPrefix >= 0 && metadataPrefix + 1 < normalized.Length)
        {
            var tail = normalized[(metadataPrefix + 1)..];
            if (tail.Contains('/'))
            {
                normalized = tail;
            }
        }

        return TryNormalizeRenPyLocation(normalized, out location);
    }

    private static bool TryParseRpgMakerRuntimeLocation(
        string value,
        out string location,
        out RpgMakerRuntimePosition position)
    {
        location = string.Empty;
        position = default;
        const string prefix = "rpgm:";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fileSeparator = value.IndexOf(':', prefix.Length);
        if (fileSeparator <= prefix.Length || fileSeparator + 1 >= value.Length)
        {
            return false;
        }

        var fileName = FileNameFromLogicalPath(value[prefix.Length..fileSeparator]);
        if (!IsRpgMakerSequentialFileName(fileName))
        {
            return false;
        }

        var pathAndSuffix = value[(fileSeparator + 1)..];
        var suffixSeparator = pathAndSuffix.IndexOf(':');
        var commandPath = suffixSeparator >= 0
            ? pathAndSuffix[..suffixSeparator]
            : pathAndSuffix;
        var suffix = suffixSeparator >= 0
            ? pathAndSuffix[(suffixSeparator + 1)..]
            : string.Empty;
        var segments = commandPath.Split('/', StringSplitOptions.None);

        string commandNode;
        if (IsRpgMakerMapFileName(fileName))
        {
            if (segments.Length != 6
                || !string.Equals(segments[0], "event", StringComparison.OrdinalIgnoreCase)
                || !TryParseNonNegativeIndex(segments[1], out var eventIndex)
                || !string.Equals(segments[2], "page", StringComparison.OrdinalIgnoreCase)
                || !TryParseNonNegativeIndex(segments[3], out var pageIndex)
                || !string.Equals(segments[4], "list", StringComparison.OrdinalIgnoreCase)
                || !TryParseNonNegativeIndex(segments[5], out var commandIndex))
            {
                return false;
            }

            commandNode = string.Create(
                CultureInfo.InvariantCulture,
                $"$.events[{eventIndex}].pages[{pageIndex}].list[{commandIndex}]");
        }
        else if (string.Equals(fileName, "CommonEvents.json", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length != 4
                || !string.Equals(segments[0], "common", StringComparison.OrdinalIgnoreCase)
                || !TryParseNonNegativeIndex(segments[1], out var commonEventIndex)
                || !string.Equals(segments[2], "list", StringComparison.OrdinalIgnoreCase)
                || !TryParseNonNegativeIndex(segments[3], out var commandIndex))
            {
                return false;
            }

            commandNode = string.Create(
                CultureInfo.InvariantCulture,
                $"$[{commonEventIndex}].list[{commandIndex}]");
        }
        else
        {
            if (segments.Length != 6
                || !string.Equals(segments[0], "troop", StringComparison.OrdinalIgnoreCase)
                || !TryParseNonNegativeIndex(segments[1], out var troopIndex)
                || !string.Equals(segments[2], "page", StringComparison.OrdinalIgnoreCase)
                || !TryParseNonNegativeIndex(segments[3], out var pageIndex)
                || !string.Equals(segments[4], "list", StringComparison.OrdinalIgnoreCase)
                || !TryParseNonNegativeIndex(segments[5], out var commandIndex))
            {
                return false;
            }

            commandNode = string.Create(
                CultureInfo.InvariantCulture,
                $"$[{troopIndex}].pages[{pageIndex}].list[{commandIndex}]");
        }

        string? exactNode = null;
        if (string.Equals(suffix, "dialogue", StringComparison.OrdinalIgnoreCase)
            || string.Equals(suffix, "scroll", StringComparison.OrdinalIgnoreCase))
        {
            exactNode = commandNode + ".parameters[0]";
        }
        else if (suffix.StartsWith("choice/", StringComparison.OrdinalIgnoreCase)
                 && TryParseNonNegativeIndex(suffix["choice/".Length..], out var choiceIndex))
        {
            exactNode = string.Create(
                CultureInfo.InvariantCulture,
                $"{commandNode}.parameters[0][{choiceIndex}]");
        }

        location = fileName;
        position = new RpgMakerRuntimePosition(commandNode, exactNode);
        return true;
    }

    private static bool TryNormalizeRpgMakerCatalogLocation(
        string value,
        out string location)
    {
        var fileName = FileNameFromLogicalPath(value);
        if (!IsRpgMakerSequentialFileName(fileName))
        {
            location = string.Empty;
            return false;
        }

        location = fileName;
        return true;
    }

    private static string FileNameFromLogicalPath(string value)
    {
        var normalized = NormalizeSlashes(value).TrimEnd('/');
        var separator = normalized.LastIndexOf('/');
        return separator >= 0 ? normalized[(separator + 1)..] : normalized;
    }

    private static bool IsRpgMakerSequentialFileName(string fileName) =>
        IsRpgMakerMapFileName(fileName)
        || string.Equals(fileName, "CommonEvents.json", StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, "Troops.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsRpgMakerMapFileName(string fileName)
    {
        const string prefix = "Map";
        const string suffix = ".json";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var digits = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - suffix.Length);
        return !digits.IsEmpty && digits.IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static bool TryParseNonNegativeIndex(string value, out long index)
    {
        index = 0;
        return value.Length > 0
               && long.TryParse(
                   value,
                   NumberStyles.None,
                   CultureInfo.InvariantCulture,
                   out index);
    }

    private static bool TryNormalizeRenPyLocation(string value, out string location)
    {
        location = NormalizeSlashes(value).TrimStart('.', '/');
        // Ren'Py filenames and archive members can omit the game-root prefix;
        // the disk scanner includes it. They still identify the same script.
        if (location.StartsWith("game/", StringComparison.OrdinalIgnoreCase))
        {
            location = location[5..];
        }
        if (location.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase))
        {
            location = location[..^1];
        }

        if (!location.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase))
        {
            location = string.Empty;
            return false;
        }

        return true;
    }

    private static string NormalizeSlashes(string value)
    {
        var normalized = value.Replace('\\', '/');
        while (normalized.Contains("//", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        }

        return normalized;
    }

    private static bool IsCatalogFileSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        var normalized = NormalizeSlashes(source.Trim());
        return !normalized.EndsWith(
                   "LiveTranslatorData/runtime-misses.tsv",
                   StringComparison.OrdinalIgnoreCase)
               && !normalized.EndsWith(
                   "LiveTranslatorData/runtime-progress.tsv",
                   StringComparison.OrdinalIgnoreCase)
               && !string.Equals(normalized, "unknown", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeKind(string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? "dialogue" : kind.Trim().ToLowerInvariant();
}
