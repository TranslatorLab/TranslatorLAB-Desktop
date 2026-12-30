using System.Text;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// A bounded structural reader, not a Python deserializer. Class names are inert
// labels. No loading modules, resolving globals, calling constructors or REDUCE.
internal static class RenPyCompiledDialogue
{
    private sealed record Symbol(string Module,string Name);
    private sealed class Statements : List<object?>
    {
        public int Flow;
    }
    private sealed class Node(Symbol? type,int offset)
    {
        public string? Expression;
        public string? FirstArgument;
        public bool LanguageChoice;
        public string? Dialogue;
        public int DialogueLine;
        public int DialogueIndex = -1;
        public int FlowStart, FlowCount;
        public Symbol? Type { get; }=type;
        public int Offset { get; }=offset;
    }
    private sealed class Fields
    {
        public string? Variable;
        public string? Target;
        public Node? Args;
        public List<object?>? Arguments;
        public Node? Code;
        public bool NonPlainDefinition;
        public bool CharacterStore;
        public string? NamePrefix;
        public Symbol? Display;
        public List<object?>? Positional,Keywords;
        public int Line,ScreenLine;
        public string? Say, Speaker;
        public string? Old, New, Language, Id, Alternate;
        public List<object?>? Choices;
        public List<object?>? TranslationBody;
    }
    private sealed record TupleValue(object? First, object? Second, bool IsCaption);
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly Regex CharacterVariable=CreatorRenPy.Pattern(CreatorRenPy.Id);
    private static readonly object PythonNone=new();

    // The two serialization forms of a screen expression are a REDUCE
    // projected string and a protocol-2 NEWOBJ node. Read the latter only
    // in the same PyExpr namespaces as REDUCE. Never coerce arbitrary nodes.
    private static string? ScreenExpression(object? value) => value switch
    {
        string text => text,
        Node {Type:{Module:"renpy.ast" or "renpy.python" or "renpy.astsupport",Name:"PyExpr"},
            Expression:string expression} => expression,
        _ => null
    };

    internal readonly record struct Visible(string Text,string Kind,int Line,int Offset)
    {
        public int StoryChapter { get; init; }
        public int ChoiceFlow { get; init; }
        public bool DisplayOnly { get; init; }
        public string? Original { get; init; }
        public string? TranslationId { get; init; }
        public string? Language { get; init; }
        public string? Alternate { get; init; }
    }

    internal static IReadOnlyList<string> Read(byte[] data,CancellationToken token) =>
        ReadVisible(data,token,includeMarkers:true).Select(row=>row.Text).ToArray();

