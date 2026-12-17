using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

/// <summary>Read-only editor CSV input. Only changed cells are re-encoded.</summary>
internal static partial class CreatorCsv
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Field(string Raw, string Value);
    private sealed record Row(Field[] Fields, string Ending);
    private sealed record Layout(int Key, int Id, int From, int To, string NewHeader, bool Unity,string Source);
    private static readonly Regex Locale = new(
        @"\A[A-Za-z]{2,3}(?:[-_][A-Za-z]{4})?(?:[-_](?:[A-Za-z]{2}|[0-9]{3}))?\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex Tokens = new(
        @"\$\{[^{}\r\n]*\}|\{[^{}\r\n]*\}|\[[^\[\]\r\n]*\]|<[^<>\r\n]+>|% +[-+0#]*[\d*]*(?:\.[\d*]+)?[a-zA-Z]\b|%(?:%|(?:\([^)]+\)|\d+\$)?[-+0#]*[\d*]*(?:\.[\d*]+)?[a-zA-Z])|\\(?:u[\da-fA-F]{4}|.)|\r\n|[\r\n\t{}<>%\[\]\\]|[$@][\w.]+",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    internal static async Task<int> ExportAsync(string inputFile, string outputZip, string source, string target,
        Func<string, CancellationToken, Task<string>> translate, CancellationToken token, CreatorBatch? batch=null,string? previousPack=null)
    {
        token.ThrowIfCancellationRequested();
        using var previous=previousPack==null ? null : ZipFile.OpenRead(previousPack);
        bool created = false;
        try
        {
            using var output = new FileStream(outputZip, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            return await ExportToStreamAsync(inputFile,output,source,target,translate,token,batch,previous).ConfigureAwait(false);
        }
        catch
        {
            if (created) File.Delete(outputZip);
            throw;
        }
    }

    internal static async Task<int> ExportToStreamAsync(string inputFile, Stream output, string source, string target,
        Func<string, CancellationToken, Task<string>> translate, CancellationToken token, CreatorBatch? batch=null,ZipArchive? previous=null)
    {
        token.ThrowIfCancellationRequested();
        var from = Normalize(source, true) ?? throw new InvalidDataException("Unknown source language.");
        var to = HyLanguageCatalog.Find(Normalize(target)) ?? throw new InvalidDataException("Unknown target language.");
        var extension = Path.GetExtension(inputFile).ToLowerInvariant();
        var native = new CreatorGodot(to.Code);
        if(extension==".exe" && File.Exists(inputFile) &&
           GodotGameAdapter.TryDetect(inputFile,Path.GetDirectoryName(Path.GetFullPath(inputFile))!)!=null)
            inputFile=GodotGameAdapter.PackPath(inputFile)??inputFile;
        string[]? originals=null;
        var compiled=new GodotCompiledCatalog();
        var report = new StringBuilder();
        var tables = (extension is ".pck" or ".exe") && !Directory.Exists(inputFile)
            ? GodotLocalizationPack.Read(inputFile,token,out originals,compiled) : null;
        if(GodotCompiledCatalog.Supports(inputFile) && !Directory.Exists(inputFile))
        {
            if(File.GetAttributes(inputFile).HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("Linked resource.");
            using var stream=File.OpenRead(inputFile);
            compiled.Read(stream,stream.Length,token);
            tables=new Dictionary<string,byte[]>();
        }
        if(tables!=null)
        {
            compiled.Append(tables,from,to.Code,report);
            if(tables.Count==0)throw new InvalidDataException("No matching readable translations. Choose the source language or provide the original CSV. Optimized or encrypted resources may lack readable keys.");
        }
        var folder = Directory.Exists(inputFile);
        var files = tables?.Keys.ToArray() ?? (folder
            ? Directory.EnumerateFiles(inputFile, "*.csv", SearchOption.TopDirectoryOnly).Take(101).Order().ToArray()
            : new[] { inputFile });
        if (files.Length is 0 or > 100 || files.Any(f => !Path.GetExtension(f).Equals(".csv", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Select one CSV file or a folder with 1–100 CSV files.");

        var prior=previous==null?null:new PriorTables(previous,files);
        int reused=0,bonusCount=0;
        int total = 0, skipped = 0, omitted = 0, accepted = 0;
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen:true);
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
                byte[] bytes;
                if (tables != null) bytes = tables[path];
                else
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 16 * 1024 * 1024)
                        throw new InvalidDataException("Linked file or CSV larger than 16 MiB.");
                    bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                }
                bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
                var text = Utf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
                if (text.Contains('\0')) throw new InvalidDataException("Expected UTF-8 CSV.");
                separator = DetectSeparator(text);
                rows = Parse(text, separator, token);
                layout = Identify(rows[0].Fields, from, to);
                if (tables != null && layout.Unity) throw new InvalidDataException("Expected Godot CSV.");
            }
            catch (DecoderFallbackException ex) when (!folder && tables == null)
            {
                throw new InvalidDataException("Expected UTF-8 CSV.", ex);
            }
            catch (Exception ex) when ((folder || tables != null) && ex is InvalidDataException or DecoderFallbackException)
            {
                report.AppendLine($"{name}: skipped file (unsupported encoding, schema or language).");
                omitted++;
                continue;
            }

            report.AppendLine($"{name}: {(layout.Unity ? "Unity Localization" : "Godot")}.");
            accepted++;
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(bom, true));
            var width = rows[0].Fields.Length;
            var ambiguous=new Ambiguity(rows,layout,token);
            bool Existing(Field[] fields)=>layout.To<width && fields[layout.To].Value.Length!=0;
            var translations=prior?.Read(name,layout,to,token);
            string? Prior(Field[] fields)
            {
                if(translations==null || !translations.TryGetValue(fields[layout.Key].Value,out var old) ||
                   old.Source!=fields[layout.From].Value ||
                   layout.Id>=0 && old.Id!=fields[layout.Id].Value)return null;
                return old.Translation;
            }
            string Body(string value)=>layout.Unity?value:value[BonusPrefix(value).Length..];
            IEnumerable<string> Pending()
            {
                foreach(var row in rows.Skip(1))
                {
                    token.ThrowIfCancellationRequested();
                    var fields=row.Fields;
                    if(fields.Length==width && !ambiguous.Contains(fields) && !Existing(fields) &&
                       Prior(fields)==null && Prepare(Body(fields[layout.From].Value)) is {} draft)
                        yield return draft.Text;
                }
            }
            if(batch is { CanBatch:true })
                await batch.PrepareAsync(Pending(),token).ConfigureAwait(false);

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
                var value = fields[layout.From].Value;
                string? replacement = null;
                string? poOnly = null;
                if (i == 0)
                {
                    if (layout.To == width) replacement = layout.NewHeader;
                }
                else if (ambiguous.Contains(fields))
                {
                    Skip("missing, invalid or ambiguous key/ID, omitted");
                    continue;
                }
                else if (Existing(fields))
                    Skip("existing translation retained");
                else if (Prepare(Body(value)) is not {} draft)
                    Skip("empty, non-prose or unsupported format");
                else
                {
                    var result=Prior(fields);
                    if(result!=null)
                    {
                        reused++;
                        batch?.ReportReuse();
                    }
                    else
                    {
                        var proposal=await translate(draft.Text,token).ConfigureAwait(false);
                        result=RenPyTextProtector.Restore(proposal,draft) ?? "";
                    }
                    token.ThrowIfCancellationRequested();
                    if(!layout.Unity && BonusPrefix(value) is {Length:>0} prefix)
                    {
                        if(!ValidBonus(value,result))Skip("invalid bonus translation");
                        else
                        {
                            poOnly=prefix+result.Trim()+value[value.TrimEnd().Length..];
                            total++;
                            bonusCount++;
                        }
                    }
                    else if (!ValidTranslation(value,result))
                        Skip("unsafe, unchanged or mismatched tokens");
                    else
                    {
                        replacement = value[..(value.Length - value.TrimStart().Length)] + result.Trim() + value[value.TrimEnd().Length..];
                        total++;
                    }
                }

                if(!layout.Unity && i>0)
                    native.Add(fields[layout.Key].Value,poOnly ?? replacement ?? (Existing(fields)?fields[layout.To].Value:null),name!=compiled.TableName);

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
        if(bonusCount>0)report.AppendLine($"Godot bonus messages: {bonusCount} PO only. The spreadsheet target cells are intentionally blank.");
        native.Write(zip,report,originals,token,compiled);
        using var summary = new StreamWriter(zip.CreateEntry("report.txt").Open(), Utf8);
        summary.WriteLine($"Translated: {total}. Skipped rows: {skipped}. Skipped files: {omitted}.");
        summary.WriteLine("Review skipped rows before importing. Use merge, not replace. Set up any new Unity locale before importing.");
        if(prior!=null)summary.WriteLine($"Reused: {reused}.");
        summary.Write(report);
        return total;
    }

    // Do not expose formatting parameters to the provider. Repeated cells with
    // different variable names can share a template without sharing their values.
    internal static ProtectedText? Prepare(string value)
    {
        if(!Safe(value) || value.Contains("__RPT_",StringComparison.Ordinal) ||
           value.Contains("{{") || value.Contains("}}") || value.Contains(":plural:") ||
           value.Contains(":select:") || value.Contains(":choose:"))return null;
        var tokens=new Dictionary<string,string>(StringComparer.Ordinal);
        var text=new StringBuilder(value.Length);
        int start=0;
        static bool HasLetters(ReadOnlySpan<char> span)
        {
            foreach(var ch in span)if(char.IsLetter(ch))return true;
            return false;
        }
        bool prose=false;
        foreach(Match match in Tokens.Matches(value))
        {
            if(tokens.Count>=128 || match.Value is "{" or "}")return null;
            var span=value.AsSpan(start,match.Index-start);
            prose=prose || HasLetters(span);
            string key=$"__RPT_{tokens.Count:D4}__";
            tokens.Add(key,match.Value);
            text.Append(span).Append(key);
            start=match.Index+match.Length;
        }
        var tail=value.AsSpan(start);
        if(!prose && !HasLetters(tail))return null;
        return new(text.Append(tail).ToString(),tokens);
    }

    private static readonly Regex Marker=new(@"__RPT_[0-9]{4}__",RegexOptions.NonBacktracking);
    internal static bool CanResume(string request,string result)
    {
        if(!Safe(result) || result.Trim()==request.Trim() || Tokens.IsMatch(result))return false;
        var visible=Marker.Replace(result,"");
        return visible.Any(char.IsLetter) && !visible.Contains("__RPT_",StringComparison.Ordinal) &&
            Marker.Matches(request).Select(m=>m.Value).SequenceEqual(Marker.Matches(result).Select(m=>m.Value));
    }

    private static bool Safe(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 16384 &&
        !"=+-@".Contains(text.TrimStart()[0]) && !text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));

    // Editor exports can include both a script and a region, e.g. zh_Hant_TW.
    internal static string? Normalize(string value, bool allowAuto = false)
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
        return new Layout(key, id, origins[0].Index, destinations.Length == 0 ? fields.Length : destinations[0].Index, header, unity,source);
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
