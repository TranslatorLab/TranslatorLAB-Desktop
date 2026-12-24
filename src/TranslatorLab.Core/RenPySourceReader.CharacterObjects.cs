using System.Text.RegularExpressions;
using static TranslatorLab.App.CreatorRenPy;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    internal sealed partial class CharacterDefinitions
    {
        // These patterns see only the statement skeleton. String bodies are
        // kept separate by ReadStatements, never treated as Python code.
        private const string ObjectPath = @"(?:character\.)?" + Id;
        private static readonly Regex ObjectAssignment = Pattern(
            @"(?:(?:define|default|\$) +)?(?:store\.)?(?<owner>" + ObjectPath + @")(?<field>\.name)? *= *(?<value>.+)");
        private static readonly Regex ObjectCall = Pattern(@"(?<type>[A-Z][A-Za-z0-9_]*) *\(.*\)");
        private static readonly Regex ObjectClass = Pattern(@"class +(?<type>" + Id + @")(?: *\( *(?<parent>" + Id + @")? *\))? *:");
        private static readonly Regex ObjectMethod = Pattern(@"def +(?<method>__init__|name) *\( *self *(?:,.*)?\) *:");
        private static readonly Regex FieldWrite = Pattern(@"self\.(?<field>name|_name|unknown_name) *= *(?<value>.+)");
        private static readonly Regex NameReturn = Pattern(@"return +(?:self\.(?:_name|unknown_name)|(?:tra|_)\( *self\.(?:_name|unknown_name) *\))");
        private static readonly Regex LocalizedNameLookup = Pattern(
            @"return +self\._name\[game_language\(\)\]\.get\( *(?<slot>" + Id + @") *, *"""" *\)");
        private static readonly Regex DefaultForm = Pattern(@"(?<slot>" + Id + @") *= *get_default_declension\( *\)");
        private static readonly HashSet<string> NameLanguages = new(
            HyLanguageCatalog.Languages.SelectMany(language=>RenPySourceLanguageLayer.LanguageAliases(language.Code)),
            StringComparer.OrdinalIgnoreCase);
        private static readonly Regex CharacterAlias = Pattern(@"(?:store\.)?(?<source>character\." + Id + @"\.name)");
        private sealed record Argument(string Key,string? Literal,string? Variable);
        private sealed record Construction(string Owner,string Type,Argument[] Args,string Source,string Node);
        private sealed class NameClass(string parent)
        {
            internal readonly string Parent = parent;
            internal Argument[]? Parameters, Forward;
            internal readonly Dictionary<string,string> Fields = new(StringComparer.Ordinal);
            internal readonly HashSet<string> Reads = new(StringComparer.Ordinal);
            internal Dictionary<string,Dictionary<string,string>>? Localized;
            internal string? DefaultSlot, LookupSlot;
            internal bool Invalid, Getter, Property;
        }

        private readonly Dictionary<string,NameClass> _nameClasses = new(StringComparer.Ordinal);
        private readonly List<Construction> _constructions = [];
        private readonly Dictionary<string,string> _defaultNameForms = new(StringComparer.Ordinal);
        private int _objectArgs;

        private static string? ObjectLiteral(LogicalLine line,int start,string value)
        {
            if (!PlainNameLiteral.IsMatch(value)) return null;
            var offset = start + value.IndexOf('"');
            var literal = line.Strings.Find(s=>s.Offset == offset);
            return literal != null ? NameLiteral(literal) : null;
        }

        private static string? NameLiteral(SourceString literal)
        {
            if (!PlainCharacterString(literal) || DecodeMarked(literal.Body) is not { } label ||
                label.Equals("none",StringComparison.OrdinalIgnoreCase)) return null;
            return IsCharacterLabel(label) || IsSupplementalLabel(label) ? label : null;
        }

        // Project only scalars, plain positional/keyword names and string
        // literals. In particular an expression returning a string does not
        // supply a value just because a literal appears among its arguments.
        private static Argument[]? ObjectArgs(LogicalLine line,int open,bool signature=false)
        {
            var code = line.Code;
            int end = code.LastIndexOf(')');
            if (open < 0 || end <= open || end-open > 4096 || line.Strings.Count > 64) return null;
            var result = new List<Argument>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            bool keyword = false;
            for (int i=open+1; i<end;)
            {
                int next = code.IndexOf(',',i,end-i);
                if (next < 0) next=end;
                var item = code[i..next].Trim();
                if (item.Length == 0) return next==end ? result.ToArray() : null;
                if (result.Count >= 48 || item.Contains('*')) return null;
                int eq = item.IndexOf('=');
                string key = eq < 0 && !signature ? "" : item[..(eq<0 ? item.Length : eq)].TrimEnd();
                if (key.Length != 0 && (key.Length>96 || !PlainVariable.IsMatch(key) || !keys.Add(key))) return null;
                if (eq >= 0 && key.Length==0 || !signature && keyword && key.Length==0) return null;
                keyword |= eq >= 0;
                var value = eq < 0 ? item : item[(eq+1)..].TrimStart();
                if (value.Length==0 || value.Length>256) return null;
                var variable = PlainVariable.IsMatch(value) ? value : null;
                var literal = ObjectLiteral(line,i+code.AsSpan(i,next-i).LastIndexOf(value.AsSpan()),value);
                if (variable == null && !PlainNameLiteral.IsMatch(value) && !value.All(char.IsAsciiDigit)) return null;
                result.Add(new(key,literal,variable));
                i=next+1;
            }
            return result.ToArray();
        }

        internal void InspectObjectBindings(string body,string source,string node,CancellationToken token=default)
        {
            token.ThrowIfCancellationRequested();
            if (body.Length is 0 or > 1_048_576 || !body.Contains('=')
                || !body.Contains("name",StringComparison.Ordinal) && !body.Contains('(')
                    && !body.Contains("default_declension",StringComparison.Ordinal)) return;
            using var input = new StringReader(body);
            NameClass? type = null;
            string current = "", method = "";
            int root=-1,member=-1,inner=-1;
            bool property = false;
            foreach (var line in ReadStatements(input.ReadLine,token))
            {
                var code = line.Code;
                if (root<0) root=line.Indent;
                if (line.Indent<=root)
                {
                    root=line.Indent;
                    type=null;
                    if (code.Length>8192 || code.Length==0) continue;
                    if (code.StartsWith("class ",StringComparison.Ordinal) &&
                        ObjectClass.Match(code) is {Success:true} head)
                    {
                        current=head.Groups["type"].Value;
                        if (current.Length>96 || _nameClasses.Count>=2048) continue;
                        type=new NameClass(head.Groups["parent"].Value);
                        if (!_nameClasses.TryAdd(current,type))
                        {
                            _nameClasses[current].Invalid=true;
                            type=null;
                        }
                        member=-1; method=""; property=false;
                    }
                    else ReadObjectAssignment(line,source,node);
                    continue;
                }
                if (type is null || type.Invalid || code.Length is 0 or > 8192) continue;
                if (member<0) member=line.Indent;
                if (line.Indent==member)
                {
                    method=""; inner=-1;
                    if (ObjectMethod.Match(code) is {Success:true} declaration)
                    {
                        method=declaration.Groups["method"].Value;
                        var args=ObjectArgs(line,code.IndexOf('('),signature:true);
                        if (args==null || args.Length==0 || args[0].Key!="self") type.Invalid=true;
                        else if (method=="__init__")
                        {
                            if (type.Parameters!=null) type.Invalid=true;
                            type.Parameters=args[1..];
                        }
                        else
                        {
                            if (type.Getter || args.Skip(1).Any(a=>a.Variable==a.Key)) type.Invalid=true;
                            type.Getter=true; type.Property=property;
                        }
                    }
                    property=code=="@property";
                    continue;
                }
                if (inner<0) inner=line.Indent;
                if (method=="__init__" && line.Indent==inner)
                {
                    if (FieldWrite.Match(code) is {Success:true} field)
                    {
                        var key=field.Groups["field"].Value;
                        var value=field.Groups["value"].Value;
                        if (key=="_name" && value.StartsWith('{') && value.EndsWith('}'))
                            type.Localized = LanguageTable(line,value,forms:false);
                        else if (value.Length<=96 && PlainVariable.IsMatch(value) && !type.Fields.TryAdd(key,value))
                            type.Invalid=true;
                    }
                    else if (type.Parent.Length!=0 && code.Contains(".__init__(",StringComparison.Ordinal) &&
                        (code.StartsWith("super().__init__(",StringComparison.Ordinal)
                        || code.Replace(" ","",StringComparison.Ordinal).StartsWith($"super({current},self).__init__(",StringComparison.Ordinal)))
                        type.Forward=ObjectArgs(line,code.IndexOf('(',code.IndexOf("__init__",StringComparison.Ordinal)));
                }
                if (method=="name" && DefaultForm.Match(code) is {Success:true} selector)
                    type.DefaultSlot=selector.Groups["slot"].Value;
                if (method=="name" && code.StartsWith("return ",StringComparison.Ordinal))
                {
                    if (NameReturn.IsMatch(code))
                        type.Reads.Add(code.Contains(".unknown_name",StringComparison.Ordinal)?"unknown_name":"_name");
                    else if (LocalizedNameLookup.Match(code) is {Success:true} lookup)
                        type.LookupSlot=lookup.Groups["slot"].Value;
                    else if (!PlainNameLiteral.IsMatch(code[7..].Trim())) type.Invalid=true;
                }
            }
        }

        // Read two levels of literal dictionaries. Language and case keys
        // remain metadata. Only values for the default form can be published.
        private static Dictionary<string,Dictionary<string,string>>? LanguageTable(
            LogicalLine line,string value,bool forms)
        {
            if (line.Strings.Count is <3 or >192 || line.Strings.Any(s=>!PlainCharacterString(s))) return null;
            string code=value.Replace(" ","",StringComparison.Ordinal);
            int p=0, i=0;
            bool Take(string token)
            {
                if (!code.AsSpan(p).StartsWith(token,StringComparison.Ordinal)) return false;
                p+=token.Length;
                return true;
            }
            SourceString? Literal()=>i<line.Strings.Count && Take("\"\"") ? line.Strings[i++] : null;
            var result=new Dictionary<string,Dictionary<string,string>>(StringComparer.Ordinal);
            if (!Take("{")) return null;
            while (!Take("}"))
            {
                if (Literal() is not { } language || !Take(":{")) return null;
                var fields=new Dictionary<string,string>(StringComparer.Ordinal);
                while (!Take("}"))
                {
                    if (Literal() is not { } field || !Take(":")) return null;
                    if (forms && field.Body=="declensions" && Take("["))
                    {
                        while (!Take("]"))
                            if (Literal()==null || !Take(",") && !code.AsSpan(p).StartsWith("]")) return null;
                    }
                    else if (Literal() is not { } text ||
                        !fields.TryAdd(field.Body,forms ? text.Body : NameLiteral(text) ?? "")) return null;
                    if (!Take(",") && !code.AsSpan(p).StartsWith("}")) return null;
                }
                if (NameLanguages.Contains(language.Body) && !result.TryAdd(language.Body,fields)) return null;
                if (!Take(",") && !code.AsSpan(p).StartsWith("}")) return null;
            }
            return p==code.Length && i==line.Strings.Count ? result : null;
        }

        private void ReadObjectAssignment(LogicalLine line,string source,string node)
        {
            if (ObjectAssignment.Match(line.Code) is not {Success:true} m) return;
            string owner=m.Groups["owner"].Value;
            if (owner.Length>96 || owner is "self" or "persistent" or "config" or "renpy" or "store") return;
            var value=m.Groups["value"];
            if (owner.Equals("declensions",StringComparison.OrdinalIgnoreCase) && !m.Groups["field"].Success &&
                LanguageTable(line,value.Value,forms:true) is { } forms)
            {
                foreach (var (language,fields) in forms)
                    if (fields.TryGetValue("default_declension",out var form) && PlainVariable.IsMatch(form) &&
                        !_defaultNameForms.TryAdd(language,form) && _defaultNameForms[language]!=form)
                        _defaultNameForms[language]="";
                return;
            }
            if (m.Groups["field"].Success)
            {
                if (ObjectLiteral(line,value.Index,value.Value) is { } label)
                    AddCandidate(owner+".name",label,source,node);
                else if (CharacterAlias.Match(value.Value) is {Success:true} alias)
                    Link(owner+".name",alias.Groups["source"].Value);
                return;
            }
            if (_constructions.Count>=8192 || _objectArgs>=32768 ||
                ObjectCall.Match(value.Value) is not {Success:true} call ||
                call.Groups["type"].Value is "Character" or "DynamicCharacter" ||
                call.Groups["type"].Length>96 ||
                ObjectArgs(line,line.Code.IndexOf('(',value.Index)) is not { } args) return;
            _objectArgs+=args.Length;
            _constructions.Add(new(owner,call.Groups["type"].Value,args,source,node));
        }

        private static Argument? Bound(Argument[] parameters,Argument[] args,string name)
        {
            int pos=Array.FindIndex(parameters,p=>p.Key==name);
            if (pos<0 || args.Length>parameters.Length) return null;
            var keyword=Array.Find(args,a=>a.Key==name);
            if (pos<args.Length && args[pos].Key=="") return keyword==null ? args[pos] : null;
            return keyword ?? parameters[pos];
        }

        internal void ResolveObjects(CancellationToken token=default)
        {
            token.ThrowIfCancellationRequested();
            foreach (var instance in _constructions)
            {
                token.ThrowIfCancellationRequested();
                if (!_nameClasses.TryGetValue(instance.Type,out var type) || type.Invalid) continue;
                var owner=type;
                if (type.Forward!=null && !type.Getter && type.Fields.Count==0 &&
                    _nameClasses.TryGetValue(type.Parent,out var parent) && !parent.Invalid)
                    owner=parent;
                if (owner.Parameters==null || type.Parameters==null) continue;
                var key=instance.Owner+(owner.Getter && !owner.Property ? ".name()" : ".name");
                void Supply(string? value)
                {
                    if (value==null) return;
                    AddCandidate(key,value,instance.Source,instance.Node);
                }
                if (owner.LookupSlot!=null && owner.Localized!=null)
                {
                    foreach (var (language,fields) in owner.Localized)
                    {
                        var field=owner.DefaultSlot==owner.LookupSlot ? _defaultNameForms.GetValueOrDefault(language,"default") : "default";
                        if (field.Length!=0 && fields.TryGetValue(field,out var label) && label.Length!=0) Supply(label);
                    }
                }
                foreach (var (field,variable) in owner.Fields)
                {
                    if (owner.Getter ? !owner.Reads.Contains(field) : field!="name") continue;
                    string parameter=variable;
                    if (owner!=type)
                    {
                        var forwarded=Bound(owner.Parameters,type.Forward!,variable);
                        if (forwarded?.Variable==null) continue;
                        parameter=forwarded.Variable;
                    }
                    Supply(Bound(type.Parameters,instance.Args,parameter)?.Literal);
                }
            }
        }
    }
}
