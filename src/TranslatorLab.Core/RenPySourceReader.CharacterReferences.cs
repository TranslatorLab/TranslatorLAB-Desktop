using System.Text.RegularExpressions;
using static TranslatorLab.App.CreatorRenPy;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // A game-local pass, shared by plain scripts and validated compiled ASTs.
    // Only defaults actually used as display names qualify. Never evaluate
    // store expressions or substitute variables in a dialogue or a save.
    internal sealed partial class CharacterDefinitions
    {
        private readonly Dictionary<string,(string? Text,string Source,string Node,bool Display,string? Alias)> _defaults = new(StringComparer.Ordinal);
        private readonly List<(string Symbol,string Prefix,string Suffix,string Source,string Node,bool Display)> _uses = [];
        private readonly HashSet<(string First,string Separator,string Second)> _pairs = [];
        private readonly List<(string First,string Separator,string Second,string Source,string Node)> _quotedPairs = [];
        private bool _overflow;

        internal void Define(string variable,string? value,string source,string node,bool display=false,string? alias=null)
        {
            if (_overflow) return;
            if (_defaults.TryGetValue(variable,out var prior))
            {
                if (prior.Text != value || prior.Alias != alias) _defaults[variable] = (null,"","",true,null);
                else if (display) _defaults[variable] = (value,source,node,true,alias);
                return;
            }
            if (_defaults.Count >= 32768) { _overflow = true; return; }
            _defaults.Add(variable,(value,source,node,display,alias));
        }

        internal void Reference(string variable,string prefix,string suffix,string source,string node,bool display)
        {
            if (_overflow) return;
            if (_uses.Count >= 8192) { _overflow = true; return; }
            _uses.Add((variable,prefix,suffix,source,node,display));
        }

        internal void QuotedPair(string first,string separator,string second,string source,string node)
        {
            if (_overflow || _quotedPairs.Count >= 8192 || first.Length is 0 or > 256 || second.Length is 0 or > 256 ||
                !PlainVariable.IsMatch(first) || !PlainVariable.IsMatch(second) ||
                separator is not (" and " or " & " or " + " or " / " or "/" or ", " or "&" or "+") ||
                !_pairs.Add((first,separator,second))) return;
            _quotedPairs.Add((first,separator,second,source,node));
        }

        internal void Resolve(Action<string,string,string> emit,CancellationToken token,
            Action<string,string,string>? displayOnly = null)
        {
            if (_overflow) return;
            var seen = new HashSet<(string Text,string Source,string Node)>();
            foreach (var use in _uses)
            {
                token.ThrowIfCancellationRequested();
                if (!_defaults.TryGetValue(use.Symbol,out var item)) continue;
                bool advisory = use.Display || item.Display || item.Alias != null;
                if (item.Alias is { } alias && !_defaults.TryGetValue(alias,out item)) continue;
                if (item.Text is not { } name || name.Equals("none",StringComparison.OrdinalIgnoreCase)) continue;
                string label = use.Prefix + name + use.Suffix;
                if (!IsCharacterLabel(label))
                {
                    if (!IsSupplementalLabel(label)) continue;
                    advisory = true;
                }
                var publish = advisory ? displayOnly : emit;
                if (publish == null) continue;
                // A nickname in a composed label also appears independently.
                // Keep its authoritative location separate from the name box.
                if (label != name && seen.Add((name,item.Source,item.Node))) publish(name,item.Source,item.Node);
                if (seen.Add((label,use.Source,use.Node))) publish(label,use.Source,use.Node);
            }
            if (displayOnly == null) return;
            foreach (var pair in _quotedPairs)
            {
                token.ThrowIfCancellationRequested();
                if (!_defaults.TryGetValue(pair.First,out var first) || first.Text is not { } a ||
                    !_defaults.TryGetValue(pair.Second,out var second) || second.Text is not { } b ||
                    a.Equals("none",StringComparison.OrdinalIgnoreCase) || b.Equals("none",StringComparison.OrdinalIgnoreCase) ||
                    !IsCharacterLabel(a) || !IsCharacterLabel(b)) continue;
                var label = a + pair.Separator + b;
                if (label.Length <= 96 && seen.Add((label,pair.Source,pair.Node)))
                    displayOnly(label,pair.Source,pair.Node);
            }
            ResolveDisplayCandidates(displayOnly,seen,token);
        }
    }

    private static readonly Regex DefinitionBinding = Pattern(
        @"define +(?<symbol>" + Id + @") *= *(?<rhs>.*)");
    private static readonly Regex PlainNameLiteral = Pattern(@"(?:""""|_{1,2} *\( *"""" *\))");
    private static readonly Regex PlainVariable = Pattern(Id);
    private static readonly Regex DynamicFlag = new(@", *dynamic *= *True\b", RegexOptions.NonBacktracking);
    private static readonly Regex DefaultsGuard = Pattern(@"if +not +hasattr *\( *store *, *"""" *\) *:");
    private static readonly Regex GuardedLiteral = Pattern(@"(?<id>" + Id + @") *= *""""");
    private static readonly Regex NameArgument = new(@"\A *(?<symbol>" + Id + @")\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex LabelTemplate = Pattern(
        @"(?<prefix>[^\[\]{}%]*)\[(?<symbol>" + Id + @")\](?<suffix>[^\[\]{}%]*)");

    private static bool PlainCharacterString(SourceString value) =>
        !value.Raw && !value.Triple && value.Quote is '\'' or '"' && value.Body.Length <= 128 &&
        value.Body.AsSpan().IndexOfAny("[]{}%\r\n") < 0;

    private static void InspectCharacterDefinition(LogicalLine line, CharacterDefinitions scope,
        string source,string node,bool advisory=false,bool bind=true)
    {
        if (line.Indent != 0 || line.Code.Length > 16384) return;
        var binding = DefinitionBinding.Match(line.Code);
        if (!binding.Success || binding.Groups["symbol"].Length > 256) return;
        var variable = binding.Groups["symbol"].Value;
        var expression = binding.Groups["rhs"].Value;
        string? value = null;
        if (line.Strings is [var literal] && PlainNameLiteral.IsMatch(expression) &&
            PlainCharacterString(literal) && DecodeMarked(literal.Body) is { } decoded &&
            (IsCharacterLabel(decoded) || advisory && IsSupplementalLabel(decoded)))
            value = decoded;
        if (bind) scope.Define(variable,value,source,node,advisory,
            expression.Length<=256 && PlainVariable.IsMatch(expression) ? expression : null);
        if (bind && value == null) scope.InspectAssignment(line,source,node,definition:true);
        if (value != null || expression.Length > 4096 || line.Strings.Count > 24) return;
        bool dynamicName = expression.StartsWith("DynamicCharacter",StringComparison.Ordinal);
        if (dynamicName) expression = expression["Dynamic".Length..];
        var head = CharacterHead.Match(expression);
        if (!head.Success || head.Groups["definition"].Success) return;
        var args = expression[head.Length..];
        if (DynamicFlag.IsMatch(args))
        {
            dynamicName = true;
            args = DynamicFlag.Replace(args,",dynamic=False");
        }
        advisory |= dynamicName;
        var bare = NameArgument.Match(args);
        if (bare.Success && bare.Groups["symbol"].Value is not ("_" or "__"))
        {
            var symbol = bare.Groups["symbol"].Value;
            var shape = "\"\"" + args[bare.Length..];
            if (dynamicName && DisplayCharacterArguments.IsMatch(shape))
                scope.UseTemplate("[" + symbol + "()]",source,node);
            if (!dynamicName && symbol.Length <= 256 && symbol is not ("True" or "False" or "None") &&
                DisplayCharacterArguments.IsMatch(shape) && line.Strings.All(PlainCharacterString))
                scope.Reference(symbol,"","",source,node,advisory || !StaticCharacterArguments.IsMatch(shape));
            return;
        }
        if (line.Strings.Count == 0 || !DisplayCharacterArguments.IsMatch(args) ||
            !line.Strings.Skip(1).All(s => PlainCharacterString(s) || !s.Raw && !s.Triple && s.Body is "{i}" or "{/i}" or "{b}" or "{/b}")) return;
        var first = line.Strings[0];
        if (first.Raw || first.Triple || first.Quote is not ('\'' or '"') || first.Body.Length > 192 ||
            DecodeMarked(first.Body) is not { } template) return;
        if (!dynamicName) scope.RememberActor(variable, template, source, node);
        if (dynamicName && PlainVariable.IsMatch(template))
        {
            scope.UseTemplate("[" + template + "]",source,node);
            scope.Reference(template,"","",source,node,true);
            return;
        }
        scope.UseTemplate(template,source,node);
        var match = LabelTemplate.Match(template);
        if (match.Success)
            scope.Reference(match.Groups["symbol"].Value,match.Groups["prefix"].Value,
                match.Groups["suffix"].Value,source,node,advisory || !StaticCharacterArguments.IsMatch(args));
    }

    internal static void InspectCompiledCharacter(CharacterDefinitions scope,string variable,string expression,
        string source,string node,CancellationToken token,bool advisory=false)
    {
        // Both the plain identifier and the assignment operator were checked
        // by the inert AST reader. Require exactly one projected statement.
        using var input = new StringReader("define " + variable + " = " + expression);
        using var lines = ReadStatements(input.ReadLine,token).GetEnumerator();
        if (!lines.MoveNext()) return;
        var statement = lines.Current;
        if (lines.MoveNext()) { scope.Define(variable,null,source,node); return; }
        if (variable=="config.save_directory")
        {
            if (SaveSetting.IsMatch(statement.Code) && statement.Strings is [var directory] && !directory.Raw && !directory.Triple)
                scope.SaveDirectory(directory.Body,source);
            return;
        }
        if (variable.StartsWith("persistent.",StringComparison.Ordinal))
            scope.InspectAssignment(statement,source,node,definition:true);
        else if (variable.StartsWith("character.",StringComparison.Ordinal))
        {
            scope.InspectObjectBindings(variable+" = "+expression,source,node,token);
            if (expression.TrimStart().StartsWith("Character",StringComparison.Ordinal))
                InspectCharacterDefinition(statement with { Code = statement.Code.Remove(7,"character.".Length) },
                    scope,source,node,advisory:true,bind:false);
        }
        else InspectCharacterDefinition(statement,scope,source,node,advisory);
    }

    // Some compiled games initialize a names table in an inert, guarded
    // block. Accept only a single guard followed entirely by one-level string
    // constants. No evaluation, branch execution or general Python scanning.
    internal static void InspectCompiledDefaults(CharacterDefinitions scope,string body,string source,int line,
        CancellationToken token)
    {
        if (body.Length > 16384 || !body.TrimStart().StartsWith("if not hasattr",StringComparison.Ordinal)) return;
        using var reader = new StringReader(body);
        using var lines = ReadStatements(reader.ReadLine,token).GetEnumerator();
        if (!lines.MoveNext() || !DefaultsGuard.IsMatch(lines.Current.Code) ||
            lines.Current.Strings is not [var guard] || !PlainCharacterString(guard) ||
            !PlainVariable.IsMatch(guard.Body)) return;
        int indent = -1;
        var values = new List<(string Name,string Value,int Line)>();
        while (lines.MoveNext())
        {
            var row = lines.Current;
            if (indent < 0) indent = row.Indent;
            var match = GuardedLiteral.Match(row.Code);
            if (indent<=0 || row.Indent != indent || !match.Success || row.Strings is not [var literal] ||
                !PlainCharacterString(literal) || DecodeMarked(literal.Body) is not { } text ||
                match.Groups["id"].Length > 256) return;
            values.Add((match.Groups["id"].Value,text,row.Number));
        }
        foreach (var item in values)
            scope.Define(item.Name,IsCharacterLabel(item.Value) ? item.Value : null,source,
                $"line:{(long)line+item.Line-1}",display:true);
    }
}
