using System.Text;
using System.Text.RegularExpressions;
using static TranslatorLab.App.CreatorRenPy;

namespace TranslatorLab.App;

// Import data, never scripts. A target package may contain a mixture of real
// translations, blank templates and custom logic. Its presence is not evidence
// that the whole game has been translated.
internal static class RenPyBundledTarget
{
    private const string Literal = """(?:"(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*')""";
    private static readonly Regex Header = Pattern(@"translate +(?<language>" + Id + @") +(?<id>[A-Za-z_][A-Za-z_0-9.]*) *: *(?:#.*)?");
    private static readonly Regex Location = Pattern(@"# *(?<file>game/[^:\r\n]+\.rpy):(?<line>[0-9]+) *");
    private static readonly Regex Pair = Pattern(@"(?<kind>old|new) +(?<text>" + Literal + @") *(?:#.*)?");
    private static readonly Regex Say = Pattern(@"(?:(?<who>" + Id + @"(?:\." + Id + @")*) +)?(?<text>" + Literal + @") *(?:#.*)?");
    private static readonly Regex Integers = new(@"[+-]?[0-9]+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly UTF8Encoding Utf8 = new(false,true);

    private sealed record Speech(string Who,string Text);
    private sealed record Cue(Speech? Comment,Speech Line);
    private sealed record Translation(string? OriginalSource,int? OriginalLine,List<Cue> Cues, bool Compiled = false);

    internal static int Import(string gameDirectory, string source, string target, string? targetName,
        RenPySourceLanguageLayer? sourceLayer, IReadOnlyList<CatalogEntry> rows, TranslationCache cache,
        string layer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (rows.Count == 0 || source == target || string.IsNullOrEmpty(targetName)
            || targetName == sourceLayer?.LanguageName
            || RenPyLanguageInventory.IsManagedPath(targetName) || !Directory.Exists(gameDirectory)) return 0;
        if (layer.Length > 0 && (!RenPyNativeLanguageContext.TryRead(layer,out var language,out var context)
            || context.Length != 0 || language != (sourceLayer?.LanguageName ?? ""))) return 0;

        var strings = new Dictionary<string,string?>(StringComparer.Ordinal);
        var blocks = new Dictionary<string,Translation?>(StringComparer.Ordinal);
        try
        {
            if (target == "zh-TW" && RenPyAutoLanguage.IsGenericChinese(targetName))
            {
                if (RenPyLanguageVariant.Detect(gameDirectory,targetName,token) != "zh-TW") return 0;
            }
            else if (!RenPySourceLanguageLayer.LanguageAliases(target).Contains(targetName)) return 0;
            var scanner = new GameTextCatalogScanner();
            foreach (var (file,bytes) in ReadFiles(gameDirectory,targetName,token))
            {
                if (file.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase))
                {
                    IReadOnlyList<RenPyCompiledDialogue.Visible> items;
                    try { items = scanner.CompiledLanguageRows(bytes,file,targetName,token); }
                    catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { continue; }
                    foreach (var item in items)
                    {
                        token.ThrowIfCancellationRequested();
                        if (strings.Count + blocks.Count > 250_000) throw new InvalidDataException();
                        var value = TextIdentity.Canonicalize(item.Text);
                        if (item.Kind == "ui" && item.Original is { Length: > 0 } text)
                        {
                            var key = TextIdentity.Canonicalize(text);
                            if (!strings.TryAdd(key,value)) strings[key] = null;
                        }
                        else if (item.Kind == "dialogue" && item.TranslationId is { Length: > 0 and <= 256 } id)
                        {
                            var script = new Translation(null,null,[new(null,new("",value))],Compiled:true);
                            if (!blocks.TryAdd(id,script)) blocks[id] = null;
                        }
                    }
                }
                else
                {
                    string text;
                    try { text = Utf8.GetString(bytes).TrimStart('\uFEFF'); }
                    catch (DecoderFallbackException) { continue; }
                    var head = text.AsSpan(0,Math.Min(text.Length,512));
                    if (head.Contains("# TranslatorLAB",StringComparison.Ordinal)
                        || head.Contains("# EN-CN Live Translator",StringComparison.Ordinal)) continue;
                    ReadTranslations(text,targetName,strings,blocks,token);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or DecoderFallbackException or RegexMatchTimeoutException)
        {
            // An incomplete inventory cannot rule out duplicate keys. Nothing
            // has been published yet, so ordinary translation remains available.
            return 0;
        }
        if (strings.Count == 0 && blocks.Count == 0) return 0;

        var byText = new Dictionary<(bool Dialogue,string Text),CatalogEntry?>();
        var byLocation = new Dictionary<(string File,int Line),CatalogEntry?>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.Kind is not ("ui" or "menu" or "name" or "dialogue")) continue;
            var text = TextIdentity.Canonicalize(row.Text);
            if (text.Length is 0 or > 8192) continue;
            var entry = row with {Text=text};
            var key = (row.Kind == "dialogue",text);
            // The publication key serves all locations in this layer. A
            // location hint cannot safely disambiguate two different scenes.
            if (!byText.TryAdd(key,entry)) byText[key] = null;
            if (key.Item1 && row.Node.StartsWith("line:",StringComparison.Ordinal)
                && int.TryParse(row.Node.AsSpan(5),out var line))
            {
                var file = row.Source.Replace('\\','/');
                var sep = file.LastIndexOf('!');
                if (sep >= 0)
                {
                    file = file[(sep+1)..];
                    if (!file.StartsWith("game/",StringComparison.Ordinal)) file = "game/" + file;
                }
                if (file.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase)) file=file[..^1];
                if (!byLocation.TryAdd((file,line),entry)) byLocation[(file,line)] = null;
            }
        }

