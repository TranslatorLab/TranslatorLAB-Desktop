using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

/// <summary>Reads a creator's own SDK --empty templates as UTF-8 data. No engine, script runner or archive reader.</summary>
internal static partial class CreatorRenPy
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal const string Id = @"[A-Za-z_][A-Za-z0-9_]*";
    private const string Literal = "\"(?:[^\"\\\\]|\\\\.)*\"";
    internal static Regex Pattern(string pattern) => new(@"\A" + pattern + @"\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    private static readonly Regex Language = Pattern(Id);
    private static readonly Regex Header = Pattern($@"translate +(?<lang>{Id}) +(?<block>{Id}): *(?:#.*)?");
    private static readonly Regex Say = Pattern(
        $@"(?<speaker>(?:(?:{Id}(?:\.{Id})*|{Literal}) +(?:@ +)?(?:-?{Id} +)*(?:@ +(?:-?{Id} +)+)?)?)" +
        $@"(?<text>{Literal})(?<suffix>(?: +nointeract)?(?: +id +{Id})?(?: +with +{Id})?) *(?:#.*)?");
    private static readonly Regex Pair = Pattern($@"(?<kind>old|new) +(?<text>{Literal}) *(?:#.*)?");
    private static readonly Regex Device = Pattern(@"(?i:con|prn|aux|nul|conin\$|conout\$|com[0-9¹²³]|lpt[0-9¹²³])");
    // An SDK say line may have a speaker name, but never a statement keyword instead of a speaker.
    private static readonly HashSet<string> Statements = new(
        "python init early define default image transform screen style label jump call return pass if IF elif else while menu show hide scene play queue stop voice sound pause with translate old new rpy testcase testsuite config window camera layeredimage nvl renpy say expression text add use key button textbutton timer input run".Split(' '));

    internal static bool IsStatement(string keyword) => Statements.Contains(keyword);

    private sealed record Slot(int Line, int Start, string Source);
    private sealed record Template(string Path, string[] Lines, List<Slot> Slots);

    internal static async Task<int> ExportAsync(string inputDirectory, string outputZip,
        Func<string, CancellationToken, Task<string>> translate, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(translate);
        token.ThrowIfCancellationRequested();
        var root = new DirectoryInfo(inputDirectory);
        var language = root.Name;
        if (language.Length > 64 || !Language.IsMatch(language) || language is "None" or "True" or "False")
            throw new InvalidDataException("Expected a Ren'Py language identifier.");
        ValidateName(language);
        ValidateParents(root);
        var destination = Path.GetFullPath(outputZip);
        var parent = Directory.GetParent(destination) ?? throw new InvalidDataException("Missing output folder.");
        ValidateParents(parent);
        ValidateName(Path.GetFileName(destination));
        if (destination.StartsWith(Path.TrimEndingDirectorySeparator(root.FullName) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) || File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("Choose a new output file outside the template tree.");

        // Preflight *all* files before exposing even the first string to a provider.
        var report = new StringBuilder("TranslatorLAB - Ren'Py template export\n");
        var templates = new List<Template>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        int visited = 0;
        foreach (var file in Walk(root, 0))
        {
            var relative = Path.GetRelativePath(root.FullName, file.FullName).Replace('\\', '/');
            if (!paths.Add(relative) || relative.Length > 1024)
                throw new InvalidDataException("Duplicate or oversized template path.");
            if (!file.Extension.Equals(".rpy", StringComparison.OrdinalIgnoreCase))
            {
                if (file.Extension.ToLowerInvariant() is ".zip" or ".rar" or ".7z" or ".rpa" or ".rpi" or ".tar" or ".gz")
                    throw new InvalidDataException("Archives are not template folders.");
                report.AppendLine($"{relative}: skipped non-template file");
                continue;
            }
            await using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > 8 * 1024 * 1024 || (total += input.Length) > 32 * 1024 * 1024)
                throw new InvalidDataException("Template size limit exceeded.");
            var bytes = new byte[input.Length];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            templates.Add(Parse(relative, language, Utf8.GetString(bytes), report, token));
        }
        if (templates.Count == 0) throw new InvalidDataException("No Ren'Py templates found.");

        int count = 0;
        long addedBytes = 0;
        var temporary = Path.Combine(parent.FullName, $".{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            await using (output.ConfigureAwait(false))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true, Utf8))
            {
                foreach (var template in templates)
                {
                    foreach (var slot in template.Slots)
                    {
                        token.ThrowIfCancellationRequested();
                        var value = await RenderAsync(slot.Source, translate, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (value == null)
                        {
                            report.AppendLine($"{template.Path}:{slot.Line + 1}: skipped unsupported text or unsafe translation");
                            continue;
                        }
                        if ((addedBytes += Utf8.GetByteCount(value)) > 64 * 1024 * 1024)
                            throw new InvalidDataException("Translation size limit exceeded.");
                        template.Lines[slot.Line] = template.Lines[slot.Line].Insert(slot.Start, value);
                        if (value == slot.Source || slot.Source.Trim().Length <= 24)
                            report.AppendLine($"{template.Path}:{slot.Line + 1}: review {(value == slot.Source ? "unchanged" : "short text")} | {slot.Source.ReplaceLineEndings(" ")} => {value}");
                        count++;
                    }
                    await WriteEntry(zip, $"game/tl/{language}/{template.Path}", string.Concat(template.Lines), token)
                        .ConfigureAwait(false);
                }
                report.AppendLine($"Written: {count} (machine drafts, review before shipping)");
                await WriteEntry(zip, "TranslatorLAB-report.txt", report.ToString(), token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, false);
            return count;
        }
        finally
        {
            if (created) File.Delete(temporary);
        }

        IEnumerable<FileInfo> Walk(DirectoryInfo directory, int depth)
        {
            if (depth > 32) throw new InvalidDataException("Template tree is too deep.");
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (++visited > 8192) throw new InvalidDataException("Too many template entries.");
                ValidateName(item.Name);
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked template paths are not supported.");
                if (item is DirectoryInfo sub)
                {
                    foreach (var child in Walk(sub, depth + 1)) yield return child;
                }
                else yield return (FileInfo)item;
            }
        }
    }

    private static async Task WriteEntry(ZipArchive archive, string name, string text, CancellationToken token)
    {
        await using var stream = archive.CreateEntry(name).Open();
        await stream.WriteAsync(Utf8.GetBytes(text), token).ConfigureAwait(false);
    }

    private static void ValidateParents(DirectoryInfo directory)
    {
        for (DirectoryInfo? current = directory; current != null; current = current.Parent)
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Missing or linked template path.");
    }

    private static void ValidateName(string name)
    {
        if (name.Length == 0 || name.TrimEnd(' ', '.') != name || name.Any(char.IsControl)
            || name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0
            || Device.IsMatch(name.Split('.')[0].TrimEnd()))
            throw new InvalidDataException("Invalid template path component.");
    }

    private static Template Parse(string path, string language, string source, StringBuilder report, CancellationToken token)
    {
        if (source.Contains('\0') || source.Count(c => c is '\r' or '\n') > 200_000)
            throw new InvalidDataException("Invalid or oversized template.");
        var lines = Regex.Split(source, @"(?<=\n)|(?<=\r)(?!\n)");
        var result = new Template(path, lines, []);
        var originals = new Queue<Match>();
        bool strings = false, inBlock = false;
        for (int i = 0; i < lines.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var raw = lines[i].TrimEnd('\r', '\n');
            int bom = i == 0 && raw.StartsWith('\uFEFF') ? 1 : 0;
            var line = raw[bom..];
            var body = line.TrimStart(' ');
            if (body.Length == 0) continue;
            if (line.Length > 32768) throw Invalid(i);
            if (body.StartsWith('#'))
            {
                if (inBlock && !strings && line.StartsWith("    #", StringComparison.Ordinal))
                {
                    var comment = Say.Match(body[1..].TrimStart(' '));
                    if (comment.Success) originals.Enqueue(comment);
                }
                continue;
            }
            if (line == body)
            {
                if (strings && originals.Count != 0) throw Invalid(i - 1);
                var header = Header.Match(line);
                if (!header.Success || header.Groups["lang"].Value != language ||
                    header.Groups["block"].Value is "python" or "style" or "early" or "None") throw Invalid(i);
                strings = header.Groups["block"].Value == "strings";
                inBlock = true;
                originals.Clear();
                continue;
            }
            if (!inBlock || line.Length - body.Length != 4) throw Invalid(i);
            var statement = (strings ? Pair : Say).Match(body);
            if (!statement.Success) throw Invalid(i);
            if (strings && statement.Groups["kind"].Value == "old")
            {
                if (originals.Count > 0) throw Invalid(i);
                originals.Enqueue(statement);
                continue;
            }
            var speaker = statement.Groups["speaker"].Value;
            if (!strings && Statements.Contains(speaker.Split(' ', '.')[0])) throw Invalid(i);
            if (strings && originals.Count == 0) throw Invalid(i);
            var target = statement.Groups["text"];
            if (!originals.TryDequeue(out var original) ||
                original.Groups["speaker"].Value != speaker ||
                original.Groups["suffix"].Value != statement.Groups["suffix"].Value)
            {
                report.AppendLine($"{path}:{i + 1}: skipped unmatched source");
                continue;
            }
            if (target.Value != "\"\"")
            {
                report.AppendLine($"{path}:{i + 1}: preserved existing translation");
                continue;
            }
            result.Slots.Add(new Slot(i, bom + 4 + target.Index + 1, original.Groups["text"].Value[1..^1]));
        }
        if (strings && originals.Count != 0) throw Invalid(lines.Length - 1);
        if (!inBlock) throw new InvalidDataException($"No translation blocks in {path}.");
        return result;

        InvalidDataException Invalid(int index) => new($"Unsupported Ren'Py template statement at {path}:{index + 1}.");
    }

    private static async Task<string?> RenderAsync(string source, Func<string, CancellationToken, Task<string>> translate,
        CancellationToken token)
    {
        // Decode only escapes emitted by the SDK. Never evaluate interpolation or provider content.
        if (source.Length > 8192) return null;
        var decoded=Unquote(source);
        return decoded==null?null:await TranslateCheckedAsync(decoded,translate,token,escape:true).ConfigureAwait(false);
    }

    internal static ProtectedText? PrepareForTranslation(string text)
    {
        if(text.Length>8192 || text.Any(c=>char.IsControl(c) && c is not ('\n' or '\t')))return null;
        var protectedText = RenPyTextProtector.Protect(text, renPySyntax: true);
        if (protectedText.Tokens.Count > 128 || !RenPyTextProtector.HasSameRenPyControls(text, text)
            || protectedText.Text.IndexOfAny(['[', '{']) >= 0 || string.IsNullOrWhiteSpace(text)) return null;
        return protectedText;
    }

    internal static async Task<string?> TranslateCheckedAsync(string text, Func<string,CancellationToken,Task<string>> translate,
        CancellationToken token, bool escape, ProtectedText? prepared=null)
    {
        var protectedText=prepared??PrepareForTranslation(text);
        if(protectedText==null)return null;
        var proposal = await translate(protectedText.Text, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(proposal) || proposal.Length > 32768 || proposal.IndexOfAny(['[', '{']) >= 0)
            return null;
        var restored = RenPyTextProtector.Restore(proposal, protectedText);
        if (restored is null) return null;
        restored=text[..(text.Length-text.TrimStart().Length)]+restored.Trim()+text[text.TrimEnd().Length..];
        if(restored.Length>32768 || restored.IndexOfAny(['\u2028','\u2029','\uFEFF'])>=0)return null;
        if (!RenPyTextProtector.Protect(restored,renPySyntax:true).Tokens.Values.SequenceEqual(protectedText.Tokens.Values))return null;
        if (!escape) return restored.Any(c=>char.IsControl(c) && c is not ('\n' or '\t')) ? null : restored;
        var output = new StringBuilder();
        foreach (var c in restored)
        {
            if (c is '"' or '\\' || c == ' ' && output.Length > 0 && output[^1] == ' ') output.Append('\\');
            if (c == '\n') output.Append("\\n");
            else if (c == '\t') output.Append("\\u0009");
            else if (char.IsControl(c) || c is '\u2028' or '\u2029' or '\uFEFF') return null;
            else output.Append(c);
        }
        return output.ToString();
    }
}
