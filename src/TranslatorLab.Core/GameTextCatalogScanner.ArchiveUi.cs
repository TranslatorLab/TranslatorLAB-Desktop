using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class GameTextCatalogScanner
{
    // Use only the original keys repeated in independent native string tables
    // within this RPA. Neither localized values nor unused keys become entries.
    private ArchiveUi? ReadArchiveUi(Stream archive, IReadOnlyDictionary<string,IReadOnlyList<RpaChunk>> index,
        uint key, string archiveSource, CancellationToken token)
    {
        var first = new Dictionary<string,string>(StringComparer.Ordinal);
        var confirmed = new HashSet<string>(StringComparer.Ordinal);
        int files = 0, chars = 0;
        foreach (var (file,chunks) in index)
        {
            token.ThrowIfCancellationRequested();
            if (!file.StartsWith("tl/",StringComparison.Ordinal) || !file.EndsWith(".rpyc",StringComparison.Ordinal)
                || file.EndsWith("/common.rpyc",StringComparison.OrdinalIgnoreCase)
                || file.Contains("..",StringComparison.Ordinal) || index.ContainsKey(file[..^1])) continue;
            var end = file.IndexOf('/',3);
            if (end is <4 or >67) continue;
            var language = file[3..end];
            if (!BareIdentifierRegex.IsMatch(language) || language.StartsWith("live_translator_",StringComparison.OrdinalIgnoreCase)
                || IsRenPyTranslationOutput(file[(end+1)..])) continue;
            if (++files>128 || chars>8*1024*1024) break;
            if (chunks.Any(c=>(c.Length^key)>8388608)) continue;
            try
            {
                if (ReadRpaEntry(archive,chunks,key) is not {Length:>0 and <=8388608} bytes) continue;
                foreach (var row in CompiledLanguageRows(bytes,archiveSource+"!"+file,language,token))
                {
                    token.ThrowIfCancellationRequested();
                    if (row.Kind!="ui" || row.Original is not {Length:>0 and <=8192} original) continue;
                    if ((chars+=original.Length)>8*1024*1024 || first.Count>=100000) break;
                    if (!first.TryAdd(original,language) && first[original]!=language) confirmed.Add(original);
                }
            }
            catch (Exception e) when (IsRecoverableCatalogException(e))
            {
                // A malformed optional table must never prevent a base scan.
            }
        }
        return confirmed.Count==0 ? null : new ArchiveUi(confirmed);
    }

    // Collected by the inert AST reader. The caller consumes this only after STOP,
    // and never for a localization subtree or a source-shadowed compiled script.
    internal sealed class ScreenExpressions
    {
        internal readonly HashSet<string> Raw = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Hidden = new(StringComparer.Ordinal);
        internal readonly List<(string Code,int Offset,bool Block)> Values = [];
        private readonly HashSet<string> observed = new(ReferenceEqualityComparer.Instance);
        private int remaining=8*1024*1024;

        internal void Observe(string? code,int offset,bool block=false)
        {
            if (code is not {Length:>0 and <=MaximumCatalogTextChars} || code.Length>remaining
                || observed.Count>=65536 || Values.Count>=32768 || !observed.Add(code)) return;
            remaining-=code.Length;
            Raw.Add(NormalizeText(code));
            if (code.AsSpan().IndexOfAny('"','\'')>=0) Values.Add((code,offset,block));
        }

        internal void Hide(string expression)
        {
            if (expression.Length<=1024 && Hidden.Count<32768) Hidden.Add(expression.Trim());
        }

        internal void Use(string? target,string argument,bool languageChoice)
        {
            if (languageChoice) Hide(argument);
            // The first positional field of these screens selects the image
            // or icon. Do not hide the caption or a real same-text display.
            if (target is "story_scene" or "settings_row" && argument.Length<=256
                && (Regex.IsMatch(argument, """\A["'][a-z][a-z0-9_-]*["']\z""",RegexOptions.CultureInvariant)
                    || Regex.IsMatch(argument,"""\A["'][a-z][a-z0-9_]*%[ds]["'] +% +[a-z]""",RegexOptions.CultureInvariant)))
                Hide(argument);
        }
    }

    private static readonly Regex TimeFields = new(
        @"\A(?:%[aAwdbBmyYHIpMSfzZjUWcxXGuV%]|[ \t,.:/·-])+\z",RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool IsFileTimeArgument(string code,QuotedText q) =>
        q.Text.Length<=128 && q.Text.Contains("%",StringComparison.Ordinal) && TimeFields.IsMatch(q.Text)
        && FileTimeFormat.IsMatch(code.AsSpan(Math.Max(0,q.Start-256),Math.Min(256,q.Start)));

    private static readonly Regex FileTimeFormat = new(
        @"\bFileTime\([^()\r\n]*\bformat\s*=\s*(?:_{1,2}\(\s*)?\z",RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private sealed class ArchiveUi(HashSet<string> keys)
    {
        private readonly List<CatalogEntry> candidates = [];
        private readonly List<CatalogEntry> bodies = [];
        private bool splitsSender;
        private int remaining=16*1024*1024;

        internal void Collect(string source,ScreenExpressions bindings,CancellationToken token)
        {
            foreach (var (code,offset,block) in bindings.Values)
            {
                token.ThrowIfCancellationRequested();
                if ((remaining-=code.Length)<0 || candidates.Count>=100000) { remaining=0; return; }
                if (block && code.Contains("def chat_said(s, *args):",StringComparison.Ordinal)
                    && code.Contains("return t.split(\": \", 1)[1] if \": \" in t else t",StringComparison.Ordinal))
                    splitsSender=true;
                if (bindings.Hidden.Contains(code.Trim())) continue;
                int ordinal=0;
                foreach (var q in ExtractQuotedTexts(code))
                {
                    ordinal++;
                    var node=$"pickle@0x{offset:X}/marked:{ordinal}";
                    if (IsTripleQuoted(code,q) || HasUnsupportedPythonStringPrefix(code,q.Start)) continue;
                    // A screen can take a list of (caption, Show(...)) buttons.
                    // Preserve short unmarked button words and omit the target.
                    if (!block && code.AsSpan().TrimStart().StartsWith("[(")
                        && code.AsSpan(0,q.Start).TrimEnd().EndsWith("(")
                        && code.AsSpan(q.End).TrimStart().StartsWith(", Show("))
                        AddCandidate(candidates,"ui",q.Text,"compiled-original",source,node,renPyDisplay:true);
                    if (!keys.Contains(q.Text) || IsFileTimeArgument(code,q)
                        || code.AsSpan(q.End).TrimStart().StartsWith(":") || IsRenPyMappingKeyLiteral(code,q)) continue;
                    var field=ReadRenPyLiteralField(code,q.Start);
                    // A dictionary's label is display data when the native tables
                    // also identify it as such. A jump label remains internal.
                    if (RenPyControlLiteralFields.Contains(field) && !(field=="label"
                        && code.AsSpan(0,q.Start).TrimEnd().EndsWith(":"))) continue;
                    var value=NormalizeText(q.Text);
                    // A dotted abbreviation in a marked button is not a filename.
                    if (value.Length is >=3 and <=24 && value[1]=='.' && char.IsAsciiLetterUpper(value[0])
                        && value.Skip(2).All(char.IsAsciiLetter) && !TechnicalFileExtensions.Contains(Path.GetExtension(value))
                        && code.TrimStart().StartsWith("_(",StringComparison.Ordinal))
                        candidates.Add(new("menu",value,"compiled-ast",source,node){ StoryChapter=-1 });
                    else
                        AddCandidate(candidates,"ui",value,"compiled-original",source,node,renPyDisplay:true);
                    const string call="chat_said(_(";
                    var prefix=code.AsSpan(0,q.Start).TrimEnd();
                    int start=prefix.Length-call.Length;
                    int separator=value.IndexOf(": ",StringComparison.Ordinal);
                    if (prefix.EndsWith(call) && (start==0 || !char.IsLetterOrDigit(prefix[start-1]) && prefix[start-1] is not ('_' or '.'))
                        && code.AsSpan(q.End).TrimStart().StartsWith(")") && separator is >0 and <=64)
                        AddCandidate(bodies,"ui",value[(separator+2)..],
                            "compiled-chat",source,node+"/body",renPyDisplay:true);
                }
            }
        }

        internal void Finish(ICollection<CatalogEntry> rows,CancellationToken token)
        {
            if (candidates.Count==0 && bodies.Count==0) return;
            var sources=candidates.Select(e=>e.Source).ToHashSet(StringComparer.Ordinal);
            var present=rows.Where(e=>sources.Contains(e.Source)).Select(e=>(e.Source,e.Text)).ToHashSet();
            foreach (var entry in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!present.Contains((entry.Source,entry.Text))) rows.Add(entry);
            }
            if (splitsSender)
                foreach (var body in bodies) rows.Add(body);
        }
    }
}
