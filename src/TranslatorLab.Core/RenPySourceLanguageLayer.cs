using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Paths are relative to game/; Source is the catalog location including game/ and
// an optional archive.rpa! prefix. Statements retain their original indentation.
internal sealed record RenPySourceLanguageFile(string RelativePath, string SourceText, string Source);
internal sealed record RenPySourceDialogueBlock(string Identifier, IReadOnlyList<string> Statements,
    string Source, int Line, string? OriginalSource = null, int? OriginalLine = null);
internal sealed record RenPySourceString(string Original, string Translation, string Source, int Line);

/// <summary>
/// Selects one existing human-authored Ren'Py language layer without executing any
/// game script or loading persistent data. Never treats all tl folders as input.
/// </summary>
internal sealed partial class RenPySourceLanguageLayer
{
    private const long MaximumLayerBytes = 128L * 1024 * 1024;
    private const int MaximumFileBytes = 64 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex Header = new(@"^translate\s+([A-Za-z_][A-Za-z0-9_]*)\s+([A-Za-z_][A-Za-z0-9_.]*)\s*:\s*(?:#.*)?$", RegexOptions.CultureInvariant);
    private static readonly Regex OriginalLocation = new(@"^#\s*(game/[^\r\n:]+\.rpy):(\d+)\s*$", RegexOptions.CultureInvariant);
    private readonly HashSet<string> _originalTexts = new(StringComparer.Ordinal);
    private readonly HashSet<(string Source, int Line)> _originalLocations = [];

    private RenPySourceLanguageLayer(string languageName, string sourceLanguage,
        IReadOnlyList<RenPySourceLanguageFile> files)
    {
        LanguageName = languageName;
        SourceLanguage = sourceLanguage;
        Files = files;
    }

    internal string LanguageName { get; }
    internal string SourceLanguage { get; }
    internal IReadOnlyList<RenPySourceLanguageFile> Files { get; }
    internal IReadOnlyList<RenPySourceDialogueBlock> DialogueBlocks { get; private set; } = [];
    internal IReadOnlyList<RenPySourceString> Strings { get; private set; } = [];
    internal IReadOnlyList<CatalogEntry> CatalogEntries { get; private set; } = [];

