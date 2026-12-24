using System.Text;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// A bounded structural reader, not a Python deserializer. Class names are inert
// labels. No loading modules, resolving globals, calling constructors or REDUCE.
internal static class RenPyCompiledDialogue
{
    private sealed record Symbol(string Module,string Name);
    private sealed class Node(Symbol? type,int offset)
    {
        public string? Expression;
        public Symbol? Type { get; }=type;
        public int Offset { get; }=offset;
    }
    private sealed class Fields
    {
        public string? Variable;
        public Node? Code;
        public bool NonPlainDefinition;
        public Symbol? Display;
        public List<object?>? Positional,Keywords;
        public int Line,ScreenLine;
        public string? Say;
        public List<object?>? Choices;
    }
    private sealed record TupleValue(object? First, object? Second);
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly Regex CharacterVariable=CreatorRenPy.Pattern(CreatorRenPy.Id);
    private static readonly object PythonNone=new();

    internal readonly record struct Visible(string Text,string Kind,int Line,int Offset)
    {
        public int StoryChapter { get; init; }
    }

    internal static IReadOnlyList<string> Read(byte[] data,CancellationToken token) =>
        ReadVisible(data,token,includeMarkers:true).Select(row=>row.Text).ToArray();

    // A live scan already reads explicit markers from Unicode containers.
    // Return structured rows only after validating the entire graph.
    internal static IReadOnlyList<Visible> ReadVisible(byte[] data,CancellationToken token,bool includeMarkers=false,
        List<(string Name,string Body,int Line)>? chatDefinitions=null,bool includeCharacters=false)
    {
        var stack=new List<object?>();
        var marks=new Stack<int>();
        var memo=new Dictionary<int,object?>();
        var result=new List<Visible>();
        var labels=new List<(int Line,int Offset)>();
        using var stream=new MemoryStream(data,false);
        using var input=new BinaryReader(stream,Utf8);
        int operations=0, inspected=0;
        bool readDefinitions=includeCharacters || chatDefinitions!=null;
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
            var t=new TupleValue(count>0?stack[i]:null,count>1?stack[i+1]:null);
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
                    if(key=="displayable")fields.Display=stack[j+1] as Symbol;
                    if(key=="keyword")fields.Keywords=stack[j+1] as List<object?>;
                    if(key=="positional")fields.Positional=stack[j+1] as List<object?>;
                    if(key=="location" && stack[j+1] is TupleValue { First:string, Second:int screenLine })
                        fields.ScreenLine=Math.Max(0,screenLine);
                    if(key=="linenumber" && stack[j+1] is int line)fields.Line=Math.Max(0,line);
                    if(readDefinitions && key=="varname")fields.Variable=stack[j+1] as string;
                    if(readDefinitions && key=="code")fields.Code=stack[j+1] as Node;
                    // Older ASTs omit these fields. Accept only plain assignments
                    // to the default store when the metadata is present.
                    if(includeCharacters && (key=="store" && stack[j+1] is not "store"
                        || key=="operator" && stack[j+1] is not "="
                        || key=="index" && !ReferenceEquals(stack[j+1],PythonNone)))
                        fields.NonPlainDefinition=true;
                    if(key=="what")fields.Say=stack[j+1] as string;
                    if(key=="items")fields.Choices=stack[j+1] as List<object?>;
                }
            }
            if(!dict && stack[i-1] is List<object?> list)
                for(int j=i;j<stack.Count;j++)list.Add(stack[j]);
            stack.RemoveRange(i,stack.Count-i);
        }
        void Add(string? text,string kind,int line,bool screenButton=false)
        {
            if(text is not {Length:>0 and <=8192})return;
            if((inspected+=text.Length)>16*1024*1024 || result.Count>=250000)throw Bad();
            result.Add(new(text,kind,line,(int)stream.Position-1){StoryChapter=screenButton?-1:0});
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
                case 0x81:Pop();stack.Add(new Node(Pop() as Symbol,(int)stream.Position-1));break;
                case (byte)'R':
                    var tuple=Pop() as TupleValue;
                    var constructor=Pop() as Symbol;
                    // PyExpr serializes source as its first argument. Keep text only.
                    stack.Add(constructor is {Module:"renpy.ast" or "renpy.python" or "renpy.astsupport",Name:"PyExpr"} ? tuple?.First as string : null);
                    break;
                case (byte)'0':Pop();break;
                case (byte)']':case 0x8f:stack.Add(new List<object?>());break;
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
                        state is TupleValue { First:1, Second:string body })
                        code.Expression=body;
                    var fields=state as Fields ?? (state as TupleValue)?.Second as Fields;
                    if(stack[^1] is not Node { Type:{} type } || fields==null)break;
                    if(type is {Module:"renpy.sl2.slast",Name:"SLDisplayable"} &&
                        fields.Display is ({Module:"renpy.ui",Name:"_textbutton" or "_text" or "_label"} or
                            {Module:"renpy.text.text",Name:"Text"}) &&
                        fields.Positional is [string {Length:<=8192} expression,..])
                    {
                        // SL2 stores keyword arguments as (name, PyExpr) pairs.
                        // Native language names must stay readable across locales.
                        if(fields.Display.Name=="_textbutton" && fields.Keywords is { } keywords)
                        {
                            bool language=false;
                            foreach(var item in keywords)
                            {
                                if(++operations>4000000)throw Bad();
                                if(item is not TupleValue { First:"action", Second:string action })continue;
                                if(action.Length>16384 || !action.Contains("Language",StringComparison.Ordinal))continue;
                                if((inspected+=action.Length)>16*1024*1024)throw Bad();
                                using var reader=new StringReader("action "+action);
                                if(RenPySourceReader.HasLanguageAction(reader.ReadLine,token)){language=true;break;}
                            }
                            if(language)continue;
                        }
                        var literal=expression.Trim();
                        if(literal.StartsWith("_(",StringComparison.Ordinal) && literal.EndsWith(')'))literal=literal[2..^1];
                        if(GameTextCatalogScanner.TryReadWholeRenPyStringLiteral(literal,out var visible))
                            Add(visible,fields.Display.Name=="_textbutton"?"menu":"ui",fields.ScreenLine,
                                screenButton:fields.Display.Name=="_textbutton");
                    }
                    if(type.Module!="renpy.ast")break;
                    if(readDefinitions && type.Name=="Define" &&
                        fields is { Variable:string variable, Code.Expression:string expr })
                    {
                        if(chatDefinitions!=null)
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
                            if(expr.AsSpan().TrimStart().StartsWith("Character",StringComparison.Ordinal)
                                && CharacterVariable.IsMatch(variable))
                            {
                                remainingCharacterCalls--;
                                if(RenPySourceReader.TryReadCharacterExpression(expr,token,out var character))
                                    Add(character,"name",fields.Line);
                            }
                        }
                    }
                    if(type.Name=="Label")
                    {
                        if(labels.Count>=250000)throw Bad();
                        labels.Add((fields.Line,((Node)stack[^1]!).Offset));
                    }
                    if(type.Name is "Say" or "TranslateSay")Add(fields.Say,"dialogue",fields.Line);
                    if(type.Name=="Menu" && fields.Choices!=null)
                    {
                        if((operations+=fields.Choices.Count)>4000000)throw Bad();
                        foreach(var choice in fields.Choices)Add((choice as TupleValue)?.First as string,"menu",fields.Line);
                    }
                    break;
                case (byte)'.':
                    if(stack.Count!=1 || marks.Count!=0 || stream.Position!=stream.Length)throw Bad();
                    AssignChapters(result,labels,token);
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
