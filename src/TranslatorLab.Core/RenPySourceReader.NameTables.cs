using System.Text.RegularExpressions;
using static TranslatorLab.App.CreatorRenPy;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    internal sealed partial class CharacterDefinitions
    {
        // These are projections of complete statements, never expressions to
        // execute. The lexer has removed comments and separated string bodies.
        private const string TableSymbol = @"(?<symbol>" + Id + ")";
        private static readonly Regex TableDefinition = Pattern(TableSymbol + @" *= *\{.*\}");
        private static readonly Regex TableFunction = Pattern(@"def +" + TableSymbol +
            @" *\( *(?:(?<arg>" + Id + @") *(?:, *(?<prompt>" + Id + @") *)?)?\) *:");
        private static readonly Regex TableClass = Pattern(@"class +" + TableSymbol + @" *\( *(?<base>object|str) *\) *:");
        private static readonly Regex TableCall = Pattern(TableSymbol + @" *= *(?<call>" + Id +
            @") *\( *"""" *, *(?:""""|_{1,2} *\( *"""" *\)) *\)");
        private static readonly Regex TableContext = Pattern(@"(?<label>[^{}]+)\{#" + Id + @"\}");
        private static readonly Regex LookupBranch = Pattern(@"if +(?<locale>" + Id + @") *\( *\) +in +(?<table>" + Id + @") *:");
        private static readonly Regex AssignLocal = Pattern(TableSymbol + @" *= *(?<expr>.+)");
        private static readonly Regex LookupWrapper = Pattern(@"return +(?<call>" + Id + @") *\( *"""" *\)");
        private static readonly Regex LookupTitle = Pattern(
            @"return +_{1,2} *\( *(?<table>" + Id + @") *\[ *self\.(?<field>" + Id +
            @") *\] *\) *\.split *\( *"""" *, *1 *\) *\[ *0 *\]");
        private static readonly Regex SelectTitle = Pattern(
            @"return +(?<custom>" + Id + @") *\( *(?<input>" + Id + @") *\) +if +(?<test>" +
            Id + @") +else +(?<default>" + Id + @") *\( *(?<role>" + Id + @") *\)");
        private static readonly Regex TitleInit = Pattern(@"def +__init__ *\( *self *, *(?<role>" + Id + @") *\) *:");
        private static readonly Regex TitleField = Pattern(@"self\.(?<field>" + Id + @") *= *(?<role>" + Id + @")");

        private sealed record NameRoute(string Kind,string Via,string Key);
        private sealed record TableData(Dictionary<(string Locale,string Key),string> Labels,string Source,string Node);
        private readonly Dictionary<string,NameRoute?> _nameRoutes = new(StringComparer.Ordinal);
        private readonly Dictionary<string,TableData?> _nameTables = new(StringComparer.Ordinal);
        private int _tableEntries;
        private bool _tooManyTables;

        private void RecordRoute(string symbol,NameRoute route)
        {
            if (symbol.Length>128 || route.Via.Length>128 || route.Key.Length>128) return;
            if (_nameRoutes.TryGetValue(symbol,out var old))
            {
                if (old!=route) _nameRoutes[symbol]=null;
            }
            else if (_nameRoutes.Count>=4096) _tooManyTables=true;
            else _nameRoutes.Add(symbol,route);
        }

        // Only a flat literal table or a locale -> key -> literal table.
        // No spreads, subscriptions, computed keys, concatenation or calls
        // other than a translation marker wrapping one literal.
        private void CaptureTable(string symbol,LogicalLine line,string source,string node)
        {
            if (symbol.Length>128 || line.Strings.Count is <2 or >512 || line.Code.Length>32768) return;
            var syntax=line.Code[line.Code.IndexOf('{')..].Replace(" ","");
            int pos=0,index=0;
            var labels=new Dictionary<(string,string),string>();
            var locales=new HashSet<string>(StringComparer.Ordinal);
            bool Take(string token)
            {
                if (!syntax.AsSpan(pos).StartsWith(token,StringComparison.Ordinal)) return false;
                pos+=token.Length;
                return true;
            }
            string? Literal()
            {
                if (!Take("\"\"") || index>=line.Strings.Count) return null;
                var s=line.Strings[index++];
                if (s.Raw || s.Triple || s.Quote is not ('\'' or '"') || s.Body.Length is 0 or >128 ||
                    s.Body.AsSpan().IndexOfAny("[]%\\\r\n")>=0) return null;
                return s.Body;
            }
            bool ReadMap(string locale)
            {
                if (!Take("{")) return false;
                while (true)
                {
                    if (Literal() is not { } key || !Take(":")) return false;
                    if (syntax.AsSpan(pos).StartsWith("{",StringComparison.Ordinal))
                    {
                        if (locale!="" || labels.Keys.Any(x=>x.Item1=="") || !locales.Add(key) || !ReadMap(key)) return false;
                    }
                    else
                    {
                        if (locale=="" && locales.Count!=0) return false;
                        bool translated=Take("_(") || Take("__(");
                        if (Literal() is not { } value || translated && !Take(")") ||
                            !labels.TryAdd((locale,key),value)) return false;
                    }
                    if (!Take(",")) return Take("}");
                    if (Take("}")) return true;
                }
            }
            if (!ReadMap("") || pos!=syntax.Length || index!=line.Strings.Count || labels.Count==0) return;
            if (_nameTables.TryGetValue(symbol,out var existing))
            {
                if (existing!=null && (existing.Labels.Count!=labels.Count ||
                    labels.Any(p=>existing.Labels.GetValueOrDefault(p.Key)!=p.Value))) _nameTables[symbol]=null;
                return;
            }
            if (_nameTables.Count>=512 || (_tableEntries+=labels.Count)>8192) { _tooManyTables=true; return; }
            _nameTables.Add(symbol,new(labels,source,node));
        }

        internal void InspectNameTable(string body,string source,string node,CancellationToken token=default)
        {
            token.ThrowIfCancellationRequested();
            if (_tooManyTables || body.Length is 0 or >262144 ||
                !body.Contains("def ",StringComparison.Ordinal) && !body.Contains("class ",StringComparison.Ordinal) &&
                !(body.Contains('=') && (body.Contains('{') || body.Contains('(') && body.Contains(',')))) return;
            using var reader=new StringReader(body);
            var lines=ReadStatements(reader.ReadLine,token).Take(4097).ToArray();
            if (lines.Length is 0 or >4096) return;
            int top=lines.Min(s=>s.Indent);
            int next=0;
            for (int i=0;i<lines.Length;i=next)
            {
                token.ThrowIfCancellationRequested();
                next=i+1;
                while (next<lines.Length && lines[next].Indent>top) next++;
                var line=lines[i];
                if (line.Indent!=top || next-i>6 || line.Code.Length>32768 ||
                    i>0 && lines[i-1].Code.StartsWith('@')) continue;
                if (next==i+1)
                {
                    if (TableDefinition.Match(line.Code) is {Success:true} map)
                        CaptureTable(map.Groups["symbol"].Value,line,source,node);
                    else if (line.Strings is [var role,var prompt] && ReadName(role) is { } key &&
                        !prompt.Triple && !prompt.Raw && prompt.Quote is '\'' or '"' &&
                        TableCall.Match(line.Code) is {Success:true} call)
                        RecordRoute(call.Groups["symbol"].Value,new("assign",call.Groups["call"].Value,key));
                    continue;
                }
                int count=next-i;
                var first=lines[i+1];
                int indent=first.Indent;
                if (TableClass.Match(line.Code) is {Success:true} cls)
                {
                    var name=cls.Groups["symbol"].Value;
                    if (cls.Groups["base"].Value=="str" && count==2 && first.Code=="pass")
                        RecordRoute(name,new("custom","",""));
                    if (cls.Groups["base"].Value=="object" && count==5 &&
                        TitleInit.Match(first.Code) is {Success:true} init &&
                        lines[i+2].Indent>indent && TitleField.Match(lines[i+2].Code) is {Success:true} field &&
                        init.Groups["role"].Value==field.Groups["role"].Value &&
                        lines[i+3].Indent==indent && lines[i+3].Code.Replace(" ","")=="def__str__(self):" &&
                        lines[i+4].Indent>indent && lines[i+4].Strings is [var sep] && ReadName(sep)==null &&
                        sep is {Raw:false,Triple:false,Quote:'\'' or '"',Body:"{#"} &&
                        LookupTitle.Match(lines[i+4].Code) is {Success:true} title &&
                        title.Groups["field"].Value==field.Groups["field"].Value)
                        RecordRoute(name,new("holder",title.Groups["table"].Value,""));
                    continue;
                }
                if (TableFunction.Match(line.Code) is not {Success:true} def) continue;
                string func=def.Groups["symbol"].Value, arg=def.Groups["arg"].Value, promptArg=def.Groups["prompt"].Value;
                if (count==2 && arg=="" && first.Strings is [var value] && ReadName(value) is { } lookup &&
                    LookupWrapper.Match(first.Code) is {Success:true} wrapper)
                    RecordRoute(func+"()",new("call",wrapper.Groups["call"].Value,lookup));
                if (count==6 && arg!="" && promptArg=="" && LookupBranch.Match(first.Code) is {Success:true} branch &&
                    lines[i+2].Indent>indent && AssignLocal.Match(lines[i+2].Code) is {Success:true} local &&
                    lines[i+3].Indent==indent && lines[i+3].Code.Replace(" ","")=="else:" &&
                    lines[i+4].Indent>indent && lines[i+4].Strings is [var locale] && ReadName(locale) is { } fallback &&
                    lines[i+5].Indent==indent && lines[i+5].Code.StartsWith("return ",StringComparison.Ordinal))
                {
                    var key=local.Groups["symbol"].Value;
                    var table=branch.Groups["table"].Value;
                    if (arg!=key && local.Groups["expr"].Value.Replace(" ","")==branch.Groups["locale"].Value+"()" &&
                        lines[i+4].Code.Replace(" ","")==key+"=\"\"" &&
                        lines[i+5].Code.Replace(" ","")=="return"+table+"["+key+"]["+arg+"]")
                        RecordRoute(func,new("lookup",table,fallback));
                }
                if (count==3 && promptArg!="" && arg!=promptArg && lines[i+2].Indent==indent &&
                    AssignLocal.Match(first.Code) is {Success:true} answer &&
                    answer.Groups["expr"].Value.Replace(" ","")=="renpy.input("+promptArg+").strip()" &&
                    SelectTitle.Match(lines[i+2].Code) is {Success:true} ask &&
                    ask.Groups["role"].Value==arg && ask.Groups["input"].Value==ask.Groups["test"].Value &&
                    ask.Groups["input"].Value==answer.Groups["symbol"].Value && ask.Groups["input"].Value!=arg)
                    RecordRoute(func,new("ask",ask.Groups["default"].Value,ask.Groups["custom"].Value));
            }
        }

        internal void ResolveNameTables(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_tooManyTables) return;
            foreach (var (symbol,route) in _nameRoutes)
            {
                token.ThrowIfCancellationRequested();
                if (route==null || !_nameRoutes.TryGetValue(route.Via,out var next)) continue;
                string table,locale;
                if (route.Kind=="call" && next is {Kind:"lookup"})
                    (table,locale)=(next.Via,next.Key);
                else if (route.Kind=="assign" && next is {Kind:"ask"} &&
                    _nameRoutes.GetValueOrDefault(next.Key) is {Kind:"custom"} &&
                    _nameRoutes.GetValueOrDefault(next.Via) is {Kind:"holder"} holder)
                    (table,locale)=(holder.Via,"");
                else continue;
                if (_nameTables.GetValueOrDefault(table) is not { } data ||
                    !data.Labels.TryGetValue((locale,route.Key),out var text)) continue;
                if (locale=="" && TableContext.Match(text) is {Success:true} tagged)
                    text=tagged.Groups["label"].Value;
                AddCandidate(symbol,text,data.Source,data.Node);
            }
        }
    }
}
