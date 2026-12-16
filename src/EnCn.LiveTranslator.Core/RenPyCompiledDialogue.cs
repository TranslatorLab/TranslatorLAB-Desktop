using System.Text;

namespace EnCn.LiveTranslator.App;

// A bounded structural reader, not a Python deserializer. Class names are inert
// labels. No loading modules, resolving globals, calling constructors or REDUCE.
internal static class RenPyCompiledDialogue
{
    private sealed record Symbol(string Module,string Name);
    private sealed class Node(Symbol? type) { public Symbol? Type { get; }=type; }
    private sealed class Fields
    {
        public string? Say;
        public List<object?>? Choices;
    }
    private sealed record TupleValue(object? First, object? Second);
    private static readonly UTF8Encoding Utf8=new(false,true);

    internal static IReadOnlyList<string> Read(byte[] data,CancellationToken token)
    {
        var stack=new List<object?>();
        var marks=new Stack<int>();
        var memo=new Dictionary<int,object?>();
        var result=new List<string>();
        using var stream=new MemoryStream(data,false);
        using var input=new BinaryReader(stream,Utf8);
        int operations=0, inspected=0;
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
        string Text(long length)
        {
            if(length<0 || length>8*1024*1024 || length>stream.Length-stream.Position)throw Bad();
            var s=Utf8.GetString(data,(int)stream.Position,(int)length);
            Skip(length);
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
                    if(key=="what")fields.Say=stack[j+1] as string;
                    if(key=="items")fields.Choices=stack[j+1] as List<object?>;
                }
            }
            if(!dict && stack[i-1] is List<object?> list)
                for(int j=i;j<stack.Count;j++)list.Add(stack[j]);
            stack.RemoveRange(i,stack.Count-i);
        }
        void Add(string? text)
        {
            if(text is not {Length:>0 and <=8192})return;
            if((inspected+=text.Length)>16*1024*1024 || result.Count>=250000)throw Bad();
            result.Add(text);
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
                case (byte)'N':case 0x88:case 0x89:case (byte)')':stack.Add(null);break;
                case (byte)'K':Skip(1);stack.Add(null);break;
                case (byte)'M':Skip(2);stack.Add(null);break;
                case (byte)'J':Skip(4);stack.Add(null);break;
                case (byte)'G':Skip(8);stack.Add(null);break;
                case (byte)'C':case 0x8a:Skip(input.ReadByte());stack.Add(null);break;
                case (byte)'B':case 0x8b:Skip(input.ReadInt32());stack.Add(null);break;
                case 0x8e:case 0x96:Skip(input.ReadInt64());stack.Add(null);break;
                case (byte)'U':case 0x8c:stack.Add(Text(input.ReadByte()));break;
                case (byte)'X':case (byte)'T':stack.Add(Text(input.ReadInt32()));break;
                case 0x8d:stack.Add(Text(input.ReadInt64()));break;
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
                case 0x81:Pop();stack.Add(new Node(Pop() as Symbol));break;
                case (byte)'R':Pop();Pop();stack.Add(null);break;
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
                    var fields=state as Fields ?? (state as TupleValue)?.Second as Fields;
                    if(stack[^1] is not Node { Type:{Module:"renpy.ast"} type } || fields==null)break;
                    if(type.Name is "Say" or "TranslateSay")Add(fields.Say);
                    if(type.Name=="Menu" && fields.Choices!=null)
                    {
                        if((operations+=fields.Choices.Count)>4000000)throw Bad();
                        foreach(var choice in fields.Choices)Add((choice as TupleValue)?.First as string);
                    }
                    break;
                case (byte)'.':
                    if(stack.Count!=1 || marks.Count!=0 || stream.Position!=stream.Length)throw Bad();
                    return result;
                default:throw Bad();
            }
        }
        throw Bad();
    }
}