    // A live scan already reads explicit markers from Unicode containers.
    // Return structured rows only after validating the entire graph.
    internal static IReadOnlyList<Visible> ReadVisible(byte[] data,CancellationToken token,bool includeMarkers=false,
        List<(string Name,string Body,int Line)>? chatDefinitions=null,bool includeCharacters=false,
        RenPySourceReader.CharacterDefinitions? characterScope=null,string characterSource="",string? translationLanguage=null,
        bool catalogLanguages=false, GameTextCatalogScanner.ScreenExpressions? screenExpressions=null)
    {
        var stack=new List<object?>();
        var marks=new Stack<int>();
        var memo=new Dictionary<int,object?>();
        var result=new List<Visible>();
        var labels=new List<(int Line,int Offset)>();
        HashSet<string>? sayLabels = null;
        using var stream=new MemoryStream(data,false);
        using var input=new BinaryReader(stream,Utf8);
        int operations=0, inspected=0;
        bool readDefinitions=includeCharacters || chatDefinitions!=null;
        var definitions = new List<(string Variable,string Expression,int Line,int Offset,bool Advisory)>();
        var pythonBlocks = new List<(string Body,int Line)>();
        var quotedTemplates = new Dictionary<string,int>(StringComparer.Ordinal);
        int remainingPythonChars=8*1024*1024;
        int remainingDefinitionChars=4*1024*1024, remainingCharacterCalls=8192;
        InvalidDataException Bad()=>new("Unsupported or malformed Ren'Py AST.");
        object? Pop()
        {
            if(stack.Count<= (marks.TryPeek(out var m)?m:0))throw Bad();
            var value=stack[^1];
            stack.RemoveAt(stack.Count-1);
            return value;
        }
        void Skip(long count)
        {
            if(count<0 || count>stream.Length-stream.Position)throw Bad();
            stream.Position+=count;
        }
        string Text(long length,bool unicode=false)
        {
            if(length<0 || length>8*1024*1024 || length>stream.Length-stream.Position)throw Bad();
            var s=Utf8.GetString(data,(int)stream.Position,(int)length);
            Skip(length);
            if(includeMarkers && unicode && length <=RenPySourceReader.MaxContainerBytes)
                RenPySourceReader.ReadMarkedContainer(s,token,text=>Add(text,"ui",0),text=>Add(text,"dialogue",0));
            return s;
        }
        string Line()
        {
            int end=Array.IndexOf(data,(byte)10,(int)stream.Position);
            if(end<0 || end-stream.Position>256)throw Bad();
            var s=Text(end-stream.Position);
            Skip(1);
            return s;
        }
        int Mark()=>marks.TryPop(out var i)?i:throw Bad();
        void Tuple(int count)
        {
            int i=stack.Count-count;
            if(i<0 || (marks.TryPeek(out var mark) && mark>i))throw Bad();
            var t=new TupleValue(count>0?stack[i]:null,count>1?stack[i+1]:null,
                count==3 && (stack[i+2]==null || ReferenceEquals(stack[i+2],PythonNone)));
            stack.RemoveRange(i,count);
            stack.Add(t);
        }
        void Put(int index)
        {
            if(index<0 || stack.Count==0 || memo.Count>=500000)throw Bad();
            memo[index]=stack[^1];
        }
        void Get(int index)=>stack.Add(memo.TryGetValue(index,out var value)?value:throw Bad());
        void Merge(int i,bool dict)
        {
            if(i<1 || i>stack.Count || (dict && (stack.Count-i)%2!=0))throw Bad();
            if(stack[i-1] is Fields fields && dict)
            {
                for(int j=i;j<stack.Count;j+=2)
                {
                    if(stack[j] is not string key)continue;
                    if (screenExpressions != null)
                    {
                        if (key=="arguments") fields.Arguments=stack[j+1] as List<object?>;
                        if (key=="target") fields.Target=stack[j+1] as string;
                        if (key=="args") fields.Args=stack[j+1] as Node;
                    }
                    if(key=="displayable")fields.Display=stack[j+1] as Symbol;
                    if(key=="keyword")fields.Keywords=stack[j+1] as List<object?>;
                    if(key=="positional")fields.Positional=stack[j+1] as List<object?>;
                    if(key=="location" && stack[j+1] is TupleValue { First:string, Second:int screenLine })
                        fields.ScreenLine=Math.Max(0,screenLine);
                    if(key=="linenumber" && stack[j+1] is int line)fields.Line=Math.Max(0,line);
                    if(readDefinitions && key=="varname")fields.Variable=stack[j+1] as string;
                    if(readDefinitions && key=="code")fields.Code=stack[j+1] as Node;
                    // Older ASTs omit these fields. Only the default store
                    // supplies bindings. A narrowly matched character or
                    // title namespace may supply a literal display label.
                    if(includeCharacters && key=="store" && stack[j+1] is not "store")
                    {
                        fields.CharacterStore = true;
                        if (stack[j+1] is string scopeName && scopeName.StartsWith("store.",StringComparison.Ordinal)
                            && scopeName.Length is >6 and <= 16 && CharacterVariable.IsMatch(scopeName[6..]))
                        {
                            if (scopeName != "store.character") fields.NamePrefix = scopeName[6..];
                        }
                        else fields.NonPlainDefinition=true;
                    }
                    if(includeCharacters && (key=="operator" && stack[j+1] is not "="
                        || key=="index" && !ReferenceEquals(stack[j+1],PythonNone)))
                        fields.NonPlainDefinition=true;
                    if(key=="what")fields.Say=stack[j+1] as string;
                    if (translationLanguage != null || catalogLanguages)
                    {
                        if (key=="old") fields.Old=stack[j+1] as string;
                        if (key=="new") fields.New=stack[j+1] as string;
                        if (key=="language") fields.Language=stack[j+1] as string;
                        if (key=="identifier") fields.Id=stack[j+1] as string;
                        if (key=="alternate") fields.Alternate=stack[j+1] as string;
                        if (key=="block") fields.TranslationBody=stack[j+1] as List<object?>;
                    }
                    if(includeCharacters && key=="who")
                        fields.Speaker = stack[j+1] switch
                        {
                            string name => name,
                            Node {Type.Name:"PyExpr"} expr => expr.Expression,
                            _ => null
                        };
                    if(key=="items")fields.Choices=stack[j+1] as List<object?>;
                }
            }
            if(!dict && stack[i-1] is Statements list)
                for(int j=i;j<stack.Count;j++)
                {
                    list.Add(stack[j]);
                    // Nested branches are distinct statement lists. Bind a menu
                    // to its own siblings only, never to the last option body
                    // encountered while reading its serialized children.
                    if (stack[j] is not Node { Type: {Module:"renpy.ast"} type } node) continue;
                    if (node.FlowCount>0)
                    {
                        if (list.Flow==0) list.Flow=node.Offset+1;
                        for (int k=node.FlowStart;k<node.FlowStart+node.FlowCount;k++)
                            result[k]=result[k] with {ChoiceFlow=list.Flow};
                        node.FlowCount=0;
                    }
                    if (type.Name is "Label" or "Menu" or "If" or "While" or "Jump" or "Return" or "Call")
                        list.Flow=0;
                }
            stack.RemoveRange(i,stack.Count-i);
        }
        void Add(string? text,string kind,int line,bool screenButton=false,bool displayOnly=false)
        {
            if(text is not {Length:>0 and <=8192})return;
            if((inspected+=text.Length)>16*1024*1024 || result.Count>=250000)throw Bad();
            result.Add(new(text,kind,line,(int)stream.Position-1){StoryChapter=screenButton?-1:0,DisplayOnly=displayOnly});
        }
        while(stream.Position<stream.Length)
        {
            if(++operations>4000000 || stack.Count>300000 || marks.Count>1024)throw Bad();
            if((operations&1023)==1)token.ThrowIfCancellationRequested();
            switch(input.ReadByte())
            {
                case 0x80: if(input.ReadByte() is <2 or >5)throw Bad(); break;
                case 0x95: Skip(8);break;
                case (byte)'(': marks.Push(stack.Count);break;
                // Unknown/unsupported values must not masquerade as a None index.
                case (byte)'N':stack.Add(includeCharacters?PythonNone:null);break;
                case 0x88:case 0x89:case (byte)')':stack.Add(null);break;
                case (byte)'K':stack.Add((int)input.ReadByte());break;
                case (byte)'M':stack.Add((int)input.ReadUInt16());break;
                case (byte)'J':stack.Add(input.ReadInt32());break;
                case (byte)'G':Skip(8);stack.Add(null);break;
                case (byte)'C':case 0x8a:Skip(input.ReadByte());stack.Add(null);break;
                case (byte)'B':case 0x8b:Skip(input.ReadInt32());stack.Add(null);break;
                case 0x8e:case 0x96:Skip(input.ReadInt64());stack.Add(null);break;
                case (byte)'U':stack.Add(Text(input.ReadByte()));break;
                case 0x8c:stack.Add(Text(input.ReadByte(),true));break;
                case (byte)'X':stack.Add(Text(input.ReadInt32(),true));break;
                case (byte)'T':stack.Add(Text(input.ReadInt32()));break;
                case 0x8d:stack.Add(Text(input.ReadInt64(),true));break;
                case (byte)'q':Put(input.ReadByte());break;
                case (byte)'r':Put(input.ReadInt32());break;
                case 0x94:Put(memo.Count);break;
                case (byte)'h':Get(input.ReadByte());break;
                case (byte)'j':Get(input.ReadInt32());break;
                case (byte)'c':stack.Add(new Symbol(Line(),Line()));break;
                case 0x93:
                    var name=Pop() as string;var module=Pop() as string;
                    stack.Add(new Symbol(module??"",name??""));break;
                case 0x92:Pop();goto case 0x81;
                case 0x81:
                    var args = Pop() as TupleValue;
                    var instance = new Node(Pop() as Symbol,(int)stream.Position-1);
                    // Protocol 2 commonly represents PyExpr via NEWOBJ and a
                    // later BUILD, not REDUCE. Keep its inert constructor text
                    // on the node only, never treat an arbitrary object as a string.
                    if (instance.Type is
                        {Module:"renpy.ast" or "renpy.python" or "renpy.astsupport",Name:"PyExpr"})
                    {
                        instance.Expression = args?.First as string;
                        screenExpressions?.Observe(instance.Expression,instance.Offset);
                    }
                    stack.Add(instance);
                    break;
                case (byte)'R':
                    var tuple=Pop() as TupleValue;
                    var constructor=Pop() as Symbol;
                    // PyExpr serializes source as its first argument. Keep text only.
                    var expressionText = constructor is {Module:"renpy.ast" or "renpy.python" or "renpy.astsupport",Name:"PyExpr"}
                        ? tuple?.First as string : null;
                    screenExpressions?.Observe(expressionText,(int)stream.Position-1);
                    stack.Add(expressionText);
                    break;
                case (byte)'0':Pop();break;
                case (byte)']':case 0x8f:stack.Add(new Statements());break;
                case (byte)'}':stack.Add(new Fields());break;
                case (byte)'a':Merge(stack.Count-1,false);break;
                case (byte)'s':Merge(stack.Count-2,true);break;
                case (byte)'e':case 0x90:Merge(Mark(),false);break;
                case (byte)'u':Merge(Mark(),true);break;
                case (byte)'t':case 0x91:Tuple(stack.Count-Mark());break;
                case 0x85:Tuple(1);break;
                case 0x86:Tuple(2);break;
                case 0x87:Tuple(3);break;
                case (byte)'b':
                    var state=Pop();
                    if(stack.Count==0)throw Bad();
                    if(readDefinitions && stack[^1] is Node { Type: { Module:"renpy.ast", Name:"PyCode" } } code &&
                        state is TupleValue { First:1 } codeState)
                    {
                        code.Expression = codeState.Second switch
                        {
                            string body => body,
                            Node {Type.Name:"PyExpr",Expression:string nested} when includeCharacters => nested,
                            _ => null
                        };
                        if (codeState.Second is string) screenExpressions?.Observe(code.Expression,code.Offset,block:true);
                    }
                    var fields=state as Fields ?? (state as TupleValue)?.Second as Fields;
                    if (screenExpressions!=null && stack[^1] is Node current)
                    {
                        if (current.Type is {Module:"renpy.parameter",Name:"ArgumentInfo"}
                            && fields?.Arguments is [TupleValue first,..] && ReferenceEquals(first.First,PythonNone))
                        {
                            current.FirstArgument=ScreenExpression(first.Second);
                            if (fields.Arguments is [_, TupleValue second, ..] && ReferenceEquals(second.First,PythonNone)
                                && ScreenExpression(second.Second) is {Length:<=256} command)
                                current.LanguageChoice=command.StartsWith("Language(",StringComparison.Ordinal) && command.EndsWith(')');
                        }
                        if (current.Type is {Module:"renpy.sl2.slast",Name:"SLDisplayable" or "SLScreen"}
                            && fields?.Keywords is { } properties)
                        {
                            if ((operations+=properties.Count)>4000000) throw Bad();
                            foreach (var item in properties)
                                if (item is TupleValue {First:"id" or "style" or "style_prefix" or "layout" or "layer" or "language"} prop
                                    && ScreenExpression(prop.Second) is {Length:<=256} metadata)
                                    screenExpressions.Hide(metadata);
                        }
                        if (current.Type is {Module:"renpy.sl2.slast",Name:"SLUse"}
                            && fields?.Args is {Type:{Module:"renpy.parameter",Name:"ArgumentInfo"},FirstArgument:string argument})
                            screenExpressions.Use(fields.Target,argument,fields.Args.LanguageChoice);
                    }
                    if(stack[^1] is not Node { Type:{} type } || fields==null)break;
                    if(type is {Module:"renpy.sl2.slast",Name:"SLDisplayable"} &&
                        fields.Display is ({Module:"renpy.ui",Name:"_textbutton" or "_text" or "_label"} or
                            {Module:"renpy.text.text",Name:"Text"}) &&
                        fields.Positional is [var firstArgument,..] &&
                        ScreenExpression(firstArgument) is {Length:<=8192} expression)
                    {
                        // SL2 stores keyword arguments as (name, PyExpr) pairs.
                        // Native language names must stay readable across locales.
                        if(fields.Display.Name=="_textbutton" && fields.Keywords is { } keywords)
                        {
                            bool language=false;
                            foreach(var item in keywords)
                            {
                                if(++operations>4000000)throw Bad();
                                if(item is not TupleValue { First:"action" } pair)continue;
                                // An unrecognized action cannot be proved to
                                // leave the player's language unchanged.
                                if(ScreenExpression(pair.Second) is not {Length:<=16384} action){language=true;break;}
                                if(!action.Contains("Language",StringComparison.Ordinal))continue;
                                if((inspected+=action.Length)>16*1024*1024)throw Bad();
                                using var reader=new StringReader("action "+action);
                                if(RenPySourceReader.HasLanguageAction(reader.ReadLine,token)){language=true;break;}
                            }
                            if(language)
                            {
                                screenExpressions?.Hide(expression);
                                continue;
                            }
                        }
                        var literal=expression.Trim();
                        if(literal.StartsWith("_(",StringComparison.Ordinal) && literal.EndsWith(')'))literal=literal[2..^1];
                        if(GameTextCatalogScanner.TryReadWholeRenPyStringLiteral(literal,out var visible,
                            screenDisplay:includeCharacters && fields.Display.Name != "_textbutton"))
                            Add(visible,fields.Display.Name=="_textbutton"?"menu":"ui",fields.ScreenLine,
                                screenButton:fields.Display.Name=="_textbutton");
                        else if (includeCharacters && fields.Display.Name != "_textbutton" &&
                                 RenPySourceReader.CompiledStatFormat(expression,token) is { } stat)
                            Add(stat,"ui",fields.ScreenLine);
                    }
                    if(type.Module!="renpy.ast")break;
                    if (includeCharacters && type.Name is ("Python" or "EarlyPython") && characterScope != null &&
                        fields.Code is { Type: {Module:"renpy.ast",Name:"PyCode"}, Expression:string py } &&
                        !fields.CharacterStore && py.Length is >0 and <=131072 && py.Length <= remainingPythonChars &&
                        pythonBlocks.Count < 32768 && (py.Contains('=') || py.Contains("def ",StringComparison.Ordinal)))
                    {
                        pythonBlocks.Add((py,fields.Line));
                        remainingPythonChars -= py.Length;
                    }
                    if(readDefinitions && (type.Name=="Define" || includeCharacters && type.Name=="Default") &&
                        fields is { Variable:string variable, Code: {Type:{Module:"renpy.ast", Name:"PyCode"},
                            Expression:string expr} })
                    {
                        if(chatDefinitions!=null && type.Name=="Define")
                        {
                            if(chatDefinitions.Count>=2)throw Bad();
                            chatDefinitions.Add((variable,expr,fields.Line));
                        }
                        // Bound repeated references to memoized code independently
                        // of dialogue. Publish only as part of the validated graph.
                        if(includeCharacters && !fields.NonPlainDefinition && remainingCharacterCalls>0
                            && variable.Length is >0 and <=256
                            && expr.Length is >0 and <=16384 && expr.Length+variable.Length<=remainingDefinitionChars)
                        {
                            remainingDefinitionChars-=expr.Length+variable.Length;
                            if (characterScope != null && definitions.Count < 32768 && CharacterVariable.IsMatch(variable)
                                && (!fields.CharacterStore || fields.NamePrefix is null or "persistent" ||
                                 fields.NamePrefix=="config" && variable=="save_directory"))
                            {
                                var symbol = fields.CharacterStore ? (fields.NamePrefix ?? "character")+"."+variable : variable;
                                definitions.Add((symbol,expr,fields.Line,((Node)stack[^1]!).Offset,type.Name=="Default"));
                            }
                            if(expr.AsSpan().TrimStart().StartsWith("Character",StringComparison.Ordinal)
                                && CharacterVariable.IsMatch(variable))
                            {
                                remainingCharacterCalls--;
                                if(type.Name=="Define" && !fields.CharacterStore &&
                                    RenPySourceReader.TryReadCharacterExpression(expr,token,out var character))
                                    Add(character,"name",fields.Line);
                                else if(RenPySourceReader.TryReadCharacterExpression(expr,token,out var displayName,true)
                                    && (fields.NamePrefix is not { } prefix ||
                                        displayName == prefix+". "+variable && RenPySourceReader.IsDisplayNameException(prefix+"."+variable)))
                                    Add(displayName,"name",fields.Line,displayOnly:true);
                            }
                        }
                    }
                    if(type.Name=="Label")
                    {
                        if(labels.Count>=250000)throw Bad();
                        labels.Add((fields.Line,((Node)stack[^1]!).Offset));
                    }
                    if (translationLanguage!=null && type.Name=="Say" && stack[^1] is Node speech)
                    {
                        speech.Dialogue=fields.Say;
                        speech.DialogueLine=fields.Line;
                        break;
                    }
                    // In the base scan a Say is encountered before the Translate that
                    // owns it. Tag the original row in place once its parent is known.
                    // Never count a localized subtree as a second base-language story.
                    if (catalogLanguages && type.Name=="Translate" && fields.TranslationBody is { } bodyRows)
                    {
                        foreach(var statement in bodyRows)
                        {
                            if (++operations>4000000) throw Bad();
                            if (statement is not Node {DialogueIndex: >=0} child) continue;
                            int i=child.DialogueIndex;
                            result[i]=result[i] with {Language=fields.Language,TranslationId=fields.Id,Alternate=fields.Alternate};
                        }
                        break;
                    }
                    if (catalogLanguages && type.Name=="TranslateString" && fields.Language is { Length: >0 }
                        && fields.Old is {Length:>0 and <=8192})
                    {
                        int before=result.Count;
                        Add(fields.New,"ui",fields.Line);
                        if (result.Count>before)
                            result[^1]=result[^1] with {Language=fields.Language,Original=fields.Old};
                        break;
                    }
                    if (translationLanguage!=null && type.Name=="Translate" && fields.Language==translationLanguage
                        && fields.TranslationBody is { } statements)
                    {
                        foreach(var statement in statements)
                        {
                            if (++operations>4000000) throw Bad();
                            if(statement is not Node { Dialogue:{ } text } spoken) continue;
                            var beforeCount=result.Count;
                            Add(text,"dialogue",spoken.DialogueLine);
                            if(result.Count!=beforeCount) result[^1]=result[^1] with {TranslationId=fields.Id};
                        }
                        break;
                    }
                    if (translationLanguage != null && type.Name is "TranslateString" or "TranslateSay")
                    {
                        if (translationLanguage != fields.Language) break;
                        int before = result.Count;
                        if (type.Name == "TranslateString" && fields.Old is {Length:>0 and <=8192})
                            Add(fields.New,"ui",fields.Line);
                        if (type.Name == "TranslateSay") Add(fields.Say,"dialogue",fields.Line);
                        if (result.Count > before)
                            result[^1] = result[^1] with { Original=fields.Old, TranslationId=fields.Id };
                        break;
                    }
                    if(type.Name is "Say" or "TranslateSay")
                    {
                        int index=result.Count;
                        Add(fields.Say,"dialogue",fields.Line);
                        if (index<result.Count && stack[^1] is Node spokenNode)
                        {
                            spokenNode.FlowStart=index;
                            spokenNode.FlowCount=1;
                        }
                        if (catalogLanguages && index<result.Count)
                        {
                            ((Node)stack[^1]!).DialogueIndex=index;
                            if (type.Name=="TranslateSay")
                                result[index]=result[index] with {Language=fields.Language,TranslationId=fields.Id,Alternate=fields.Alternate};
                        }
                        if (includeCharacters && characterScope!=null && fields.Say!=null &&
                            fields.Speaker is { Length: >1 and <=512 } quoted && quoted.Contains('[') &&
                            quotedTemplates.Count<8192)
                            quotedTemplates.TryAdd(quoted,fields.Line);
                        if (fields.Say != null && fields.Speaker is { Length: > 1 and <= 512 } who &&
                            RenPySourceReader.CompiledSpeaker(who,fields.Line) is { } speaker &&
                            (sayLabels ??= new(StringComparer.Ordinal)).Add(speaker))
                            Add(speaker,"name",fields.Line,displayOnly:true);
                    }
                    if(type.Name=="Menu" && fields.Choices!=null)
                    {
                        if((operations+=fields.Choices.Count)>4000000)throw Bad();
                        int first=result.Count;
                        foreach(var choice in fields.Choices)
                            if (choice is TupleValue { First:string text } item)
                                Add(text,item.IsCaption ? "dialogue" : "menu",fields.Line);
                        var menuNode=(Node)stack[^1]!;
                        menuNode.FlowStart=first;
                        menuNode.FlowCount=result.Count-first;
                    }
                    break;
                case (byte)'.':
                    if(stack.Count!=1 || marks.Count!=0 || stream.Position!=stream.Length)throw Bad();
                    AssignChapters(result,labels,token);
                    if (characterScope != null)
                    {
                        foreach (var (quoted,line) in quotedTemplates)
                        {
                            token.ThrowIfCancellationRequested();
                            RenPySourceReader.CompiledSpeaker(quoted,line,characterScope,characterSource);
                        }
                        foreach (var block in pythonBlocks)
                        {
                            token.ThrowIfCancellationRequested();
                            RenPySourceReader.InspectCompiledDefaults(characterScope,block.Body,characterSource,block.Line,token);
                            characterScope.InspectPython(block.Body,characterSource,block.Line,token);
                        }
                        foreach (var definition in definitions)
                        {
                            token.ThrowIfCancellationRequested();
                            RenPySourceReader.InspectCompiledCharacter(characterScope,definition.Variable,
                                definition.Expression,characterSource,definition.Line>0
                                    ? $"line:{definition.Line}" : $"pickle@0x{definition.Offset:X}",token,definition.Advisory);
                        }
                    }
                    return result;
                default:throw Bad();
            }
        }
        throw Bad();
    }

    // BUILD for a Label may follow all of its nested dialogue. Resolve only
    // after STOP. Prefer script line numbers. If they are absent, the start
    // of each inert Label object is still a boundary in serialization order.
    private static void AssignChapters(List<Visible> rows,List<(int Line,int Offset)> labels,CancellationToken token)
    {
        if(labels.Count==0)return;
        var byLine=labels.Where(x=>x.Line>0).OrderBy(x=>x.Line).ToArray();
        var lines=byLine.Select(x=>x.Line).ToArray();
        var offsets=labels.Select(x=>x.Offset).Order().ToArray();
        for(int i=0;i<rows.Count;i++)
        {
            if((i&1023)==0)token.ThrowIfCancellationRequested();
            var row=rows[i];
            if(row.StoryChapter<0 || row.Kind is not ("dialogue" or "menu"))continue;
            bool numbered=row.Line>0 && lines.Length==offsets.Length;
            int index=Array.BinarySearch(numbered?lines:offsets,numbered?row.Line:row.Offset);
            if(index<0)index=~index-1;
            if(index>=0)rows[i]=row with {StoryChapter=numbered?byLine[index].Offset:offsets[index]};
        }
    }
}
