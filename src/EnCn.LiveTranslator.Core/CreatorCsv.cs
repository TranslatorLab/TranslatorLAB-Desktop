using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

/// <summary>Read-only editor CSV input. Only changed cells are re-encoded.</summary>
internal static class CreatorCsv
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Field(string Raw, string Value);
    private sealed record Row(Field[] Fields, string Ending);
    private sealed record Layout(int Key, int Id, int From, int To, string NewHeader, bool Unity);
    private static readonly Regex Locale = new(
        @"\A[A-Za-z]{2,3}(?:[-_][A-Za-z]{4})?(?:[-_](?:[A-Za-z]{2}|[0-9]{3}))?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex Tokens = new(
        @"\$\{[^{}\r\n]*\}|\{[^{}\r\n]*\}|\[[^\[\]\r\n]*\]|<[^<>\r\n]+>|%(?:%|(?:\([^)]+\)|\d+\$)?[-+0 #]*[\d*]*(?:\.[\d*]+)?[a-zA-Z])|\\(?:u[\da-fA-F]{4}|.)|\r\n|[\r\n\t{}<>%\[\]\\]|[$@][\w.]+",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    internal static async Task<int> ExportAsync(string inputFile, string outputZip, string source, string target,
        Func<string, CancellationToken, Task<string>> translate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var from = Normalize(source, true) ?? throw new InvalidDataException("Unknown source language.");
        var to = HyLanguageCatalog.Find(Normalize(target)) ?? throw new InvalidDataException("Unknown target language.");
        var folder = Directory.Exists(inputFile);
        var files = folder
            ? Directory.EnumerateFiles(inputFile, "*.csv", SearchOption.TopDirectoryOnly).Take(101).Order().ToArray()
            : new[] { inputFile };
        if (files.Length is 0 or > 100 || files.Any(f => !Path.GetExtension(f).Equals(".csv", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Select one CSV file or a folder with 1–100 CSV files.");

        var report = new StringBuilder();
        int total = 0, skipped = 0, omitted = 0, accepted = 0;
        bool created = false;
        try
        {
            using var output = new FileStream(outputZip, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            using var zip = new ZipArchive(output, ZipArchiveMode.Create);
            foreach (var path in files)
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                List<Row> rows;
                Layout layout;
                bool bom;
                char separator;
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 16 * 1024 * 1024)
                        throw new InvalidDataException("Linked file or CSV larger than 16 MiB.");
                    var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                    bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
                    var text = Utf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
                    if (text.Contains('\0')) throw new InvalidDataException("Expected UTF-8 CSV.");
                    separator = DetectSeparator(text);
                    rows = Parse(text, separator, token);
                    layout = Identify(rows[0].Fields, from, to);
                }
                catch (DecoderFallbackException ex) when (!folder)
                {
                    throw new InvalidDataException("Expected UTF-8 CSV.", ex);
                }
                catch (Exception ex) when (folder && ex is InvalidDataException or DecoderFallbackException)
                {
                    report.AppendLine($"{name}: skipped file (unsupported encoding, schema or language).");
                    omitted++;
                    continue;
                }

                report.AppendLine($"{name}: {(layout.Unity ? "Unity Localization" : "Godot")}.");
                accepted++;
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(bom, true));
                var width = rows[0].Fields.Length;
                var keys = new HashSet<string>(StringComparer.Ordinal);
                var ids = new HashSet<long>();
                var duplicates = new HashSet<string>(StringComparer.Ordinal);
                var duplicateIds = new HashSet<long>();
                foreach (var row in rows.Skip(1).Where(r => r.Fields.Length == width))
                {
                    var key = row.Fields[layout.Key].Value.Trim();
                    if (!keys.Add(key)) duplicates.Add(key);
                    if (layout.Id >= 0 && long.TryParse(row.Fields[layout.Id].Value, out var id) && !ids.Add(id))
                        duplicateIds.Add(id);
                }

                for (int i = 0; i < rows.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var (fields, ending) = rows[i];
                    if (fields.Length == 1 && fields[0].Raw.Length == 0) { writer.Write(ending); continue; }
                    void Skip(string reason)
                    {
                        skipped++;
                        report.AppendLine($"  record {i + 1}: {reason}");
                    }
                    if (fields.Length != width) { Skip("wrong field count, omitted"); continue; }
                    var key = fields[layout.Key].Value.Trim();
                    var value = fields[layout.From].Value;
                    string? replacement = null;
                    if (i == 0)
                    {
                        if (layout.To == width) replacement = layout.NewHeader;
                    }
                    else if (key.Length == 0 || duplicates.Contains(key) ||
                        (layout.Id >= 0 && (!long.TryParse(fields[layout.Id].Value, out var id) || id == 0 || duplicateIds.Contains(id))))
                    {
                        Skip("missing, invalid or ambiguous key/ID, omitted");
                        continue;
                    }
                    else if (layout.To < width && fields[layout.To].Value.Length != 0)
                        Skip("existing translation retained");
                    else if (!Safe(value) || !Tokens.Replace(value, "").Any(char.IsLetter) ||
                             value.Contains("{{") || value.Contains("}}") || value.Contains(":plural:") ||
                             value.Contains(":select:") || value.Contains(":choose:"))
                        Skip("empty, non-prose or unsupported format");
                    else
                    {
                        var result = await translate(value, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (!Safe(result) || result.Trim() == value.Trim() || !Tokens.Replace(result, "").Any(char.IsLetter) ||
                            !Tokens.Matches(value.Trim()).Select(m => m.Value).SequenceEqual(Tokens.Matches(result.Trim()).Select(m => m.Value)))
                            Skip("unsafe, unchanged or mismatched tokens");
                        else
                        {
                            replacement = value[..(value.Length - value.TrimStart().Length)] + result.Trim() + value[value.TrimEnd().Length..];
                            total++;
                        }
                    }

                    for (int c = 0; c < Math.Max(width, layout.To + 1); c++)
                    {
                        if (c > 0) writer.Write(separator);
                        if (c == layout.To && replacement != null)
                        {
                            var style = fields[c < width ? c : layout.From].Raw;
                            writer.Write(Encode(replacement, separator, style.StartsWith('"')));
                        }
                        else if (c < width) writer.Write(fields[c].Raw);
                    }
                    writer.Write(ending);
                }
            }
            if (accepted == 0) throw new InvalidDataException("No supported localization CSV files.");
            token.ThrowIfCancellationRequested();
            using var summary = new StreamWriter(zip.CreateEntry("report.txt").Open(), Utf8);
            summary.WriteLine($"Translated: {total}. Skipped rows: {skipped}. Skipped files: {omitted}.");
            summary.WriteLine("Review skipped rows before importing. Use merge, not replace. Set up any new Unity locale before importing.");
            summary.Write(report);
            return total;
        }
        catch
        {
            if (created) File.Delete(outputZip);
            throw;
        }
    }

    private static bool Safe(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 16384 &&
        !"=+-@".Contains(text.TrimStart()[0]) && !text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));

    // Editor exports can include both a script and a region, e.g. zh_Hant_TW.
    private static string? Normalize(string value, bool allowAuto = false)
    {
        var tag = value.Trim().Replace('_', '-').ToLowerInvariant();
        if (tag.StartsWith("zh-hant-", StringComparison.Ordinal)) return "zh-TW";
        if (tag.StartsWith("zh-hans-", StringComparison.Ordinal)) return "zh-CN";
        return HyLanguageCatalog.Normalize(tag, allowAuto);
    }

    private static Layout Identify(Field[] fields, string source, HyLanguage target)
    {
        var headers = fields.Select(f => f.Value.Trim()).ToArray();
        int Column(string title) => Array.FindIndex(headers, x => x.Equals(title, StringComparison.OrdinalIgnoreCase));
        if (headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length)
            throw new InvalidDataException("Duplicate headers.");
        int key = Column("Key"), id = Column("Id");
        // 'id' is also the Indonesian locale in Godot, so Id alone is not a Unity marker.
        bool unity = key >= 0 && headers.Any(h => h.EndsWith(')') && h.Contains('('));
        if (!unity)
        {
            if (headers[0].ToLowerInvariant() is not ("keys" or "key" or "id" or "" or "key_name" or "message"))
                throw new InvalidDataException("Expected a Godot key column or Unity Key header.");
            key = 0;
            id = -1;
        }
        var columns = new List<(int Index, string Code)>();
        for (var i = 0; i < headers.Length; i++)
        {
            if (i == key || i == id) continue;
            var tag = headers[i];
            if (unity)
            {
                var start = tag.LastIndexOf('(');
                if (start <= 0 || !tag.EndsWith(')')) continue;
                tag = tag[(start + 1)..^1].Trim();
            }
            if (!Locale.IsMatch(tag))
            {
                if (unity) continue;
                throw new InvalidDataException("Expected flat Godot language columns.");
            }
            var code = Normalize(tag);
            if (code != null) columns.Add((i, code));
        }
        if (source == "auto")
        {
            var possible = columns.Where(c => c.Code != target.Code).ToArray();
            source = possible.Any(c => c.Code == "en") ? "en" :
                possible.Length == 1 ? possible[0].Code : throw new InvalidDataException("Choose a source language.");
        }
        var origins = columns.Where(c => c.Code == source).ToArray();
        var destinations = columns.Where(c => c.Code == target.Code).ToArray();
        if (source == target.Code || origins.Length != 1 || destinations.Length > 1)
            throw new InvalidDataException("Missing or ambiguous source/target language.");
        string header = unity ? $"{target.EnglishName}({target.Code})" : target.Code.Replace('-', '_');
        return new Layout(key, id, origins[0].Index, destinations.Length == 0 ? fields.Length : destinations[0].Index, header, unity);
    }

    private static char DetectSeparator(string text)
    {
        bool quoted = false;
        foreach (var ch in text)
        {
            if (ch == '"') quoted = !quoted;
            if (quoted) continue;
            if (ch is ',' or ';' or '\t') return ch;
            if (ch is '\r' or '\n') break;
        }
        throw new InvalidDataException("No CSV header.");
    }

    private static string Encode(string value, char separator, bool quote) =>
        quote || value.IndexOfAny([separator, '"', '\r', '\n']) >= 0 || value.Trim() != value
            ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

    private static List<Row> Parse(string text, char separator, CancellationToken token)
    {
        var rows = new List<Row>();
        var fields = new List<Field>();
        var pos = 0;
        var count = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (++count > 1_000_000 || fields.Count >= 256) throw new InvalidDataException("Too many CSV cells.");
            int start = pos;
            bool quoted = pos < text.Length && text[pos] == '"';
            if (quoted)
            {
                pos++;
                while (true)
                {
                    pos = text.IndexOf('"', pos);
                    if (pos < 0) throw new InvalidDataException("Unclosed quoted field.");
                    pos++;
                    if (pos >= text.Length || text[pos] != '"') break;
                    pos++;
                }
            }
            else
                while (pos < text.Length && text[pos] != separator && text[pos] is not ('\r' or '\n' or '"')) pos++;
            var raw = text[start..pos];
            fields.Add(new Field(raw, quoted ? raw[1..^1].Replace("\"\"", "\"") : raw));
            if (pos < text.Length && text[pos] == separator) { pos++; continue; }
            int end = pos;
            if (pos < text.Length)
            {
                if (text[pos] is not ('\r' or '\n')) throw new InvalidDataException("Malformed CSV quotes.");
                if (text[pos++] == '\r' && pos < text.Length && text[pos] == '\n') pos++;
            }
            rows.Add(new Row(fields.ToArray(), text[end..pos]));
            fields.Clear();
            if (pos == text.Length) return rows;
        }
    }
}
