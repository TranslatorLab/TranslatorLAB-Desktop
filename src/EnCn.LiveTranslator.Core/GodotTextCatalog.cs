using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

internal sealed partial class GodotCompiledCatalog
{
    // Most .tres files are unrelated project resources. Probe a fixed prefix
    // before charging the translation catalog's file and byte budgets.
    private static bool TextHeader(ReadOnlySpan<byte> bytes)
    {
        if(bytes.StartsWith(Encoding.UTF8.Preamble))bytes=bytes[3..];
        return bytes.StartsWith("[gd_resource type=\"Translation\""u8);
    }

    internal static bool IsTextTranslation(Stream input,long size)
    {
        Span<byte> prefix=stackalloc byte[40];
        int count=(int)Math.Min(size,prefix.Length);
        long start=input.Position;
        input.ReadExactly(prefix[..count]);
        input.Position=start;
        return TextHeader(prefix[..count]);
    }

    private static readonly Regex TranslationHeader=new(
        """\A\[gd_resource type="Translation"(?: load_steps=1)? format=3(?: uid="uid://[a-z0-9]+")?\]\z""",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);

    // A deliberately small data grammar, never a general Variant parser.
    private Catalog TextResource(byte[] data,CancellationToken token)
    {
        string text=Utf8.GetString(data);
        int pos=text[0]=='\uFEFF'?1:0;
        int end=text.IndexOf(']',pos,Math.Min(text.Length-pos,240));
        if(end<0 || !TranslationHeader.IsMatch(text[pos..(end+1)]))throw new InvalidDataException();
        pos=end+1;

        void Space()
        {
            while(pos<text.Length && text[pos] is ' ' or '\t' or '\r' or '\n')pos++;
        }
        bool Eat(char ch)
        {
            Space();
            if(pos>=text.Length || text[pos]!=ch)return false;
            pos++;
            return true;
        }
        void Need(char ch){if(!Eat(ch))throw new InvalidDataException();}
        string Word()
        {
            Space();
            int start=pos;
            while(pos<text.Length && (char.IsAsciiLetter(text[pos]) || text[pos]=='_'))pos++;
            if(pos-start is 0 or >40)throw new InvalidDataException();
            return text[start..pos];
        }
        string Atom()
        {
            Eat('&');
            Need('"');
            var output=new StringBuilder();
            while(pos<text.Length)
            {
                char ch=text[pos++];
                if(ch=='"')return output.ToString();
                if(output.Length>=65536 || ch=='\0')throw new InvalidDataException();
                if(ch=='\\')
                {
                    if(pos==text.Length)throw new InvalidDataException();
                    ch=text[pos++] switch
                    {
                        'n'=>'\n','t'=>'\t','r'=>'\r','"'=>'"','\\'=>'\\',
                        _=>throw new InvalidDataException()
                    };
                }
                output.Append(ch);
            }
            throw new InvalidDataException();
        }

        Need('[');
        if(Word()!="resource")throw new InvalidDataException();
        Need(']');
        var result=new Catalog();
        var properties=new HashSet<string>(StringComparer.Ordinal);
        while(true)
        {
            token.ThrowIfCancellationRequested();
            Space();
            if(pos==text.Length)break;
            var name=Word();
            if(!properties.Add(name))throw new InvalidDataException();
            Need('=');
            if(name=="locale"){result.Locale=Atom();continue;}
            if(name=="resource_name"){_=Atom();continue;}
            if(name!="messages")throw new InvalidDataException();
            Need('{');
            while(!Eat('}'))
            {
                token.ThrowIfCancellationRequested();
                if(--entriesLeft<0)throw new InvalidDataException();
                // Godot 4.6 serializes [context, key]: [form, ...].
                bool array=Eat('[');
                string context="";
                if(array){context=Atom();Need(',');}
                string key=Atom();
                if(array)Need(']');
                Need(':');
                if(array)Need('[');
                string value=Atom();
                int forms=1;
                if(array)
                {
                    while(Eat(','))
                    {
                        if(++forms>64)throw new InvalidDataException();
                        _=Atom();
                    }
                    Need(']');
                }
                if(context.Length!=0 || forms!=1)omitted++;
                else result.Add(key,value);
                if(Eat('}'))break;
                Need(',');
            }
        }
        if(!properties.Contains("messages"))throw new InvalidDataException();
        return result;
    }
}
