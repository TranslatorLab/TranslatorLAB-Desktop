using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Some shipped builds include the developer's multilingual work files.
// Require source-script anchors and a coherent table. A folder name, a
// translated sentence or a JSON field called "translations" is insufficient.
internal static class RenPyTranslationArtifacts
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Batch = new(@"\Atools/translation_batch_[0-9]{1,6}\.json\z", Options);
    private static readonly Regex Column = new(@"\A\$\.languages\[([0-9]{1,2})\]\z", Options);
    private static readonly Regex Locale = new(@"\A[a-z][a-z_-]{1,23}\z", Options);
    private static readonly Regex White = new(@"\s+",Options);

    internal static HashSet<CatalogEntry>? Find(IEnumerable<CatalogEntry> entries)
    {
        var files = entries.Where(row => row.StoryChapter == 0 && row.StorySequence == 0
                && row.Context.StartsWith("file:", StringComparison.Ordinal)
                && (row.Source == "game/libs/libs.txt" || row.Source.StartsWith("tools/", StringComparison.Ordinal)
                    && row.Source.EndsWith(".json", StringComparison.Ordinal))
                && row.Context.AsSpan(5).SequenceEqual(Path.GetFileName(row.Source)))
            .GroupBy(row => row.Source, StringComparer.Ordinal).ToArray();
        if (files.Length == 0) return null;
        var script = entries.Where(row => row.Source.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase)
                || row.Source.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase))
            .Select(row => Normalize(row.Text)).ToHashSet(StringComparer.Ordinal);
        if (script.Count == 0) return null;

        var exclude = new HashSet<CatalogEntry>();
        var locales = new HashSet<string>(StringComparer.Ordinal);
        int batches = 0;
        foreach (var file in files)
        {
            if (file.Key == "game/libs/libs.txt")
            {
                var lines = file.Where(e => e.Kind == "text" && e.Node.StartsWith("line:", StringComparison.Ordinal)
                    && (e.Text.Contains("game/libs/", StringComparison.Ordinal)
                        || e.Text.Contains("put in game/libs.",StringComparison.Ordinal)
                        || e.Text.Contains("name under game/libs ",StringComparison.Ordinal)
                        || e.Text.Contains("before any other file in game/",StringComparison.Ordinal))).ToList();
                if (lines.Count >= 4 && lines.Any(e => e.Node == "line:1" && e.Text.Contains("directory")
                        && e.Text.Contains("libraries"))
                    && lines.Any(e => e.Text.Contains("Ren'Py") && e.Text.Contains("game/libs/libs.txt")))
                    exclude.UnionWith(lines);
            }
            else if (Batch.IsMatch(file.Key) && ReadBatch(file, script, locales, exclude)) batches++;
        }
        if (batches >= 2)
        {
            foreach (var file in files)
            {
                if (file.Key == "tools/interface_translation_fixes.json")
                    ReadCorrections(file, script, locales, exclude);
                else if (file.Key == "tools/localization_english_baseline.json")
                {
                    var hashes = file.Where(row => row.Text.Length == 64 && row.Text.All(char.IsAsciiHexDigit)
                        && row.Node.StartsWith("$['game",StringComparison.Ordinal)
                        && row.Node.EndsWith(".rpy']",StringComparison.Ordinal) && row.Node[7] is '/' or '\\').ToList();
                    if (hashes.Count >= 3) exclude.UnionWith(hashes);
                }
                else if (file.Key == "tools/translation_progress.json")
                {
                    var note = file.FirstOrDefault(r => r.Node == "$.note" && r.Text.Contains("English")
                        && r.Text.Contains("review",StringComparison.OrdinalIgnoreCase)
                        && r.Text.Contains("remaining",StringComparison.OrdinalIgnoreCase));
                    var variant = file.FirstOrDefault(r => r.Node == "$.portuguese_variant" &&
                        r.Text.Length is > 0 and <= 32 && r.Text.All(char.IsAsciiLetter));
                    if (note != null && variant != null) { exclude.Add(note); exclude.Add(variant); }
                }
            }
        }
        return exclude.Count == 0 ? null : exclude;
    }

    private static string Normalize(string text) => White.Replace(text.Trim()," ");

    private static string? ReadKey(string key)
    {
        if (key.Length > 1 && key[0] == '.' && key.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return key[1..];
        if (key.Length > 4 && key.StartsWith("['", StringComparison.Ordinal) && key.EndsWith("']", StringComparison.Ordinal))
            return Normalize(key[2..^2].Replace("\\'", "'"));
        return null;
    }

    private static bool Anchored(Dictionary<string,HashSet<int>> keys, HashSet<string> script)
    {
        int hits = keys.Keys.Count(script.Contains);
        return hits >= 3 && hits * 10 >= keys.Count * 9;
    }

    private static bool ReadBatch(IEnumerable<CatalogEntry> file, HashSet<string> script,
        HashSet<string> locales, HashSet<CatalogEntry> exclude)
    {
        const string prefix = "$.translations";
        var names = new Dictionary<int,string>();
        var keys = new Dictionary<string,HashSet<int>>(StringComparer.Ordinal);
        var rows = new List<CatalogEntry>();
        foreach (var row in file)
        {
            var match = Column.Match(row.Node);
            if (match.Success)
            {
                if (!Locale.IsMatch(row.Text) || !names.TryAdd(int.Parse(match.Groups[1].Value),row.Text)) return false;
            }
            else if (row.Node.StartsWith(prefix + "[",StringComparison.Ordinal)
                || row.Node.StartsWith(prefix + ".",StringComparison.Ordinal))
            {
                int end = row.Node.LastIndexOf('[');
                if (end <= prefix.Length || !row.Node.EndsWith(']') || row.Node.Length - end is < 3 or > 4
                    || row.Node.AsSpan(end+1,row.Node.Length-end-2).ContainsAnyExceptInRange('0','9')
                    || !int.TryParse(row.Node.AsSpan(end+1,row.Node.Length-end-2),out int i)
                    || ReadKey(row.Node[prefix.Length..end]) is not {Length:>0} key) return false;
                if (!keys.TryGetValue(key,out var ids)) keys.Add(key,ids=[]);
                if (!ids.Add(i)) return false;
            }
            else continue;
            rows.Add(row);
        }
        if (names.Count < 4 || names.Values.Distinct().Count() != names.Count || names.Keys.Max() != names.Count-1
            || keys.Values.Any(cols => cols.Count < 4 || cols.Any(i=>!names.ContainsKey(i)))
            || !Anchored(keys,script)) return false;
        locales.UnionWith(names.Values);
        exclude.UnionWith(rows);
        return true;
    }

    private static void ReadCorrections(IEnumerable<CatalogEntry> file, HashSet<string> script,
        HashSet<string> locales, HashSet<CatalogEntry> exclude)
    {
        var cols = new Dictionary<string,int>(StringComparer.Ordinal);
        var keys = new Dictionary<string,HashSet<int>>(StringComparer.Ordinal);
        var rows = new List<CatalogEntry>();
        foreach (var row in file)
        {
            if (!row.Node.StartsWith("$.",StringComparison.Ordinal)) continue;
            int end = row.Node.IndexOfAny(['.','['],2);
            if (end <= 2 || !Locale.IsMatch(row.Node[2..end])
                || ReadKey(row.Node[end..]) is not {Length:>0} key) continue;
            string name = row.Node[2..end];
            if (!cols.TryGetValue(name,out var id)) cols.Add(name,id=cols.Count);
            if (!keys.TryGetValue(key,out var ids)) keys.Add(key,ids=[]);
            if (!ids.Add(id)) return;
            rows.Add(row);
        }
        if (cols.Keys.Count(locales.Contains) >= 3 && keys.Values.Count(s=>s.Count==cols.Count) >= 3
            && Anchored(keys,script)) exclude.UnionWith(rows);
    }
}
