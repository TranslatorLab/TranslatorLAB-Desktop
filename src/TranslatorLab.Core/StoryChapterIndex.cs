using System.Globalization;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

/// <summary>Static story boundaries only. No game code is executed to pick
/// branches. Every occurrence refers to the caller's own catalog entry.</summary>
internal sealed class StoryChapterIndex
{
    private static readonly Regex EventNode = new(
        @"^(?<scope>\$(?:\.events\[[0-9]+\]\.pages\[[0-9]+\]|\[[0-9]+\](?:\.pages\[[0-9]+\])?))" +
        @"\.list\[[0-9]+\](?:\.parameters\[[0-9]+\](?:\[[0-9]+\])?)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    // Ren'Py generates translation IDs from the enclosing label, an
    // eight-digit hex suffix, and an optional serial for repeated dialogue.
    // Do not change the ID itself: live matching relies on the full context.
    private static readonly Regex TranslationLabel = new(
        @"\Atranslate:(?<label>[\p{L}_][\w.]*)_[0-9a-f]{8}(?:_[1-9][0-9]*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly IComparer<string> Natural = Comparer<string>.Create(CompareNatural);

    internal IReadOnlyList<IReadOnlyList<CatalogEntry>> Chapters { get; }

    internal StoryChapterIndex(IReadOnlyList<CatalogEntry> entries, GameEngineKind engine)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var chapters = new List<IReadOnlyList<CatalogEntry>>();
        Chapters = chapters;
        if (engine == GameEngineKind.Godot)
        {
            foreach (var scene in entries.Where(e => e.Kind == "dialogue" && e.StoryChapter > 0
                         && e.Source.StartsWith("text.csv#story.", StringComparison.Ordinal))
                     .GroupBy(e => (e.Source, e.StoryChapter)).OrderBy(g => g.Key.StoryChapter))
                chapters.Add(scene.OrderBy(e => e.StorySequence).ToArray());
            return;
        }
        if (engine is not (GameEngineKind.RenPy or GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz))
            return;

        var files = entries.Where(e => (e.Kind is "dialogue" or "menu" ||
                                     engine == GameEngineKind.RenPy && e.Kind == "ui" &&
                                     e.Context == "compiled-chat" && e.StoryChapter > 0)
                                     && !string.IsNullOrWhiteSpace(e.Text))
            .GroupBy(e => e.Source, StringComparer.OrdinalIgnoreCase)
            .OrderBy(file => LogicalPath(file.Key), Natural)
            .ThenBy(file => file.Key, Natural);
        foreach (var file in files)
        {
            if (engine == GameEngineKind.RenPy) AddScript(file, chapters);
            else AddEvents(file, chapters);
        }
    }

    // Sort archived scripts by their internal path, but never coalesce two
    // copies from different archives or redirect a location to another file.
    private static string LogicalPath(string source)
    {
        var path = source[(source.LastIndexOf('!') + 1)..].Replace('\\', '/').TrimStart('/');
        return path.StartsWith("game/", StringComparison.OrdinalIgnoreCase) ? path[5..] : path;
    }

    private static void AddScript(IGrouping<string, CatalogEntry> file,
        List<IReadOnlyList<CatalogEntry>> chapters)
    {
        bool compiled = file.Key.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase);
        if (!compiled && !file.Key.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase)) return;
        var path = LogicalPath(file.Key);
        bool localized = path.StartsWith("tl/", StringComparison.OrdinalIgnoreCase)
            && path.IndexOf('/', 3) > 3;
        string Fallback(CatalogEntry e)
        {
            if (e.StoryChapter != 0) return "";
            if (e.Context.StartsWith("label:", StringComparison.Ordinal)) return e.Context;
            if (!localized || e.Kind != "dialogue") return "";
            var id = TranslationLabel.Match(e.Context);
            return id.Success ? "translate:" + id.Groups["label"].Value : "";
        }

        var rows = file.Where(e => e.StoryChapter >= 0 &&
            (compiled ? e.Context is "compiled-ast" or "compiled-chat" ||
                localized && e.Kind == "dialogue" && TranslationLabel.IsMatch(e.Context)
                : !e.Context.StartsWith("screen:", StringComparison.Ordinal)))
            .Select(e => (Entry: e, Position: ScriptPosition(e.Node, compiled)))
            .Where(x => x.Position >= 0)
            .OrderBy(x => x.Position).ThenBy(x => x.Entry.StorySequence);

        // Numbered boundaries disambiguate same-named local labels. For a v1
        // source catalog, contiguous label contexts are the next best anchor.
        // No label means one file, never an arbitrary fixed-size slice.
        List<CatalogEntry>? chapter = null;
        (int Boundary, string Context) previous = default;
        foreach (var (entry, _) in rows)
        {
            var key = (entry.StoryChapter, Fallback(entry));
            if (chapter == null || key != previous)
            {
                chapters.Add(chapter = []);
                previous = key;
            }
            chapter.Add(entry);
        }
    }

    private static long ScriptPosition(string node, bool compiled)
    {
        if (node.StartsWith("line:", StringComparison.Ordinal) &&
            int.TryParse(node.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var line) && line > 0)
            return line;
        if (compiled && node.StartsWith("pickle@0x", StringComparison.Ordinal) &&
            uint.TryParse(node.AsSpan(9), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var offset))
            return (long)int.MaxValue + 1 + offset;
        return -1;
    }

    private static void AddEvents(IGrouping<string, CatalogEntry> file,
        List<IReadOnlyList<CatalogEntry>> chapters)
    {
        if (!file.Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return;
        // Event 102 supplies the actual choices. 402 repeats each caption
        // as control-flow metadata and must not create a second spoken line.
        var rows = file.Where(e => e.Context is "" or "event:show-text" or
                "event:show-choices" or "event:scrolling-text")
            .Select(e => (Entry: e, Match: EventNode.Match(e.Node)))
            .Where(x => x.Match.Success)
            .GroupBy(x => x.Match.Groups["scope"].Value)
            .OrderBy(group => group.Key, Natural);
        foreach (var page in rows)
            chapters.Add(page.Select(x => x.Entry).OrderBy(e => e.Node, Natural).ToArray());
    }

    // Numeric file, event, page, command and choice indexes. Comparing runs
    // by length first avoids overflow even for arbitrary user-supplied names.
    private static int CompareNatural(string left, string right)
    {
        int i = 0, j = 0;
        while (i < left.Length && j < right.Length)
        {
            if (char.IsAsciiDigit(left[i]) && char.IsAsciiDigit(right[j]))
            {
                int start = i, other = j;
                while (i < left.Length && char.IsAsciiDigit(left[i])) i++;
                while (j < right.Length && char.IsAsciiDigit(right[j])) j++;
                var a = left.AsSpan(start, i - start).TrimStart('0');
                var b = right.AsSpan(other, j - other).TrimStart('0');
                int diff = a.Length.CompareTo(b.Length);
                if (diff == 0) diff = a.SequenceCompareTo(b);
                if (diff != 0) return diff;
                continue;
            }
            int c = char.ToUpperInvariant(left[i++]).CompareTo(char.ToUpperInvariant(right[j++]));
            if (c != 0) return c;
        }
        int remaining = (left.Length - i).CompareTo(right.Length - j);
        return remaining != 0 ? remaining : StringComparer.Ordinal.Compare(left, right);
    }
}
