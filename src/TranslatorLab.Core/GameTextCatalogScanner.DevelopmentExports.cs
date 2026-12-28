using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class GameTextCatalogScanner
{
    private static readonly Regex RpgMakerPluginDocument = new(
        @"\A(?:www[/\\])?js[/\\][a-z][a-z0-9]*_[a-z0-9_]+ (?:Version History|Terms of Use)\.txt\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // A root-level artifacts directory can also contain real game data.
    // Use only loose-file provenance, never the text as a global blacklist.
    // Apply the same rules to normalized, possibly reordered, v1 catalogs.
    private static void RemoveDevelopmentExports(List<CatalogEntry> entries, CancellationToken token)
    {
        Dictionary<string, List<CatalogEntry>>? files = null;
        foreach (var row in entries)
        {
            token.ThrowIfCancellationRequested();
            if (row?.Context?.StartsWith("file:", StringComparison.Ordinal) != true
                || string.IsNullOrEmpty(row.Source) || string.IsNullOrWhiteSpace(row.Text)
                || row.Kind is not ("text" or "ui" or "dialogue" or "name" or "attribute" or "description")
                || string.IsNullOrEmpty(row.Node) || row.StoryChapter != 0 || row.StorySequence != 0
                || row.ChoiceMenu != 0 || row.ChoiceFlow != 0
                || !row.Source.StartsWith("artifacts/", StringComparison.OrdinalIgnoreCase)
                    && !row.Source.StartsWith(@"artifacts\", StringComparison.OrdinalIgnoreCase)
                    && !RpgMakerPluginDocument.IsMatch(row.Source)) continue;
            var source = row.Source.Replace('\\', '/');
            if (source.IndexOfAny(['!', ':']) >= 0 || source.Split('/').Any(s => s is "" or "." or "..")
                || !row.Context.AsSpan(5).Equals(Path.GetFileName(source), StringComparison.Ordinal)) continue;
            files ??= new(StringComparer.Ordinal);
            if (!files.TryGetValue(source, out var list)) files.Add(source, list = []);
            list.Add(row);
        }
        if (files == null) return;
        var rejected = new HashSet<CatalogEntry>(ReferenceEqualityComparer.Instance);
        foreach (var (source, rows) in files)
        {
            token.ThrowIfCancellationRequested();
            var remove = DevelopmentExportFields(source, rows);
            if (remove == null) continue;
            foreach (var row in rows)
                if (remove(row)) rejected.Add(row);
        }
        if (rejected.Count != 0) entries.RemoveAll(rejected.Contains);
    }

    private static Predicate<CatalogEntry>? DevelopmentExportFields(string source, List<CatalogEntry> rows)
    {
        static bool Match(string value, string pattern) =>
            Regex.IsMatch(value, pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
        static bool Line(CatalogEntry row) => row.Kind is "text" or "ui"
            && Match(row.Node, @"\Aline:[1-9][0-9]*\z");
        bool HasLine(string pattern) => rows.Any(r => Line(r) && Match(r.Text, pattern));
        bool HasField(string pattern) => rows.Any(r => Match(r.Node, pattern));
        var name = Path.GetFileName(source).ToLowerInvariant();

        // Only the plugin's standalone documentation in js/ qualifies.
        // InferKind can label "History" as dialogue because it contains "story".
        if (RpgMakerPluginDocument.IsMatch(source))
        {
            static bool FileLine(CatalogEntry r) => Match(r.Node, @"\Aline:[1-9][0-9]*\z");
            if (name.EndsWith(" version history.txt", StringComparison.Ordinal))
            {
                const string version = @"\A\* [vV][0-9]+(?:\.[0-9]+){3} \[[0-9]+\.[0-9]+\] " +
                    @"\([0-9]{2}-[A-Za-z]{3}-[0-9]{4}\)\z";
                if (rows.Where(r => FileLine(r) && Match(r.Text, version))
                    .Select(r => r.Text).Distinct(StringComparer.Ordinal).Take(3).Count() == 3)
                    return FileLine;
            }
            else if (rows.Any(r => FileLine(r) && Match(r.Text, @"(?i)\bplugin\b.*\bCC[ -]BY-NC\b"))
                && rows.Any(r => FileLine(r) && Match(r.Text, @"(?i)\bRPG Maker\b"))
                && rows.Any(r => FileLine(r) && Match(r.Text, @"(?i)\bterms (?:&|and) conditions\b")))
                return FileLine;
            return null;
        }

        // Require a Ren'Py label, a declaration and a statement in the same
        // text snapshot. Real .rpy/.rpyc nodes never enter the plain-line set.
        if (name.EndsWith(".before.rpy.txt", StringComparison.Ordinal)
            && HasLine(@"\Alabel [a-zA-Z_][a-zA-Z_0-9]*:\z")
            && HasLine(@"\Adefault [a-zA-Z_][a-zA-Z_0-9]*\s*=\s*\S")
            && HasLine(@"\A(?:scene|jump|call) [a-zA-Z_]"))
            return Line;

        if (name == "continuity-audit.txt"
            && rows.Any(r => Line(r) && r.Node == "line:1" && r.Text == "Continuity audit")
            && HasLine(@"\ACanonical source files: [0-9]+\z")
            && HasLine(@"\A- Game episode files: [0-9]+\z"))
            return Line;

        if (name == "passed.txt" && source.EndsWith("-check/passed.txt", StringComparison.OrdinalIgnoreCase))
            return r => Line(r) && r.Node == "line:1"
                && r.Text == "PASS: screen creation, modal timer expiry, dismiss input";

        // JSON paths preserve the source field names even when individual
        // values look like dialogue. Leave unrecognized fields in place.
        if (name == "startup-build-check.json"
            && HasField(@"\A\$\.build\.renpy_patterns(?:\[[0-9]+\]){2,3}\z")
            && HasField(@"\A\$\.build\.packages\[[0-9]+\]\.file_lists\[[0-9]+\]\z")
            && HasField(@"\A\$\.build\.base_patterns(?:\[[0-9]+\]){2,3}\z"))
            return r => r.Node is "$.name" or "$.build.destination" or "$.build.directory_name"
                    or "$.build.display_name" or "$.build.executable_name" or "$.build.info.name"
                || Match(r.Node, @"\A\$\.build\.(?:archives|renpy_patterns|base_patterns|documentation_patterns|merge|update_formats|xbit_patterns)(?:\[[0-9]+\])+\z")
                || Match(r.Node, @"\A\$\.build\.packages\[[0-9]+\]\.(?:description|name|(?:formats|file_lists)\[[0-9]+\])\z")
                || Match(r.Node, @"\A\$\.build\.itch_channels\['[^']+'\]\z");

        if (Match(name, @"\Astorepage_[0-9]+(?:_revised)?\.json\z"))
        {
            const string storeMetadata = @"(?:sysreqs\]\[(?:windows|mac|linux)\]\[(?:min|recommended)\]\[(?:graphics|osversion|processor|memory|storage)" +
                @"|earlyaccess\]\[(?:community|current_state|full_version|how_long|pricing|why))";
            const string field = @"\A\$\.languages\.[a-zA-Z_0-9-]+\['app\[content\]\[";
            if (rows.Any(r => Match(r.Node, field + @"about\]'\]\z"))
                && rows.Any(r => Match(r.Node, field + @"short_description\]'\]\z"))
                && HasField(field + storeMetadata + @"\]'\]\z"))
                return r => Match(r.Node, field + @"(?:about|short_description|" + storeMetadata + @")\]'\]\z");
        }

        if (name == "original_hashes.json")
        {
            static bool Hash(CatalogEntry r) => Match(r.Text, @"\A[0-9A-Fa-f]{64}\z")
                && Match(r.Node, @"\A\$\['[^']+\.(?:py|md|json)'\]\z");
            if (rows.Where(Hash).Select(r => r.Node).Distinct(StringComparer.Ordinal).Take(2).Count() == 2)
                return Hash;
        }

        if (Match(name, @"\Atranslator_v[0-9]+_config\.json\z")
            && HasField(@"\A\$\.dialogue_context\.[a-zA-Z_0-9-]+\.addressee\z")
            && HasField(@"\A\$\.speaker_gender\.[a-zA-Z_0-9-]+\z")
            && HasField(@"\A\$\.terminology_rules\[[0-9]+\]\.guidance\z"))
            return r => r.Node == "$.source_project"
                || Match(r.Node, @"\A\$\.(?:speaker_gender|speaker_aliases)\.[a-zA-Z_0-9-]+\z")
                || Match(r.Node, @"\A\$\.dialogue_context\.[a-zA-Z_0-9-]+\.(?:addressee|notes|address_form)\z")
                || Match(r.Node, @"\A\$\.relationships\['[^']+'\]\.address_form\z")
                || Match(r.Node, @"\A\$\.terminology_rules\[[0-9]+\]\.(?:guidance|id|language|when_participant)\z");

        return null;
    }
}