        var candidates = new Dictionary<(string Kind,string Text),string?>();
        void Offer(bool dialogue,string text,string value)
        {
            if (byText.GetValueOrDefault((dialogue,text)) is not { } row) return;
            var key = (row.Kind,row.Text);
            if (!candidates.TryAdd(key,value)) candidates[key] = null;
        }

        var sourceStrings = new Dictionary<string,string?>(StringComparer.Ordinal);
        var compiledSource = new Dictionary<string,CatalogEntry?>(StringComparer.Ordinal);
        if (sourceLayer != null)
        {
            foreach (var item in sourceLayer.Strings)
            {
                token.ThrowIfCancellationRequested();
                var old = TextIdentity.Canonicalize(item.Original);
                if (!sourceStrings.TryAdd(old,item.Translation)) sourceStrings[old] = null;
            }
            foreach (var row in sourceLayer.CatalogEntries)
            {
                token.ThrowIfCancellationRequested();
                if (row.Kind != "dialogue" || !row.Context.StartsWith("translate:",StringComparison.Ordinal)
                    || !row.Source.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase)) continue;
                var id = row.Context["translate:".Length..];
                if (id is "" or "compiled") continue;
                if (!compiledSource.TryAdd(id,row)) compiledSource[id] = null;
            }
        }
        foreach (var (old,value) in strings)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(value) || old == value) continue;
            var text = sourceStrings.TryGetValue(old,out var translated) ? translated : old;
            if (!string.IsNullOrWhiteSpace(text)) Offer(false,TextIdentity.Canonicalize(text),value);
        }

        var sourceBlocks = sourceLayer?.DialogueBlocks.ToDictionary(b=>b.Identifier,StringComparer.Ordinal);
        foreach (var (id,block) in blocks)
        {
            token.ThrowIfCancellationRequested();
            if (block == null) continue;
            if (compiledSource.TryGetValue(id,out var compiled))
            {
                if (compiled == null || block.Cues.Count != 1 || sourceBlocks!.ContainsKey(id)) continue;
                var src = TextIdentity.Canonicalize(compiled.Text);
                if (byText.GetValueOrDefault((true,src))?.Source == compiled.Source)
                    Offer(true,src,block.Cues[0].Line.Text);
                continue;
            }
            if (sourceBlocks?.GetValueOrDefault(id) is { } original)
            {
                // Two languages over the same base game. Match translate IDs
                // and the complete ordered speaker sequence, never proximity.
                if (original.OriginalSource != null && block.OriginalSource != null
                    && (original.OriginalSource != block.OriginalSource || original.OriginalLine != block.OriginalLine)) continue;
                var cues = ReadSpeech(original.Statements,token);
                if (cues == null || cues.Count != block.Cues.Count
                    || cues.Where((x,i)=>!block.Compiled && x.Line.Who != block.Cues[i].Line.Who
                        || x.Comment != null && block.Cues[i].Comment != null && x.Comment != block.Cues[i].Comment).Any()) continue;
                for (int i=0;i<cues.Count;i++)
                {
                    var src = cues[i].Line.Text;
                    if (block.Cues[i].Comment?.Text == block.Cues[i].Line.Text) continue;
                    if (byText.GetValueOrDefault((true,src))?.Source == original.Source)
                        Offer(true,src,block.Cues[i].Line.Text);
                }
                continue;
            }
            if (block.OriginalSource is { } path && block.OriginalLine is int position)
            {
                var row = byLocation.GetValueOrDefault((path,position));
                if (row == null || block.Cues[0].Comment is { } comment && comment.Text != row.Text) continue;
                if (block.Cues.Count == 1)
                {
                    Offer(true,row.Text,block.Cues[0].Line.Text);
                    continue;
                }
            }
            // Generated base-language comments are safe only for exact,
            // unique inventory rows. Never use them to guess a different TL.
            foreach (var cue in block.Cues)
                if (cue.Comment is { } src && byText.GetValueOrDefault((true,src.Text)) is { } row
                    && !row.Context.StartsWith("translate:",StringComparison.Ordinal))
                    Offer(true,src.Text,cue.Line.Text);
        }

        var count = 0;
        foreach (var (key,value) in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (value == null || !Safe(key.Text,value,target)
                || cache.TryGetEntry(source,target,key.Kind,layer,key.Text,out _)) continue;
            if (cache.Publish(source,target,key.Kind,layer,key.Text,value,
                TranslationResultQuality.MachineDraft,replaceEqualQuality:false).StateChanged) count++;
        }
        return count;
    }

    private static bool Safe(string text,string value,string target)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192 || text.Equals(value,StringComparison.OrdinalIgnoreCase)
            || !RenPyTextProtector.HasSameRenPyControls(text,value)) return false;
        var a = RenPyTextProtector.Protect(text,renPySyntax:true);
        var b = RenPyTextProtector.Protect(value,renPySyntax:true);
        if (!a.Tokens.Values.SequenceEqual(b.Tokens.Values,StringComparer.Ordinal)
            || !Integers.Matches(a.Text).Select(m=>m.Value).SequenceEqual(Integers.Matches(b.Text).Select(m=>m.Value))) return false;
        var plain = Regex.Replace(b.Text,@"__RPT[A-Za-z0-9_]*__","",RegexOptions.NonBacktracking);
        if (!plain.Any(char.IsLetter) || !RenPySourceLanguageLayer.IsCompatibleSourceText(plain,target)) return false;
        return target switch
        {
            "zh-CN" or "zh-TW" => NativeTextPolicy.IsAlreadyChinese(plain,target),
            "ja" => plain.Any(c=>c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff'),
            "ko" => plain.Any(c=>c is >= '\uac00' and <= '\ud7af'),
            "ru" => plain.Any(c=>c is >= '\u0400' and <= '\u052f'),
            "en" => plain.Any(char.IsAsciiLetter),
            _ => !TargetLanguageValidation.HasUnexpectedKoreanText(text,value,target),
        };
    }

    private static string? Decode(Match match)
    {
        string value = match.Groups["text"].Value;
        if (value.Length is < 2 or > 8194 || Unquote(value[1..^1]) is not { } text
            || text.Any(c=>char.IsControl(c) && c is not ('\n' or '\t'))) return null;
        return TextIdentity.Canonicalize(text);
    }

    private static List<Cue>? ReadSpeech(IEnumerable<string> lines,CancellationToken token)
    {
        List<Cue> result = [];
        Speech? original = null;
        foreach (var raw in lines)
        {
            token.ThrowIfCancellationRequested();
            var line = raw.Trim();
            if (line.Length == 0) continue;
            bool comment = line.StartsWith('#');
            if (comment) line = line[1..].TrimStart();
            var match = Say.Match(line);
            if (!match.Success)
            {
                if (comment) continue;
                return null;
            }
            var who = match.Groups["who"].Value;
            if (IsStatement(who.Split('.')[0]) || Decode(match) is not { } text) return null;
            var speech = new Speech(who,text);
            if (comment)
            {
                if (original != null) return null;
                original = speech;
            }
            else
            {
                if (original != null && original.Who != who || result.Count >= 512) return null;
                result.Add(new(original,speech));
                original = null;
            }
        }
        return original == null && result.Count != 0 ? result : null;
    }

    private static void ReadTranslations(string file,string language,Dictionary<string,string?> strings,
        Dictionary<string,Translation?> blocks,CancellationToken token)
    {
        if (file.Contains('\0') || file.Contains("\"\"\"",StringComparison.Ordinal)
            || file.Contains("'''",StringComparison.Ordinal)) return;
        if (file.AsSpan().Count('\n') > 500_000 || file.AsSpan().Count('\r') > 500_000) throw new InvalidDataException();
        var lines = file.Replace("\r\n","\n").Replace('\r','\n').Split('\n');
        for (int i=0;i<lines.Length;)
        {
            token.ThrowIfCancellationRequested();
            if (strings.Count + blocks.Count > 250_000) throw new InvalidDataException();
            int at = i++;
            if (lines[at].Length > 16384 || !lines[at].StartsWith("translate ",StringComparison.Ordinal)) continue;
            var header = Header.Match(lines[at]);
            if (!header.Success || header.Groups["language"].Value != language) continue;
            var id = header.Groups["id"].Value;
            int start = i;
            while (i < lines.Length && (lines[i].Length == 0 || char.IsWhiteSpace(lines[i][0]) || lines[i][0] == '#'))
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                i++;
            }
            if (id is "python" or "style" or "early" or "None" || i-start > 200_000) continue;
            if (id == "strings")
            {
                string? old = null;
                int indent = -1;
                for (int j=start;j<i;j++)
                {
                    token.ThrowIfCancellationRequested();
                    var line = lines[j].TrimStart();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    if (indent < 0) indent=lines[j].Length-line.Length;
                    var part = line.Length <= 16384 && lines[j].Length-line.Length == indent
                        ? Pair.Match(line.TrimEnd()) : Match.Empty;
                    if (!part.Success || Decode(part) is not { } text) { old = null; continue; }
                    if (part.Groups["kind"].Value == "old") old = text;
                    else
                    {
                        if (!string.IsNullOrEmpty(old) && !strings.TryAdd(old,text)) strings[old] = null;
                        old = null;
                    }
                }
                continue;
            }
            if (blocks.ContainsKey(id)) { blocks[id] = null; continue; }
            int previous = at-1;
            while (previous>=0 && string.IsNullOrWhiteSpace(lines[previous])) previous--;
            var location = previous >= 0 ? Location.Match(lines[previous]) : Match.Empty;
            string? source = location.Success ? location.Groups["file"].Value : null;
            int? number = int.TryParse(location.Groups["line"].Value,out var n) && n > 0 ? n : null;
            var speech = ReadSpeech(lines[start..i],token);
            blocks[id] = speech == null ? null : new Translation(source,number,speech);
        }
    }

    internal static IReadOnlyList<string> ReadCandidateStrings(string text,string language,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var head = text.AsSpan(0,Math.Min(text.Length,512));
        if (head.Contains("# TranslatorLAB",StringComparison.Ordinal)
            || head.Contains("# EN-CN Live Translator",StringComparison.Ordinal)) return [];
        var strings = new Dictionary<string,string?>(StringComparer.Ordinal);
        var blocks = new Dictionary<string,Translation?>(StringComparer.Ordinal);
        ReadTranslations(text.TrimStart('\uFEFF'),language,strings,blocks,token);
        var result = new List<string>();
        foreach (var (old,value) in strings)
            if (!string.IsNullOrWhiteSpace(value) && old != value) result.Add(value);
        foreach (var block in blocks.Values)
        {
            token.ThrowIfCancellationRequested();
            if (block == null) continue;
            foreach (var cue in block.Cues)
                if (cue.Line.Text.Length != 0 && cue.Comment?.Text != cue.Line.Text) result.Add(cue.Line.Text);
        }
        return result;
    }

    internal static IEnumerable<KeyValuePair<string,byte[]>> ReadFiles(string root,string language,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const int limit = 128 * 1024 * 1024;
        if (language.Length is 0 or > 128 || language.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='_')
            || RenPyLanguageInventory.IsManagedPath(language) || !Directory.Exists(root)) yield break;
        var files = new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        var prefix = "tl/"+language+"/";
        static string Normalize(string path)
        {
            var key = path.Replace('\\','/');
            return key.StartsWith("game/",StringComparison.OrdinalIgnoreCase) ? key[5..] : key;
        }
        bool Include(string path)
        {
            string key=Normalize(path);
            return key.StartsWith(prefix,StringComparison.Ordinal)
                && (key.EndsWith(".rpy",StringComparison.OrdinalIgnoreCase) || key.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase))
                && !RenPyLanguageInventory.IsManagedPath(key) && !key.Split('/').Any(p=>p is "." or ".." or "");
        }
        var loose = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name,byte[] data)
        {
            if (data.Length>limit/2 || (total+=data.Length)>limit || files.Count>=8192 || !files.TryAdd(name,data))
                throw new InvalidDataException();
        }
        var tl = Path.Combine(root,"tl");
        var folder = Path.Combine(tl,language);
        if (Directory.Exists(tl) && File.GetAttributes(tl).HasFlag(FileAttributes.ReparsePoint)
            || Directory.Exists(folder) && File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) yield break;
        foreach (var path in GameTextCatalogScanner.EnumerateFiles(folder,token))
        {
            var key = Normalize(Path.GetRelativePath(root,path));
            if (!Include(key)) continue;
            if (new FileInfo(path).Length > limit/2) throw new InvalidDataException();
            Add(key,File.ReadAllBytes(path));
            loose.Add(key);
        }
        foreach (var path in Directory.EnumerateFiles(root,"*.rpa").Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var (name,data) in GameTextCatalogScanner.ReadRenPySourceArchiveFiles(path,Include,token,includeCompiled:true))
                if (data != null && !loose.Contains(Normalize(name))) Add(Normalize(name),data);
        }
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file.Key.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase) && files.ContainsKey(file.Key[..^1])) continue;
            yield return file;
        }
    }
}
