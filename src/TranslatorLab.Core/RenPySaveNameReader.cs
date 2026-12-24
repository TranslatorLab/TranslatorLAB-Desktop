using System.Buffers.Binary;
using System.Text;

namespace TranslatorLab.App;

// Recognize only a saved-game root and a Persistent NEWOBJ. This is a
// structural cursor, not a Python loader: globals have no runtime type,
// REDUCE results are opaque, and no callback or expression is evaluated.
internal static class RenPySaveNameReader
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false,true);
    private static readonly object Scalar = new(), None = new(), ListValue = new(), SetValue = new();
    private sealed class Symbol(bool persistent) { public readonly bool Persistent = persistent; }
    private sealed class Pair(object first,object second)
    {
        public readonly object First=first, Second=second;
    }
    private static readonly object OtherTuple = new();
    private sealed class Fields
    {
        public Dictionary<string,object>? Selected;
    }
    private sealed class Instance(Symbol? type)
    {
        public readonly Symbol? Type = type;
        public Fields? State;
        public bool Built;
    }

    internal static Dictionary<string,string> Read(byte[] data,IReadOnlySet<string> keys,
        bool persistent,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length is < 3 or > MaximumBytes || data[0]!=0x80 || data[1] is < 2 or > 5 ||
            keys.Count is 0 or > 8192) return [];
        try { return new Reader(data,persistent,token).Extract(keys); }
        catch (Exception e) when (e is InvalidDataException or DecoderFallbackException) { return []; }
    }

    private static bool Identifier(string value) =>
        value.Length is >0 and <=96 && !value.StartsWith("__",StringComparison.Ordinal) &&
        (char.IsAsciiLetter(value[0]) || value[0]=='_') && value.All(c=>char.IsAsciiLetterOrDigit(c) || c=='_');

    private sealed class Reader(byte[] data,bool persistent,CancellationToken token)
    {
        private readonly List<object> _stack=[];
        private readonly Stack<int> _marks=[];
        private readonly Dictionary<int,object> _memo=[];
        private readonly HashSet<string> _wanted=new(StringComparer.Ordinal);
        private int _position=2, _frameEnd, _retained, _objects;
        private int Limit => _frameEnd==0 ? data.Length : _frameEnd;
        private int Floor => _marks.TryPeek(out int start) ? start : 0;
        private static InvalidDataException Bad()=>new("Invalid Ren'Py save structure.");

        public Dictionary<string,string> Extract(IReadOnlySet<string> keys)
        {
            var paths=new List<(string Key,string Field,bool Name)>();
            foreach (string key in keys)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(key) || key.Length>128) continue;
                var attribute=key;
                bool name=false;
                if (persistent)
                {
                    if (!key.StartsWith("persistent.",StringComparison.Ordinal)) continue;
                    attribute=key[11..];
                    if (!Identifier(attribute)) continue;
                }
                else
                {
                    if (key.StartsWith("persistent.",StringComparison.Ordinal)) continue;
                    name=key.EndsWith(".name",StringComparison.Ordinal);
                    var owner=name ? key[..^5] : key;
                    if (!Identifier(owner) && !(name && owner.StartsWith("character.",StringComparison.Ordinal)
                        && Identifier(owner[10..]))) continue;
                    attribute="store."+owner;
                    if (name) _wanted.Add("name");
                }
                _wanted.Add(attribute);
                paths.Add((key,attribute,name));
            }
            if (paths.Count==0) return [];
            var root=Scan();
            var fields=persistent
                ? (root is Instance {Type.Persistent:true} profile ? profile.State : null)
                : (root as Pair)?.First as Fields;
            if (fields?.Selected is not { } selected) return [];
            var result=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var (key,field,name) in paths)
            {
                token.ThrowIfCancellationRequested();
                if (!selected.TryGetValue(field,out var value)) continue;
                if (name)
                {
                    if (value is not Instance { Type:not null, State.Selected: { } attributes } ||
                        !attributes.TryGetValue("name",out value)) continue;
                }
                if (value is string text && text.Length is >0 and <=96 && !string.IsNullOrWhiteSpace(text)
                    && !text.Any(char.IsControl) && text.AsSpan().IndexOfAny("[]{}%\\")<0)
                    result[key]=text;
            }
            return result;
        }

        private ReadOnlySpan<byte> Take(long size)
        {
            if (size<0 || size>Limit-_position) throw Bad();
            var bytes=data.AsSpan(_position,(int)size);
            _position+=(int)size;
            return bytes;
        }
        private int Byte()=>Take(1)[0];
        private int Int32()=>BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private long Int64()=>BinaryPrimitives.ReadInt64LittleEndian(Take(8));

        private object Text(long size)
        {
            var bytes=Take(size);
            // Long dialogue and log bodies are never retained or decoded.
            if (bytes.Length>512) return Scalar;
            return Utf8.GetString(bytes);
        }

        private string GlobalPart()
        {
            int size=data.AsSpan(_position,Math.Min(513,Limit-_position)).IndexOf((byte)'\n');
            if (size<=0) throw Bad();
            string part=Utf8.GetString(Take(size));
            _position++;
            return part;
        }

        private object Top()=>_stack.Count>Floor ? _stack[^1] : throw Bad();
        private object Pop()
        {
            var item=Top();
            _stack.RemoveAt(_stack.Count-1);
            return item;
        }
        private void Trim(int start)
        {
            if (start<Floor || start>_stack.Count) throw Bad();
            _stack.RemoveRange(start,_stack.Count-start);
        }
        private int Mark()=>_marks.TryPop(out int marker) ? marker : throw Bad();
        private void Memo(int index)
        {
            if ((uint)index>=1_000_000 || !_memo.TryAdd(index,Top())) throw Bad();
        }
        private object Get(int index)=>_memo.TryGetValue(index,out var value) ? value : throw Bad();
        private static bool Tuple(object value)=>value is Pair || ReferenceEquals(value,OtherTuple);

        private void Pack(int start)
        {
            if (start<Floor) throw Bad();
            object tuple=_stack.Count-start==2 ? new Pair(_stack[start],_stack[start+1]) : OtherTuple;
            Trim(start);
            _stack.Add(tuple);
        }

        // A selected key can occur in many nested dictionaries. Retain the
        // entry on its owner only. Nothing is published until STOP establishes
        // the root identity, including all memo aliases and late BUILD state.
        private void Merge(int start,char kind,bool create=false)
        {
            if (start<Floor+(create?0:1) || start>_stack.Count) throw Bad();
            object owner=create ? (kind=='d' ? new Fields() : ListValue) : _stack[start-1];
            if (kind=='d')
            {
                if ((_stack.Count-start)%2!=0 || owner is not (Fields or Instance)) throw Bad();
                if (owner is Fields map)
                    for (int i=start;i<_stack.Count;i+=2)
                    {
                        if (((i-start)&1023)==0) token.ThrowIfCancellationRequested();
                        if (_stack[i] is not string key || !_wanted.Contains(key)) continue;
                        if (++_retained>65536) throw Bad();
                        (map.Selected ??= new(StringComparer.Ordinal))[key]=_stack[i+1];
                    }
            }
            else if (owner is not Instance && !ReferenceEquals(owner,kind=='s' ? SetValue : ListValue)) throw Bad();
            Trim(start);
            if (create) _stack.Add(owner);
        }

        private object Scan()
        {
            for (int ops=0;ops<4_000_000;ops++)
            {
                if ((ops&1023)==0) token.ThrowIfCancellationRequested();
                if (_stack.Count>131072 || _marks.Count>1024 || _objects>524288) throw Bad();
                if (_position==_frameEnd) _frameEnd=0;
                switch (Byte())
                {
                    case 0x95:
                        if (data[1]<4 || _frameEnd!=0) throw Bad();
                        long length=Int64();
                        if (length<=0 || length>data.Length-_position) throw Bad();
                        _frameEnd=_position+(int)length;
                        break;
                    case '(': _marks.Push(_stack.Count); break;
                    case '0':
                        if (_marks.Count>0 && _stack.Count==Floor) Mark(); else Pop();
                        break;
                    case '1': Trim(Mark()); break;
                    case '2': _stack.Add(Top()); break;
                    case 'N': _stack.Add(None); break;
                    case 0x88: case 0x89: _stack.Add(Scalar); break;
                    case 'K': Take(1); _stack.Add(Scalar); break;
                    case 'M': Take(2); _stack.Add(Scalar); break;
                    case 'J': Take(4); _stack.Add(Scalar); break;
                    case 'G': Take(8); _stack.Add(Scalar); break;
                    case 'C': case 0x8a: Take(Byte()); _stack.Add(Scalar); break;
                    case 'B': case 0x8b: Take(Int32()); _stack.Add(Scalar); break;
                    case 0x8e: case 0x96: Take(Int64()); _stack.Add(Scalar); break;
                    case 'U': case 0x8c: _stack.Add(Text(Byte())); break;
                    case 'T': case 'X': _stack.Add(Text(Int32())); break;
                    case 0x8d: _stack.Add(Text(Int64())); break;
                    case 'q': Memo(Byte()); break;
                    case 'r': Memo(Int32()); break;
                    case 0x94: Memo(_memo.Count); break;
                    case 'h': _stack.Add(Get(Byte())); break;
                    case 'j': _stack.Add(Get(Int32())); break;
                    case 'c':
                        var module=GlobalPart();
                        var type=GlobalPart();
                        _stack.Add(new Symbol(module=="renpy.persistent" && type=="Persistent"));
                        break;
                    case 0x93:
                        if (Pop() is not string className || Pop() is not string moduleName) throw Bad();
                        _stack.Add(new Symbol(moduleName=="renpy.persistent" && className=="Persistent"));
                        break;
                    case 0x81: case 0x92:
                        if (data[_position-1]==0x92 && Pop() is not Fields) throw Bad();
                        if (!Tuple(Pop()) || Pop() is not Symbol symbol) throw Bad();
                        _objects++;
                        _stack.Add(new Instance(symbol));
                        break;
                    case 'R':
                        if (!Tuple(Pop()) || Pop() is not (Symbol or Instance)) throw Bad();
                        _objects++;
                        _stack.Add(new Instance(null));
                        break;
                    case 'b':
                        var state=Pop();
                        if (Top() is not Instance instance || instance.Built) throw Bad();
                        instance.Built=true;
                        instance.State=state as Fields ?? (state is Pair {First:var first,Second:Fields slots}
                            && ReferenceEquals(first,None) ? slots : null);
                        break;
                    case ']': _stack.Add(ListValue); break;
                    case 0x8f: _stack.Add(SetValue); break;
                    case '}': _objects++; _stack.Add(new Fields()); break;
                    case ')': _stack.Add(OtherTuple); break;
                    case 'a': Merge(_stack.Count-1,'l'); break;
                    case 'e': Merge(Mark(),'l'); break;
                    case 0x90: Merge(Mark(),'s'); break;
                    case 'l': Merge(Mark(),'l',create:true); break;
                    case 's': Merge(_stack.Count-2,'d'); break;
                    case 'u': Merge(Mark(),'d'); break;
                    case 'd': _objects++; Merge(Mark(),'d',create:true); break;
                    case 't': Pack(Mark()); break;
                    case 0x85: Pack(_stack.Count-1); break;
                    case 0x86: Pack(_stack.Count-2); break;
                    case 0x87: Pack(_stack.Count-3); break;
                    case 0x91: Trim(Mark()); _stack.Add(Scalar); break;
                    case '.':
                        if (_position!=data.Length || _marks.Count!=0 || _stack.Count!=1) throw Bad();
                        return _stack[0];
                    default: throw Bad();
                }
            }
            throw Bad();
        }
    }
}
