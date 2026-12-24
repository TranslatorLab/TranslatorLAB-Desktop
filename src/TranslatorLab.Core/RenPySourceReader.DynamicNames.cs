using System.Text;
using System.Text.RegularExpressions;
using static TranslatorLab.App.CreatorRenPy;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // Reconstruct only lexed statements for the secondary, inert class reader.
    // Raw/triple/multiline literals must not inject a statement into that reader.
    private static string RestoreStatement(LogicalLine row)
    {
        if (row.Strings.Count == 0) return row.Code;
        var result = new StringBuilder();
        int start = 0;
        foreach (var item in row.Strings)
        {
            if (item.Offset<start || item.Offset>row.Code.Length-2 || item.Raw || item.Triple || item.Quote is not ('\'' or '"') ||
                item.Body.Length > 4096 || item.Body.AsSpan().IndexOfAny("\r\n") >= 0 || result.Length > 131072)
                return "pass";
            result.Append(row.Code,start,item.Offset-start).Append(item.Quote).Append(item.Body).Append(item.Quote);
            start=item.Offset+2;
        }
        return result.Append(row.Code.AsSpan(start)).ToString();
    }

    private const string NamePath = @"(?:(?:persistent|store)\.)?" + Id;
    private const string DisplayPath = "(?:" + NamePath + @"(?:\.name)?|character\." + Id + @"\.name)(?:\(\))?";
    private static readonly Regex SpeakerSlot = new(@"\[(?<key>" + DisplayPath + @")(?<flag>!t|!c)?\]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex NameImage = new(@" *\{image=(?:[A-Za-z_][A-Za-z_0-9]{0,63}|(?:[A-Za-z_0-9\-]+/){0,8}[A-Za-z_0-9\-]+\.(?:png|jpg|jpeg|webp))\}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    // Strip only known, single-run decorations. Never follow a style reference.
    private static readonly Regex DecoratedAlias = Pattern(
        @"\{glitch=[0-9]+(?:\.[0-9]+)?\}\{color=#[a-fA-F0-9]{6}\}" +
        @"\{font=\[gui\." + Id + @"\]\}\{size=\[gui\." + Id + @"\]\}" +
        @"(?<alias>\[" + Id + @"(?:!t)?\][\p{L}'’ ]+)\{/glitch\}");
    private static readonly Regex NameBinding = Pattern(@"(?:(?:define|default|\$) +)?(?<key>" + NamePath + @") *= *(?<rhs>.+)");
    private static readonly Regex NameLink = Pattern(NamePath);
    private static readonly Regex DisplayValueLiteral = Pattern(@"(?:""""|(?:_{1,2}|renpy\.translate_string) *\( *"""" *\))");
    private static readonly Regex NameFallback = Pattern(@"(?<key>" + NamePath +
        @")\.strip\(\)(?:\[:[0-9]+\])? +or +""""");
    private static readonly Regex AlternativeName = Pattern(@"(?<key>" + NamePath + @") +or +""""");
    private static readonly Regex NameChoice = Pattern(@""""" +if +" + Variable + @" *(?:==|!=) *"""" +else +""""");
    private static readonly Regex ReturnName = Pattern(@"return +(?<ref>" + NamePath + @"(?:\(\))?)");
    private static readonly Regex FunctionStart = Pattern(@"def +(?<name>" + Id + @") *\( *\) *:");

    internal sealed partial class CharacterDefinitions
    {
        // Candidate evidence stays local to one scan. Never attach a default to a
        // save, execute a condition or use a guessed value as a dialogue term.
        private readonly record struct Hint(string Value,string Source,string Node);
        private readonly Dictionary<string,List<Hint>> _candidates = new(StringComparer.Ordinal);
        private readonly Dictionary<string,List<string>> _links = new(StringComparer.Ordinal);
        private readonly HashSet<string> _nameInputs = new(StringComparer.Ordinal);
        private readonly Dictionary<string,Hint> _displayTemplates = new(StringComparer.Ordinal);
        private readonly List<(string Key,Hint Hint)> _unconfirmed = [];
        private readonly Dictionary<string,Hint> _decoratedAliases = new(StringComparer.Ordinal);
        private readonly HashSet<string> _inputLabels = new(StringComparer.Ordinal);
        private int _evidenceCount;

        private static string Key(string key) => key.StartsWith("store.",StringComparison.Ordinal) ? key[6..] : key;
        private static bool UsefulName(string value) => value.Length is >0 and <=96 &&
            !value.Equals("None",StringComparison.OrdinalIgnoreCase) &&
            value.AsSpan().IndexOfAny("{}[]%\r\n\\") < 0 &&
            (IsCharacterLabel(value) || IsSupplementalLabel(value));

        private void AddCandidate(string symbol,string text,string source,string node)
        {
            if (_evidenceCount>=32768 || symbol.Length is 0 or >256 || !(UsefulName(text) || _inputLabels.Contains(text))) return;
            var key = Key(symbol);
            if (!_candidates.TryGetValue(key,out var list)) _candidates[key]=list=[];
            if (list.Count>=16 || list.Any(v=>v.Value==text)) return;
            list.Add(new(text,source,node));
            _evidenceCount++;
        }

        private void Link(string from,string to)
        {
            from=Key(from);
            to=Key(to);
            if (_evidenceCount>=32768 || from.Length>256 || to.Length>256 || from==to ||
                to is "True" or "False" or "None") return;
            if (!_links.TryGetValue(from,out var list)) _links[from]=list=[];
            if (list.Count>=8 || list.Contains(to)) return;
            list.Add(to);
            _evidenceCount++;
        }

        // A Character can itself appear in another actor's formatted name.
        // Only an explicit label or single-slot alias supplies that value.
        internal void RememberActor(string variable,string label,string source,string node)
        {
            if (label.Length==0) return;
            if (label[0]!='[') AddCandidate(variable,label,source,node);
            else if (SpeakerSlot.Match(label) is { Success:true } slot && slot.Length==label.Length)
            {
                var reference = Key(slot.Groups["key"].Value);
                Link(variable,reference);
                var actor = Key(variable);
                if (_actorReferences.Count<8192 && !_actorReferences.TryAdd(actor,reference) && _actorReferences[actor]!=reference)
                    _actorReferences[actor]=null;
            }
        }

        internal void UseTemplate(string template,string source,string node)
        {
            if (_displayTemplates.Count>=8192 || template.Length>192 || !template.Contains('[')) return;
            template=NameImage.Replace(template,"").Trim();
            if (template.StartsWith("{i}",StringComparison.Ordinal) && template.EndsWith("{/i}",StringComparison.Ordinal))
                template=template[3..^4].Trim();
            if (template.StartsWith("{i}",StringComparison.Ordinal) && template.EndsWith("{/i})",StringComparison.Ordinal))
                template=template[3..^5]+")";
            if (template.AsSpan().IndexOfAny("{}%\r\n\\")>=0) return;
            var slots=SpeakerSlot.Matches(template);
            if (slots.Count is 0 or >2 || SpeakerSlot.Replace(template,"").AsSpan().IndexOfAny('[',']')>=0) return;
            if (slots.Count==2)
            {
                var a=slots[0]; var b=slots[1];
                if (a.Groups["key"].Value==b.Groups["key"].Value ||
                    template[(a.Index+a.Length)..b.Index] is not (" and " or " And " or " & " or " + ")) return;
            }
            _displayTemplates.TryAdd(template,new(template,source,node));
        }

        private List<Hint> ResolveKey(string symbol)
        {
            var result=new List<Hint>();
            var visited=new HashSet<string>(StringComparer.Ordinal);
            var pending=new Queue<string>();
            pending.Enqueue(Key(symbol));
            while (pending.TryDequeue(out var key) && visited.Count<32 && result.Count<16)
            {
                if (!visited.Add(key)) continue;
                if (_defaults.TryGetValue(key,out var value))
                {
                    if (value.Text is { } text && UsefulName(text))
                        result.Add(new(text,value.Source,value.Node));
                    if (value.Alias is { } alias) pending.Enqueue(alias);
                }
                if (_candidates.TryGetValue(key,out var hints)) result.AddRange(hints);
                if (_links.TryGetValue(key,out var links))
                    foreach (var link in links) pending.Enqueue(link);
            }
            return result.DistinctBy(x=>x.Value).Take(16).ToList();
        }

        private void ResolveDisplayCandidates(Action<string,string,string> publish,
            HashSet<(string Text,string Source,string Node)> seen,CancellationToken token)
        {
            if (_displayTemplates.Count==0) return;
            token.ThrowIfCancellationRequested();
            ResolveObjects(token);
            ResolveNameTables(token);
            foreach (var key in _decoratedAliases.Keys)
                if (_displayTemplates.ContainsKey("["+key+"!t]") || _displayTemplates.ContainsKey("["+key+"]"))
                {
                    var label=_decoratedAliases[key];
                    UseTemplate(label.Value,label.Source,label.Node);
                }
            foreach (var (key,item) in _unconfirmed)
                if (_nameInputs.Contains(key)) AddCandidate(key,item.Value,item.Source,item.Node);
            var emitted = new HashSet<string>(seen.Select(v=>v.Text),StringComparer.Ordinal);
            void Emit(string text,Hint where)
            {
                if (emitted.Count<32768 && (UsefulName(text) || _inputLabels.Contains(text)) && emitted.Add(text))
                    publish(text,where.Source,where.Node);
            }
            foreach (var use in _displayTemplates.Values)
            {
                token.ThrowIfCancellationRequested();
                var slots=SpeakerSlot.Matches(use.Value);
                var options=slots.Select(slot=>ResolveKey(slot.Groups["key"].Value)).ToArray();
                if (options.Any(values=>values.Count==0)) continue;
                // Do not invent combinations from unrelated branches.
                if (options.Length==2 && options.Any(values=>values.Count!=1)) continue;
                foreach (var first in options[0])
                {
                    for (int i=0;i<options.Length;i++)
                    {
                        var item=i==0 ? first : options[i][0];
                        Emit(item.Value,item);
                    }
                    var label=SpeakerSlot.Replace(use.Value,slot=>
                    {
                        string text=(slot.Index==slots[0].Index ? first : options[1][0]).Value;
                        return slot.Groups["flag"].Value=="!c" ? char.ToUpperInvariant(text[0])+text[1..] : text;
                    });
                    if (options.Length==1 && _inputLabels.Contains(first.Value) && label.Length<=96 &&
                        slots[0].Index==0 && use.Value[slots[0].Length..] is " (Thinking)" or " (thinking)")
                        _inputLabels.Add(label);
                    Emit(label,use);
                }
            }
        }

        private static string? ReadName(SourceString value) =>
            PlainCharacterString(value) ? DecodeMarked(value.Body)?.Trim() : null;

        // This method sees only projected assignments, never comments, say text
        // or screen properties. In particular the first argument to renpy.input
        // is a prompt. Only a literal default or explicit fallback is a name.
        internal void InspectAssignment(LogicalLine line,string source,string node,bool definition=false,
            bool compiled=false)
        {
            if (line.Code.Length>16384 || line.Strings.Count>512 || !line.Code.Contains('=')) return;
            var match=NameBinding.Match(line.Code);
            if ((!match.Success || match.Groups["rhs"].Value.Contains('(') || match.Groups["rhs"].Value.StartsWith('{')) && !compiled &&
                !line.Code.Contains("Character",StringComparison.Ordinal))
            {
                string raw=RestoreStatement(line);
                if (raw.StartsWith("define ",StringComparison.Ordinal)) raw=raw[7..];
                else if (raw.StartsWith("default ",StringComparison.Ordinal)) raw=raw[8..];
                else if (raw.StartsWith("$ ",StringComparison.Ordinal)) raw=raw[2..];
                InspectObjectBindings(raw,source,node);
                if (raw.Contains('{') || raw.Contains('(')) InspectNameTable(raw,source,node);
            }
            if (!match.Success || match.Groups["key"].Length>256 || line.Strings.Count>64) return;
            string key=Key(match.Groups["key"].Value);
            var rhs=match.Groups["rhs"].Value;
            if (rhs.StartsWith('=') || rhs.StartsWith("Character",StringComparison.Ordinal)) return;
            void Save(string? name)
            {
                if (name==null) return;
                if (!UsefulName(name))
                {
                    // A few games deliberately use a phrase for an empty player
                    // name. Require a matching input and a direct literal fallback.
                    if (definition || !_nameInputs.Contains(key) || _inputLabels.Count>=128 ||
                        name.Length is <12 or >64 || name.Count(c=>c==' ') is <5 or >8 ||
                        !name.All(c=>char.IsLetter(c) || c is ' ' or '\'' or '’' or '-') ||
                        !GameTextCatalogScanner.IsPlayerVisibleCandidate(name)) return;
                    _inputLabels.Add(name);
                }
                if (compiled && !definition && !key.StartsWith("persistent.",StringComparison.Ordinal) &&
                    !key.EndsWith("_name",StringComparison.OrdinalIgnoreCase))
                {
                    if (_unconfirmed.Count<32768) _unconfirmed.Add((key,new(name,source,node)));
                }
                else AddCandidate(key,name,source,node);
            }
            if (line.Strings is [var literal] && DisplayValueLiteral.IsMatch(rhs))
            {
                if (literal.Body.Contains('[') && !literal.Raw && !literal.Triple && literal.Body.Length<=192)
                {
                    var slot=SpeakerSlot.Match(literal.Body);
                    if (slot.Success && slot.Length==literal.Body.Length) Link(key,slot.Groups["key"].Value);
                    else if (definition && _decoratedAliases.Count<512 && DecoratedAlias.Match(literal.Body) is { Success:true } style)
                        _decoratedAliases.TryAdd(key,new(style.Groups["alias"].Value,source,node));
                }
                else if (!definition || match.Groups["key"].Value.Contains('.')) Save(ReadName(literal));
            }
            else if (NameLink.IsMatch(rhs) && (!definition || rhs.Contains('.') || key.Contains('.')))
                Link(key,rhs);
            else if (line.Strings is [var fallback] && NameFallback.Match(rhs) is { Success:true } strip &&
                     Key(strip.Groups["key"].Value)==key)
                Save(ReadName(fallback));
            else if (definition && line.Strings is [var alt] && AlternativeName.Match(rhs) is {Success:true} choice)
            {
                Link(key,choice.Groups["key"].Value);
                Save(ReadName(alt));
            }
            else if (line.Strings is [var a,_,var b] && NameChoice.IsMatch(rhs))
            {
                AddCandidate(key,ReadName(a) ?? "",source,node);
                AddCandidate(key,ReadName(b) ?? "",source,node);
            }
            else if (rhs.StartsWith("renpy.input(",StringComparison.Ordinal) &&
                     ArgumentList(rhs.AsSpan("renpy.input".Length),out var length))
            {
                int argsStart="renpy.input(".Length;
                if (_nameInputs.Count<8192) _nameInputs.Add(key);
                var tail=rhs[(argsStart-1+length)..].Trim();
                if (tail.StartsWith(".strip()",StringComparison.Ordinal)) tail=tail[8..].Trim();
                if (tail=="or \"\"" && line.Strings.Count!=0)
                    AddCandidate(key,ReadName(line.Strings[^1]) ?? "",source,node);
                else if (tail.Length==0)
                {
                    var args=rhs.Substring(argsStart,length-2);
                    int depth=0,start=0,position=0;
                    for (int i=0;i<=args.Length;i++)
                    {
                        if (i<args.Length && args[i] is '(' or '[' or '{') depth++;
                        if (i<args.Length && args[i] is ')' or ']' or '}') depth--;
                        if (i!=args.Length && (args[i]!=',' || depth!=0)) continue;
                        var arg=args[start..i].Trim();
                        if (arg.StartsWith("default",StringComparison.Ordinal) && arg[7..].TrimStart().StartsWith('='))
                            arg=arg[(arg.IndexOf('=')+1)..].Trim();
                        else if (position!=1) arg="";
                        if (DisplayValueLiteral.IsMatch(arg))
                        {
                            int index=match.Groups["rhs"].Index+argsStart+start+args[start..i].IndexOf("\"\"",StringComparison.Ordinal);
                            if (line.Strings.FirstOrDefault(s=>s.Offset==index) is { } input)
                                AddCandidate(key,ReadName(input) ?? "",source,node);
                        }
                        position++;
                        start=i+1;
                    }
                }
            }
        }

        internal void InspectPython(string body,string source,int line,CancellationToken token,bool init=false)
        {
            if (body.Length is 0 or >131072) return;
            InspectObjectBindings(body,source,$"line:{line}",token);
            InspectNameTable(body,source,$"line:{line}",token);
            if (body.TrimStart().StartsWith("if not hasattr",StringComparison.Ordinal)) return;
            using var reader=new StringReader(body);
            string? function=null;
            int top=-1;
            bool condition=false;
            foreach (var statement in ReadStatements(reader.ReadLine,token))
            {
                if (top<0) top=statement.Indent;
                if (statement.Indent<top || statement.Code.Length>16384) return;
                var node=$"line:{(long)line+statement.Number-1}";
                if (statement.Indent==top)
                {
                    function=FunctionStart.Match(statement.Code) is {Success:true} fn ? fn.Groups["name"].Value+"()" : null;
                    condition=statement.Code.StartsWith("if ",StringComparison.Ordinal) || statement.Code=="else:";
                }
                if (function!=null)
                {
                    if (statement.Code.StartsWith("def ",StringComparison.Ordinal) && statement.Indent!=top) function=null;
                    else if (statement.Code=="return \"\"" && statement.Strings is [var literal] && ReadName(literal) is { } text)
                        AddCandidate(function,text,source,node);
                    else if (ReturnName.Match(statement.Code) is {Success:true} ret)
                    {
                        var target=ret.Groups["ref"].Value;
                        if (target.EndsWith("()",StringComparison.Ordinal) || target.StartsWith("persistent.",StringComparison.Ordinal))
                            Link(function,target);
                    }
                }
                else if (!init && (statement.Indent==top || condition))
                    InspectAssignment(statement,source,node,compiled:true);
            }
        }
    }
}