    internal static RenPySourceLanguageLayer? Load(string gameDirectory, string sourceLanguage,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLanguage);
        cancellationToken.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(gameDirectory);
        if (!Directory.Exists(root)) return null;
        var aliases = LanguageAliases(sourceLanguage);
        if (aliases.Count == 0) return null;
        var tlDirectory = Path.Combine(root, "tl");
        if (Directory.Exists(tlDirectory))
        {
            if ((File.GetAttributes(tlDirectory) & FileAttributes.ReparsePoint) != 0)
                throw Error("来源语言目录是外部链接，暂不支持安全读取", "tl");
            foreach (var directory in Directory.EnumerateDirectories(tlDirectory))
                if (aliases.Contains(Path.GetFileName(directory)) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    throw Error("来源语言目录是外部链接，暂不支持安全读取", "tl/" + Path.GetFileName(directory));
        }
        // Loose files shadow archive entries exactly as they do in Ren'Py. Two
        // different archives providing the same virtual path are ambiguous here.
        var scripts = new Dictionary<string, (byte[]? Bytes, string Source, bool Loose)>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        bool Include(string path)
        {
            var normalized = path.Replace('\\', '/');
            if (normalized.StartsWith("game/", StringComparison.OrdinalIgnoreCase)) normalized = normalized[5..];
            var segments = normalized.Split('/');
            if (segments.Length < 3 || !segments[0].Equals("tl", StringComparison.OrdinalIgnoreCase)
                || !aliases.Contains(segments[1])) return false;
            ValidateRelativePath(normalized);
            return normalized.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase);
        }
        string VirtualPath(string path)
        {
            var normalized = path.Replace('\\', '/');
            return normalized.StartsWith("game/", StringComparison.OrdinalIgnoreCase) ? normalized[5..] : normalized;
        }
        void Add(string path, byte[]? bytes, string source, bool loose)
        {
            path = VirtualPath(path);
            if (scripts.TryGetValue(path, out var previous))
            {
                if (!loose && previous.Loose) return;
                if (loose == previous.Loose)
                    throw Error("同一来源语言脚本存在冲突路径", source);
                totalBytes -= previous.Bytes?.LongLength ?? 0;
            }
            totalBytes += bytes?.LongLength ?? 0;
            if (totalBytes > MaximumLayerBytes) throw Error("来源语言层超出安全大小限制", source);
            scripts[path] = (bytes, source, loose);
        }
        foreach (var path in GameTextCatalogScanner.EnumerateFiles(root, cancellationToken).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (!Include(relative)) continue;
            if (new FileInfo(path).Length > MaximumFileBytes) throw Error("来源语言脚本超出安全大小限制", "game/" + relative);
            Add(relative, path.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) ? File.ReadAllBytes(path) : null,
                "game/" + relative, true);
        }
        foreach (var archive in GameTextCatalogScanner.EnumerateFiles(root, cancellationToken)
            .Where(path => path.EndsWith(".rpa", StringComparison.OrdinalIgnoreCase)
                && !GameTextCatalogScanner.IsRenPyTranslationOutput(Path.GetRelativePath(root, path)))
            .Order(StringComparer.Ordinal))
        {
            foreach (var item in GameTextCatalogScanner.ReadRenPySourceArchiveFiles(archive, Include, cancellationToken))
                Add(item.Key, item.Value, "game/" + Path.GetRelativePath(root, archive).Replace('\\', '/') + "!" + item.Key.Replace('\\', '/'), false);
        }
        if (scripts.Count == 0) return null;
        var names = scripts.Keys.Select(path => path.Split('/')[1]).Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length != 1) throw Error("发现多个匹配的来源语言层，无法确定使用哪一个", "tl");
        foreach (var item in scripts.Where(item => item.Key.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase)))
        {
            if (!scripts.ContainsKey(item.Key[..^1]))
                throw Error("来源语言层只有编译后的 RPYC，暂不能安全恢复对白块；需要相应 RPY 源文件，不会回退为原始语言", item.Value.Source);
        }
        var files = scripts.Where(item => item.Key.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => new RenPySourceLanguageFile(item.Key, Decode(item.Value.Bytes!, item.Value.Source), item.Value.Source)).ToArray();
        var layer = new RenPySourceLanguageLayer(names[0], sourceLanguage, files);
        layer.Parse(cancellationToken);
        return layer;
    }

    private static readonly Regex CatalogHeader = new(
        @"^translate\s+([A-Za-z_][A-Za-z0-9_]*)\s+([\p{L}_][\p{L}\p{M}\p{Nd}_.]*)\s*:\s*(?:#.*)?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private void Parse(CancellationToken cancellationToken, bool catalogOnly=false)
    {
        var blocks = new List<RenPySourceDialogueBlock>();
        var strings = new List<RenPySourceString>();
        var entries = new List<CatalogEntry>();
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var stringValues = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Files)
        {
            var lines = file.SourceText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            string? originalSource = null;
            int? originalLine = null;
            for (var index = 0; index < lines.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = lines[index].Trim();
                if (text.Length == 0 || text.StartsWith('#'))
                {
                    var location = OriginalLocation.Match(text);
                    if (location.Success)
                    {
                        ValidateRelativePath(location.Groups[1].Value);
                        originalSource = location.Groups[1].Value;
                        originalLine = int.TryParse(location.Groups[2].Value, out var number) && number > 0 ? number : null;
                    }
                    index++;
                    continue;
                }
                var match = (catalogOnly ? CatalogHeader : Header).Match(text);
                if (catalogOnly && (char.IsWhiteSpace(lines[index][0]) || !match.Success
                    || match.Groups[1].Value!=LanguageName || match.Groups[2].Value is "style" or "python"))
                {
                    // Index only literal text. Never export or execute content
                    // from a layer that did not pass the strict loader.
                    originalSource=null;
                    originalLine=null;
                    index++;
                    continue;
                }
                if (char.IsWhiteSpace(lines[index][0]) || !match.Success
                    || match.Groups[1].Value != LanguageName)
                    throw Error("来源语言脚本含无法安全继承的语句或其他语言块", file.Source, index + 1);
                var identifier = match.Groups[2].Value;
                if (identifier is "python" or "style")
                    throw Error("来源语言层包含需要执行的 Python 或样式逻辑，暂不支持安全继承", file.Source, index + 1);
                var headerLine = index + 1;
                var start = ++index;
                while (index < lines.Length && (string.IsNullOrWhiteSpace(lines[index])
                    || char.IsWhiteSpace(lines[index][0]) || lines[index].TrimStart().StartsWith('#'))) index++;
                // A generated location comment directly above the next header
                // belongs to that next block, not to the current body.
                var end = index;
                while (end > start && (string.IsNullOrWhiteSpace(lines[end - 1]) || lines[end - 1].TrimStart().StartsWith('#'))) end--;
                var body = lines[start..end];
                if (identifier == "strings")
                {
                    try { ParseStrings(file.Source,body,start,strings,entries,stringValues); }
                    catch (InvalidDataException) when (catalogOnly)
                    {
                        // A malformed string table should not erase unrelated dialogue.
                        // Drop the whole table, including any partial old/new pair.
                        strings.Clear();
                        entries.RemoveAll(entry=>entry.Context=="translate:strings");
                        stringValues.Clear();
                    }
                }
                else
                {
                    if (!catalogOnly && !identifiers.Add(identifier)) throw Error("来源语言层存在重复的对白标识", file.Source, headerLine);
                    if (!catalogOnly && body.All(line => string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')))
                        throw Error("来源语言对白块为空", file.Source, headerLine);
                    blocks.Add(new(identifier, body, file.Source, headerLine, originalSource, originalLine));
                    if (originalSource is not null && originalLine is not null)
                        _originalLocations.Add((originalSource, originalLine.Value));
                    GameTextCatalogScanner.ScanRenPyLines(body, file.Source, "translate:" + identifier, entries, cancellationToken, start);
                    foreach (var line in body.Where(line => line.TrimStart().StartsWith('#')))
                    {
                        var originals = new List<CatalogEntry>();
                        GameTextCatalogScanner.ScanRenPyLines([line.TrimStart()[1..].TrimStart()], file.Source, "original", originals, cancellationToken);
                        foreach (var original in originals) _originalTexts.Add(original.Text);
                    }
                }
                originalSource = null;
                originalLine = null;
                // Revisit trailing comments so the next block retains its source hint.
                index = end;
            }
        }
        if (blocks.Count == 0 && strings.Count == 0)
            throw Error("来源语言层没有可读取的对白或字符串", "tl/" + LanguageName);
        DialogueBlocks = blocks;
        Strings = strings;
        CatalogEntries = entries.Where(entry => IsCompatibleSourceText(entry.Text, SourceLanguage)).ToArray();
    }

    private void ParseStrings(string source, string[] body, int offset, List<RenPySourceString> strings,
        List<CatalogEntry> entries, Dictionary<string, string> values)
    {
        string? old = null;
        for (var i = 0; i < body.Length; i++)
        {
            var text = body[i].Trim();
            if (text.Length == 0 || text.StartsWith('#')) continue;
            if (text.StartsWith("old ", StringComparison.Ordinal) && old is null)
                old = ReadLiteral(text[4..], source, offset + i + 1);
            else if (text.StartsWith("new ", StringComparison.Ordinal) && old is not null)
            {
                var value = ReadLiteral(text[4..], source, offset + i + 1);
                if (values.TryGetValue(old, out var previous))
                {
                    if (previous != value) throw Error("来源语言层存在冲突的字符串译文", source, offset + i + 1);
                }
                else
                {
                    values.Add(old, value);
                    strings.Add(new(old, value, source, offset + i + 1));
                    if (!string.IsNullOrWhiteSpace(value)) entries.Add(new("ui", value, "translate:strings", source, "line:" + (offset + i + 1).ToString(CultureInfo.InvariantCulture)));
                }
                _originalTexts.Add(old);
                old = null;
            }
            else throw Error("来源语言层的 old/new 字符串无法安全解析", source, offset + i + 1);
        }
        if (old is not null) throw Error("来源语言层缺少配对的 new 字符串", source, offset + body.Length);
    }

    internal bool ShouldKeepBaseEntry(CatalogEntry entry)
    {
        if (!IsCompatibleSourceText(entry.Text, SourceLanguage) || _originalTexts.Contains(entry.Text)) return false;
        if (entry.Node.StartsWith("line:", StringComparison.Ordinal)
            && int.TryParse(entry.Node[5..], out var number) && _originalLocations.Contains((entry.Source, number))) return false;
        return true;
    }

    internal static bool IsCompatibleSourceText(string text, string sourceLanguage)
    {
        // This is a conservative script mismatch check, not a language detector.
        // Interpolation identifiers and markup are not evidence of source language.
        var plain = Regex.Replace(text, @"\{[^{}\r\n]*\}|\[[^\[\]\r\n]*\]", "");
        bool hangul = plain.Any(c => c is >= '\uAC00' and <= '\uD7AF' or >= '\u1100' and <= '\u11FF' or >= '\u3130' and <= '\u318F');
        bool kana = plain.Any(c => c is >= '\u3040' and <= '\u30FF');
        bool han = plain.Any(c => c is >= '\u3400' and <= '\u9FFF');
        bool cyrillic = plain.Any(c => c is >= '\u0400' and <= '\u052F');
        return sourceLanguage.Replace('_', '-').Split('-')[0].ToLowerInvariant() switch
        {
            "en" or "de" or "fr" or "es" or "it" or "pt" => !hangul && !kana && !han && !cyrillic,
            "ru" => !hangul && !kana && !han,
            "ja" => !hangul && !cyrillic,
            "zh" => !hangul && !kana && !cyrillic,
            "ko" => !kana && !cyrillic,
            _ => true,
        };
    }

    internal static HashSet<string> LanguageAliases(string code)
    {
        var normalized = code.Replace('_', '-').ToLowerInvariant();
        var values = normalized switch
        {
            "en" or "en-us" or "en-gb" => new[] { "english", "en", "eng", "en_us", "en_gb" },
            "zh" or "zh-cn" or "zh-hans" => ["schinese", "zhcn", "chinese_simplified", "simplified_chinese", "simplifiedchinese", "zh_cn", "zh_hans", "chs", "simpch", "chinese", "zh", "cn", "chinae", "chinacl"],
            "zh-tw" or "zh-hk" or "zh-hant" => ["tchinese", "zhtw", "chinese_traditional", "traditional_chinese", "traditionalchinese", "zh_tw", "zh_hant", "cht", "tradch"],
            "ja" or "ja-jp" => ["japanese", "ja", "jp", "jpn", "ja_jp"],
            "ko" or "ko-kr" => ["korean", "ko"],
            "ru" or "ru-ru" => ["russian", "ru"],
            "de" or "de-de" => ["german", "de"],
            "fr" or "fr-fr" => ["french", "fr"],
            "es" or "es-es" => ["spanish", "es"],
            "it" or "it-it" => ["italian", "it"],
            "pt" or "pt-br" or "pt-pt" => ["portuguese", "pt"],
            _ => HyLanguageCatalog.Find(code) is { } language
                ? new[] { language.Code.ToLowerInvariant(), language.EnglishName.Replace(' ', '_').ToLowerInvariant() }
                : Array.Empty<string>(),
        };
        return new(values, StringComparer.OrdinalIgnoreCase);
    }

    private static string Decode(byte[] bytes, string source)
    {
        try { return Utf8.GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { throw Error("来源语言脚本不是有效的 UTF-8", source); }
    }

    private static void ValidateRelativePath(string path)
    {
        if (path.Length > 1024 || path.Contains(':') || path.Contains('\0') || path.StartsWith('/')
            || path.Split('/').Any(part => part.Length == 0 || part is "." or ".."))
            throw Error("来源语言层含不安全的相对路径", "tl");
    }

    internal static string ReadLiteral(string text, string source, int line)
    {
        text = text.Trim();
        int index = text.Length > 0 && text[0] is 'u' or 'U' ? 1 : 0;
        if (index >= text.Length || text[index] is not ('\'' or '"')) throw Error("来源字符串必须是普通文字常量", source, line);
        var quote = text[index++];
        if (index + 1 < text.Length && text[index] == quote && text[index + 1] == quote)
            throw Error("来源语言层暂不支持多行三引号字符串", source, line);
        var value = new StringBuilder();
        while (index < text.Length)
        {
            var c = text[index++];
            if (c == quote)
            {
                var tail = text[index..].TrimStart();
                if (tail.Length != 0 && !tail.StartsWith('#')) throw Error("来源字符串包含无法安全解析的表达式", source, line);
                return value.ToString();
            }
            if (c != '\\') { value.Append(c); continue; }
            if (index >= text.Length) break;
            c = text[index++];
            if (c is 'x' or 'u' or 'U')
            {
                var digits = c == 'x' ? 2 : c == 'u' ? 4 : 8;
                if (index + digits > text.Length || !int.TryParse(text.AsSpan(index, digits), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var scalar) || scalar < 0 || scalar > 0x10ffff)
                    throw Error("来源字符串的 Unicode 转义无效", source, line);
                if (scalar <= 0xffff) value.Append((char)scalar); else value.Append(char.ConvertFromUtf32(scalar));
                index += digits;
            }
            else if (c is 'n' or 'r' or 't' or 'b' or 'f' or 'v' or 'a' or '\\' or '\'' or '"')
                value.Append(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', 'v' => '\v', 'a' => '\a', _ => c });
            else { value.Append('\\'); value.Append(c); }
        }
        throw Error("来源字符串未正确结束", source, line);
    }

    private static InvalidDataException Error(string message, string source, int? line = null)
        => new(message + "：" + source + (line is null ? "" : ":" + line.Value.ToString(CultureInfo.InvariantCulture)));
}
