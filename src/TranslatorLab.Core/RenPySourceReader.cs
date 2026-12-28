using System.Text;
using static TranslatorLab.App.CreatorRenPy;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // Treat scripts and archives as data. Only candidate display strings enter the provider.
    private const string StringToken = """(?:"(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*')""";
    private static readonly Regex ProjectLine = Pattern(
        $@"(?:(?<screen>textbutton|text|label|tooltip) +|(?<actor>{StringToken}|{Id}(?:\.{Id})*)(?: +@? *-?{Id})* +)?" +
        $@"(?<marked>_+\( *)?(?<body>{StringToken})(?<tail>.*)");
    // The screen parser also accepts text"..." without a separator. Keep this
    // grammar local to screens so similarly named speakers remain dialogue.
    private static readonly Regex CompactScreen = Pattern(
        "(?<screen>textbutton|text|label|tooltip)(?<body>\"\")(?<tail>.*)");
    // The Ren'Py lexer can stop a speaker or attribute at the opening quote.
    // Match only projected literals, after excluding Python and screen blocks.
    private static readonly Regex CompactSay = Pattern(
        $@"(?<actor>{Id}(?:\.{Id})*)(?: +@? *-?{Id})*" +
        "(?<body>\"\")(?<tail>.*)");
    private const string Branch = "(?:\"\"|_{1,2} *\\( *\"\" *\\))";
    private const string Variable = Id + @"(?:\." + Id + ")*";
    private static readonly Regex ConditionalScreen = Pattern(
        @"(?<screen>textbutton|text|label|tooltip) +\( *(?<yes>" + Branch +
        @") +if +(?:not +)?" + Variable + @"(?: *(?:==|!=) *(?:" + Variable +
        "|[0-9]+|\"\"))? +else +(?<no>" + Branch + @") *\)(?<tail>.*)");

    private static readonly Regex LanguageCall = new(@"\bLanguage\s*\(",RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    internal static bool HasLanguageAction(Func<string?> readLine,CancellationToken token) =>
        ReadStatements(readLine,token).Any(statement=>LanguageCall.IsMatch(statement.Code));

    private static bool ScreenTail(string tail)
    {
        if(tail.Length==0)return true;
        if(tail[0]==':')return true;
        // Properties can follow the closing quote directly, e.g. text"Hi"style "title".
        var suffix=tail.AsSpan().TrimStart();
        if(suffix.IsEmpty || suffix[0]==':')return true;
        if(!char.IsAsciiLetter(suffix[0]) && suffix[0]!='_')return false;
        int end=0;
        while(end<suffix.Length && (char.IsAsciiLetterOrDigit(suffix[end]) || suffix[end]=='_'))end++;
        return suffix[..end] is not ("if" or "else" or "and" or "or" or "in" or "is" or "not");
    }

    private static readonly Regex InitScreen = Pattern(@"init +(?:-?\d+ +)?(?<header>screen +.+:)");
    private static readonly Regex PlainInit = Pattern(@"init(?: +-?[0-9]+)? *:");
    private static readonly Regex PythonBlock = Pattern(@"(?:init(?: +-?\d+)? +)?python(?: +.*)? *: *(?:#.*)?");
    private static readonly Regex SayTail = Pattern($@"(?: +nointeract)?(?: +id +{Id})?(?: +with +{Id})? *(?:#.*)?");
    private static readonly Regex ChoiceTail = Pattern(@"(?: +if +.+)? *: *(?:#.*)?");

    // Only inspect the projected syntax: literal bodies are already out of band.
    // A menu item or a say statement can carry args. Those args (including paths,
    // callbacks and condition data) and transition parameters are never display keys.
    private static readonly Regex Transition = Pattern($@" +with +{Id}(?:\.{Id})* *");
    private static bool ArgumentList(ReadOnlySpan<char> text,out int end)
    {
        end=0;
        if(text.IsEmpty || text[0]!='(')return false;
        Span<char> expected=stackalloc char[64];
        int depth=0;
        for(int i=0;i<text.Length;i++)
        {
            char ch=text[i];
            if(ch is '(' or '[' or '{')
            {
                if(depth==expected.Length)return false;
                expected[depth++]=ch switch{'('=>')','['=>']',_=>'}'};
            }
            else if(ch is ')' or ']' or '}')
            {
                if(depth==0 || ch!=expected[--depth])return false;
                if(depth==0){end=i+1;return true;}
            }
            else if(ch==';')return false;
        }
        return false;
    }

    private static bool ReadTail(ReadOnlySpan<char> tail,out bool choice)
    {
        choice=false;
        if(ArgumentList(tail.TrimStart(),out int end))tail=tail.TrimStart()[end..];
        if(ChoiceTail.IsMatch(tail)){choice=true;return true;}
        if(SayTail.IsMatch(tail))return true;
        int with=tail.IndexOf(" with ",StringComparison.Ordinal);
        if(with<0 || !SayTail.IsMatch(tail[..with]))return false;
        var transition=tail[with..];
        int open=transition.IndexOf('(');
        return open>0 && Transition.IsMatch(transition[..open]) &&
            ArgumentList(transition[open..],out int length) && transition[(open+length)..].Trim().IsEmpty;
    }

    private static bool TryReadRenPyBlockName(string line, string keyword, out string name)
    {
        name = string.Empty;
        if (!line.StartsWith(keyword + " ", StringComparison.Ordinal)
            || !line.EndsWith(':'))
        {
            return false;
        }

        var candidate = line[(keyword.Length + 1)..^1].Trim();
        var end = candidate.IndexOfAny([' ', '(', '[']);
        name = end >= 0 ? candidate[..end] : candidate;
        return name.Length > 0 && name.All(character =>
            char.IsLetterOrDigit(character) || character is '_' or '.');
    }

    // A choice in a story can also be named "Save". Require both a
    // recognized screen and an explicit system action on the same button.
    private static readonly Regex SystemAction = new(
        @"(?:^|\s)action\s+(?:ShowMenu|Start|Return|MainMenu|QuickSave|QuickLoad|Rollback|Skip|Quit|FileAction|FileSave|FileLoad|ShowPreferences|Preference)\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static int Scan(Func<string?> readLine,string context,CancellationToken token,
        Action<string,string,string,int> emit,Action<string,int>? emitSystemButton=null,
        Action<int>? enterLabel=null, bool includeCharacterNames=false,
        CharacterDefinitions? characterScope=null, string characterSource="", int characterOffset=0,
        Action<int>? choiceMenu=null,Action<int>? choiceFlow=null,Action<CatalogEntry>? chat=null)
    {
        int skipped=0;
        var phone = chat == null ? null : new RenPyCompiledChat.Phone(characterSource, chat, characterOffset, compiled:false);
        HashSet<string>? sayLabels = null;
        int block=-1,screen=-1,initIndent=-1;
        int initPythonIndent=-1;
        StringBuilder? initBody = null;
        int initLine=0,firstPythonLine=0;
        bool insideInit=false;
        void FinishInit()
        {
            if (initBody == null) return;
            characterScope!.InspectPython(initBody.ToString(),characterSource,firstPythonLine,token,init:insideInit);
            initBody = null;
        }
        bool story=false,imageBlock=false;
        bool python=false,systemScreen=false;
        var modes=new Stack<(int Indent,string Separator)>();
        modes.Push((-1,"\n\n"));
        var hover = new ScreenHover();
        var menus = new Stack<(int Indent, int Line, int Flow)>();
        int flow=0, previousIndent=-1;
        foreach(var statement in ReadStatements(readLine,token))
        {
            var (n,indent,line,strings)=statement;
            if(line.Length==0){skipped++;continue;}
            phone?.Read(statement, line[0] == '$' || python && block >= 0 && indent > block);
            // A dedent joins paths whose last spoken line may be different.
            // Keep a menu's incoming flow while giving each option body its own.
            if (flow==0 || indent<previousIndent || line is "return" or "else:"
                || line.StartsWith("label ",StringComparison.Ordinal)
                || line.StartsWith("if ",StringComparison.Ordinal) || line.StartsWith("elif ",StringComparison.Ordinal)
                || line.StartsWith("while ",StringComparison.Ordinal) || line.StartsWith("jump ",StringComparison.Ordinal)
                || line.StartsWith("return ",StringComparison.Ordinal)
                || line.StartsWith("call ",StringComparison.Ordinal) && !line.StartsWith("call screen ",StringComparison.Ordinal))
                flow=n;
            previousIndent=indent;
            choiceFlow?.Invoke(flow);
            if (indent == 0) initIndent = PlainInit.IsMatch(line) ? 0 : -1;
            if (includeCharacterNames && characterScope!=null && (indent==0 || initIndent==indent) &&
                line.Contains("config.save_directory",StringComparison.Ordinal) && SaveSetting.IsMatch(line) &&
                strings is [var directory] && !directory.Raw && !directory.Triple)
                characterScope.SaveDirectory(directory.Body,characterSource);
            else if (initIndent == 0) initIndent = indent;
            while(modes.Peek().Indent>indent)modes.Pop();
            void ReadCalls(bool only=false)=>ReadMarked(statement,token,
                (text,at)=>emit(text,"ui",context,at),only,(text,at)=>emit(text,"dialogue",context,at));
            if(block>=0 && indent>block)
            {
                if(python)
                {
                    if (initBody != null)
                    {
                        if (initBody.Length > 131072 || indent > 256 || statement.Code.Length > 131072)
                            initBody = null;
                        else
                        {
                            int gap=characterOffset+n-initLine;
                            if (gap is >=0 and <131072)
                            {
                                initBody.Append('\n',gap).Append(' ',indent).Append(RestoreStatement(statement));
                                initLine=characterOffset+n;
                            }
                            else initBody=null;
                        }
                    }
                    if (initPythonIndent == 0) initPythonIndent = indent;
                    if (initPythonIndent == indent) ReadInitCharacter(statement,emit);
                    if (initPythonIndent > 0 && characterScope != null && line.Contains("dayname",StringComparison.Ordinal))
                        TrackWeekdayAssignment(statement,characterScope,python:true,topLevel:initPythonIndent == indent);
                    ReadCalls();
                }
                else if(imageBlock && line.StartsWith("Text(",StringComparison.Ordinal))ReadCalls(true);
                continue;
            }
            FinishInit();
            block=-1;
            imageBlock=line.StartsWith("image ",StringComparison.Ordinal) && line.EndsWith(':');
            if(line.StartsWith("init ",StringComparison.Ordinal) && InitScreen.Match(line) is {Success:true} init)
                line=init.Groups["header"].Value;
            python=PythonBlock.IsMatch(line);
            initPythonIndent = includeCharacterNames && python && indent == 0 && PlainInitPython.IsMatch(line) ? 0 : -1;
            insideInit=initPythonIndent==0;
            if (includeCharacterNames && characterScope != null && (insideInit ||
                story && screen<0 && line=="python:"))
            {
                initBody = new();
                firstPythonLine = initLine = characterOffset + n + 1;
            }
            bool dollar = (story && screen<0 || initIndent>0 && indent==initIndent) && line.StartsWith("$ ",StringComparison.Ordinal);
            if (includeCharacterNames && characterScope != null && screen < 0 &&
                (dollar ||
                 indent == 0 && (line.StartsWith("default persistent.",StringComparison.Ordinal) ||
                                 line.StartsWith("define persistent.",StringComparison.Ordinal))))
                characterScope.InspectAssignment(statement,characterSource,$"line:{characterOffset+n}",definition:!line.StartsWith('$'));
            if (includeCharacterNames && (line.StartsWith("define ", StringComparison.Ordinal) ||
                line.StartsWith("default ",StringComparison.Ordinal) ||
                dollar))
            {
                bool plain = indent == 0 || initIndent > 0 && indent == initIndent;
                bool define = line.StartsWith("define ",StringComparison.Ordinal);
                if (characterScope != null && line.Contains("dayname",StringComparison.Ordinal))
                    TrackWeekdayAssignment(statement,characterScope,python:false,topLevel:plain);
                var declaration = statement with
                {
                    Indent = plain || story && screen < 0 ? 0 : indent,
                    Code = define ? line : "define" + line[line.IndexOf(' ')..],
                    // String offsets refer to the projected code. Changing the
                    // keyword length must not shift literals into adjacent args.
                    Strings = define ? strings : strings.Select(value=>value with
                        { Offset=value.Offset+6-line.IndexOf(' ') }).ToList()
                };
                if (characterScope != null && declaration.Indent == 0)
                    InspectCharacterDefinition(declaration,characterScope,characterSource,$"line:{characterOffset + n}",
                        !plain || !define,bind:plain && !line.StartsWith('$'));
                if (ReadCharacterDefinition(declaration, emit, !plain || !define)) continue;
            }
            if(line.StartsWith('$') || line.StartsWith("define ",StringComparison.Ordinal) ||
                line.StartsWith("default ",StringComparison.Ordinal))
                ReadCalls();
            if(line.Length>16384){skipped++;continue;}
            if(indent<=screen)screen=-1;
            while (menus.Count > 0 && indent <= menus.Peek().Indent) menus.Pop();
            if (screen<0 && (line=="menu:" || line.StartsWith("menu ",StringComparison.Ordinal)
                || line.StartsWith("menu(",StringComparison.Ordinal)) && line.EndsWith(':'))
                menus.Push((indent,n,flow));
            if (includeCharacterNames) hover.Observe(statement,screen,context,initIndent>0 && initIndent==indent,emit,token);
            if (includeCharacterNames && characterScope != null && strings.Count != 0)
                TrackScreenAlternatives(statement, screen >= 0, story, characterScope, characterSource, characterOffset, token);
            // Ren'Py labels may fall through to statements at the very same
            // indentation. A nested label need not end the enclosing story.
            if(story && indent==0 && (line.StartsWith("screen ",StringComparison.Ordinal) ||
               line.StartsWith("init ",StringComparison.Ordinal) || line.StartsWith("translate ",StringComparison.Ordinal) ||
               line.StartsWith("testsuite ",StringComparison.Ordinal) || line.StartsWith("testcase ",StringComparison.Ordinal)))
                story=false;
            // A screen label _("Message"): is a widget. A nested label inside
            // an alternative is a jump target, not a boundary for its siblings.
            if(screen<0 && TryReadRenPyBlockName(line,"label",out var label))
            {
                context="label:"+label;
                story=true;
                if (menus.Count == 0) enterLabel?.Invoke(n);
            }
            if(TryReadRenPyBlockName(line,"screen",out var screenName))context="screen:"+screenName;
            if(line.StartsWith("screen ",StringComparison.Ordinal))
            {
                hover.BeginScreen();
                screen=indent;
                systemScreen=screenName is "navigation" or "main_menu" or "quick_menu" or "game_menu"
                    or "preferences" or "save" or "load" or "file_slots" or "history" or "help" or "about";
                continue;
            }
            bool shown=line.StartsWith("show text ",StringComparison.Ordinal) ||
                line.StartsWith("show expression Text(",StringComparison.Ordinal);
            if(python || line.StartsWith("translate ",StringComparison.Ordinal) ||
                line.StartsWith("testcase ",StringComparison.Ordinal) || line.StartsWith("testsuite ",StringComparison.Ordinal) ||
                line.StartsWith("style ",StringComparison.Ordinal) ||
                (line.EndsWith(':') && line.Split(' ',2)[0] is "image" or "transform" or "layeredimage" or "show" or "scene" or "camera" or "hide"))
            {
                block=indent;
                if(!shown)continue;
            }
            if(line is "rpy monologue single" or "rpy monologue double" or "rpy monologue none")
            {
                if(modes.Peek().Indent==indent)modes.Pop();
                modes.Push((indent,line switch {
                    "rpy monologue single"=>"\n",
                    "rpy monologue double"=>"\n\n",
                    _=>""
                }));
                continue;
            }
            if(line[0]=='$'){skipped++;continue;}
            if(strings.Count==0)continue;
            if(screen<0 && shown)
            {
                var first=strings[0];
                var prefix=line[..first.Offset].Trim();
                var suffixText=line[(first.Offset+2)..].TrimStart();
                if(!first.Triple && (
                    prefix=="show text" && (suffixText.Length==0 || char.IsAsciiLetter(suffixText[0]) || suffixText[0]==':') ||
                    prefix=="show expression Text(" && suffixText.Length>0 && suffixText[0] is ')' or ','))
                    Emit(first,"ui",n);
                continue;
            }
            if(screen>=0 || line.StartsWith("image ",StringComparison.Ordinal))
                ReadCalls(true);
            var m=ProjectLine.Match(line);
            if(!m.Success && screen<0 && story)
            {
                m=CompactSay.Match(line);
                if(m.Success && m.Groups["actor"].Value is "_" or "tooltip")
                    continue;
            }
            if(!m.Success && screen>=0)
            {
                m=CompactScreen.Match(line);
                if(!m.Success)
                {
                    // Only the two complete display branches are candidates. A
                    // comparison may itself contain a label, filename or key.
                    var conditional=ConditionalScreen.Match(line);
                    if(!conditional.Success || !ScreenTail(conditional.Groups["tail"].Value))continue;
                    bool isButton=conditional.Groups["screen"].Value=="textbutton";
                    if(isButton && LanguageCall.IsMatch(conditional.Groups["tail"].Value))continue;
                    var yes=strings[0];
                    var noGroup=conditional.Groups["no"];
                    var no=strings.FirstOrDefault(s=>s.Offset>=noGroup.Index && s.Offset<noGroup.Index+noGroup.Length);
                    if(no==null || yes.Triple || no.Triple)continue;
                    string category=isButton?"menu":"ui";
                    Emit(yes,category,yes.Number);
                    if(no.Body!=yes.Body || no.Raw!=yes.Raw)Emit(no,category,no.Number);
                    continue;
                }
            }
            if(!m.Success)continue;
            // Screen language has properties that resemble character dialogue.
            // Only display statements qualify, and language names stay native.
            if(screen>=0 && !m.Groups["screen"].Success)continue;
            if(m.Groups["screen"].Value=="textbutton" &&
                LanguageCall.IsMatch(m.Groups["tail"].Value))continue;
            var actor=m.Groups["actor"].Value;
            if(IsStatement(actor.Split('.')[0]) && actor!="extend")continue;
            var tail=m.Groups["tail"].Value;
            if(m.Groups["marked"].Success)
            {
                if(!tail.TrimStart().StartsWith(')'))continue;
                tail=tail.TrimStart()[1..];
            }
            // An expression such as text "score: " + str(points) is not an exact display key.
            if(m.Groups["screen"].Success && !ScreenTail(tail))
            {
                if (includeCharacterNames && screen >= 0 && m.Groups["screen"].Value is "text" or "label" &&
                    ScreenStatFormat(statement,tail) is { } stat)
                    emit(stat,"ui",context,n);
                continue;
            }
            // A transition may directly follow the closing quote.
            if(tail.StartsWith("with ",StringComparison.Ordinal))tail=" "+tail;
            bool choice=false;
            if(!m.Groups["screen"].Success && !ReadTail(tail,out choice))
            {skipped++;continue;}
            var literal=strings.FirstOrDefault(x=>x.Offset==m.Groups["body"].Index);
            if(literal==null)continue;
            if(literal.Triple && (m.Groups["screen"].Success || m.Groups["marked"].Success || choice))
            {skipped++;continue;}
            string kind=m.Groups["screen"].Value switch
            {
                "textbutton"=>"menu",
                "text" or "tooltip" or "label"=>"ui",
                _ when choice=>"menu",
                _ when m.Groups["marked"].Success && actor.Length==0=>"ui",
                _=>"dialogue"
            };
            bool button=emitSystemButton!=null && screen>=0 && systemScreen &&
                m.Groups["screen"].Value=="textbutton" && SystemAction.IsMatch(tail);
            // Screen _() arguments are Python strings. In particular, two
            // adjacent spaces are significant in the native lookup key.
            if(screen>=0 && m.Groups["marked"].Success && !literal.Raw &&
                DecodeMarked(literal.Body) is { } decoded)
                literal=literal with {Body=decoded,Raw=true};
            if (kind=="menu")
            {
                bool option=menus.TryPeek(out var menu) && choice;
                choiceMenu?.Invoke(option ? menu.Line : 0);
                if (option)
                {
                    choiceFlow?.Invoke(menu.Flow);
                    flow=n;
                }
            }
            Emit(literal,kind,n,button);
            if (includeCharacterNames && story && kind == "dialogue" && actor == "\"\"" &&
                strings[0] is { Raw:false, Triple:false } who && who.Offset == m.Groups["actor"].Index &&
                DisplaySpeaker(DecodeMarked(who.Body),characterScope,characterSource,characterOffset+n) is { } speakerLabel &&
                (sayLabels ??= new(StringComparer.Ordinal)).Add(speakerLabel))
                emit(speakerLabel,"name","character-display",n);
        }
        FinishInit();
        return skipped;

        void Emit(SourceString literal,string kind,int line,bool systemButton=false)
        {
            foreach(var text in Expand(literal,modes.Peek().Separator))
            {
                if(string.IsNullOrWhiteSpace(text) || text.Length>8192 || !text.Any(char.IsLetter))continue;
                if(systemButton)emitSystemButton!(text,line);
                else emit(text,kind,context,line);
            }
        }
    }

    internal sealed record SourceString(int Offset, string Body, bool Raw, bool Triple, int Number, char Quote);
    internal sealed record LogicalLine(int Number, int Indent, string Code, List<SourceString> Strings);

    // Project only the statement shape for the grammar. Bodies are kept separately
    // so comments, quotes and brackets inside dialogue cannot change its structure.
    private static IEnumerable<LogicalLine> ReadStatements(Func<string?> readLine, CancellationToken token)
    {
        int number = 0;
        while (readLine() is { } raw)
        {
            token.ThrowIfCancellationRequested();
            int start = ++number;
            // A catalog sliced on LF can retain the CR of a Windows line
            // ending. Normalize that delimiter just like TextReader.ReadLine.
            if (raw.EndsWith('\r')) raw = raw[..^1];
            var line = raw.TrimStart();
            if (line.Length == 0 || line[0] == '#') continue;
            int indent = raw.Length - line.Length;
            var code = new StringBuilder();
            var body = new StringBuilder();
            var strings = new List<SourceString>();
            int depth = 0, length = 0, quoteLine = 0;
            char quote = '\0';
            bool triple = false, literal = false, oversized = false;
            while (true)
            {
                length += line.Length + 1;
                oversized |= length > 1024 * 1024;
                bool continued = false;
                for (int i = 0; i < line.Length; i++)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    char ch = line[i];
                    bool three = i + 2 < line.Length && line[i + 1] == ch && line[i + 2] == ch;
                    if (quote != '\0')
                    {
                        if (ch == quote && (!triple || three))
                        {
                            if (strings.Count >= 16384) oversized = true;
                            if (!oversized)
                            {
                                strings.Add(new(code.Length, body.ToString(), literal, triple, quoteLine, quote));
                                code.Append("\"\"");
                            }
                            if (triple) i += 2;
                            quote = '\0';
                            body.Clear();
                        }
                        else
                        {
                            if (!oversized) body.Append(ch);
                            if (ch == '\\' && i + 1 < line.Length)
                            {
                                i++;
                                if (!oversized) body.Append(line[i]);
                            }
                        }
                        continue;
                    }
                    if (ch == '#') break;
                    if (ch is '"' or '\'' or '`')
                    {
                        quote = ch;
                        quoteLine = number;
                        triple = three;
                        literal = i > 0 && line[i - 1] == 'r' && (i == 1 || char.IsWhiteSpace(line[i - 2]) || line[i - 2] == '(');
                        if (literal && !oversized) code.Length--;
                        if (triple) i += 2;
                        continue;
                    }
                    if (ch == '\\' && i == line.Length - 1) { continued = true; break; }
                    if (ch is '(' or '[' or '{') depth++;
                    if (ch is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
                    if (!oversized) code.Append(ch=='\t'?' ':ch);
                }
                if (quote == '\0' && depth == 0 && !continued) break;
                if (readLine() is not { } next) { oversized = true; break; }
                number++;
                line = next.EndsWith('\r') ? next[..^1] : next;
                if (oversized) continue;
                if (quote != '\0') body.Append('\n');
                else code.Append(' ');
            }
            if (oversized) yield return new(start, indent, "", []);
            else yield return new(start, indent, code.ToString().TrimEnd(), strings);
        }
    }

    private static IEnumerable<string?> Expand(SourceString value, string separator)
    {
        if (value.Raw) { yield return value.Body; yield break; }
        if (!value.Triple)
        {
            yield return Unquote(value.Body.Replace('\n', ' '));
            yield break;
        }
        var paragraphs = Regex.Replace(value.Body, @"[ ]*\n[ ]*", "\n", RegexOptions.NonBacktracking);
        foreach (string part in separator.Length == 0 ? new[] { paragraphs } : paragraphs.Split(separator))
        {
            var text = part.Trim();
            if (text.Length == 0) continue;
            yield return Unquote(separator.Length == 0 ? text : text.Replace('\n', ' '));
        }
    }
}
