using System.Buffers.Binary;
using System.Text;

namespace EnCn.LiveTranslator.App;

// Data-only readers. Do not instantiate Godot objects or follow resource paths.
internal sealed partial class GodotCompiledCatalog
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    private readonly Dictionary<string,Dictionary<string,string>> locales=new(StringComparer.Ordinal);
    private readonly HashSet<(string Language,string Key)> ambiguous=new();
    private int bytesLeft=16*1024*1024,entriesLeft=250000,files,unsupported,omitted;
    internal string? TableName {get;private set;}
    internal static bool Supports(string name)=>name.EndsWith(".translation",StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".tres",StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".mo",StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".po",StringComparison.OrdinalIgnoreCase);

    private readonly Dictionary<string,Catalog?> textResources=new(StringComparer.Ordinal);
    internal bool TryOriginal(string path,out string locale,out IReadOnlyDictionary<string,string> messages)
    {
        if(textResources.GetValueOrDefault(path) is {} found)
        {
            locale=found.Locale.Replace('-','_');
            messages=found.Messages;
            return true;
        }
        locale="";
        messages=null!;
        return false;
    }

    internal void Read(Stream input,long size,CancellationToken token,string? resource=null)
    {
        token.ThrowIfCancellationRequested();
        string? path=resource!=null && resource.EndsWith(".tres",StringComparison.OrdinalIgnoreCase)?"res://"+resource:null;
        if(path!=null && !textResources.TryAdd(path,null)){textResources[path]=null;unsupported++;return;}
        if(++files>100 || size<8 || size>bytesLeft){unsupported++;return;}
        bytesLeft-=(int)size;
        var bytes=new byte[(int)size];
        input.ReadExactly(bytes);
        try
        {
            int skippedBefore=omitted;
            var parsed=TextHeader(bytes)?TextResource(bytes,token):
                bytes.AsSpan().StartsWith("RSRC"u8)?Resource(bytes,token):
                BinaryPrimitives.ReadUInt32LittleEndian(bytes)==0x950412de?Gettext(bytes,token):PortableObject(bytes,token);
            string? code=CreatorCsv.Normalize(parsed.Locale);
            if(code==null || parsed.Messages.Count==0){unsupported++;return;}
            if(path!=null && TextHeader(bytes) && omitted==skippedBefore &&
               parsed.Locale.Length is >=2 and <=32 && parsed.Locale.All(ch=>char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
                textResources[path]=parsed;
            if(!locales.TryGetValue(code,out var table))locales.Add(code,table=new(StringComparer.Ordinal));
            foreach(var (key,value) in parsed.Messages)
            {
                if(!table.TryAdd(key,value) && table[key]!=value)ambiguous.Add((code,key));
            }
        }
        catch(Exception ex) when(ex is InvalidDataException or EndOfStreamException or DecoderFallbackException)
        {
            unsupported++;
        }
    }

    internal void Append(Dictionary<string,byte[]> tables,string source,string target,StringBuilder report)
    {
        if(files==0)return;
        if(source=="auto")
        {
            var possible=locales.Keys.Where(k=>k!=target).ToArray();
            source=possible.Contains("en")?"en":possible.Length==1?possible[0]:"";
        }
        if(source!=target && locales.TryGetValue(source,out var rows))
        {
            locales.TryGetValue(target,out var existing);
            static string Quote(string value)=>"\""+value.Replace("\"","\"\"")+"\"";
            var result=new StringBuilder($"keys,{source.Replace('-','_')},{target.Replace('-','_')}\n");
            int accepted=0;
            foreach(var (key,value) in rows)
            {
                if(ambiguous.Contains((source,key)) || ambiguous.Contains((target,key)) || key.Length==0 || key.Trim()!=key ||
                   "=+-@".Contains(key[0]) || string.IsNullOrWhiteSpace(value) ||
                   "=+-@".Contains(value.TrimStart()[0])){omitted++;continue;}
                string translation=existing?.GetValueOrDefault(key)??"";
                if(!string.IsNullOrWhiteSpace(translation) && "=+-@".Contains(translation.TrimStart()[0]))
                {omitted++;continue;}
                result.Append(Quote(key)).Append(',').Append(Quote(value)).Append(',').Append(Quote(translation)).Append('\n');
                accepted++;
            }
            if(accepted>0 && tables.Count<100 && Utf8.GetByteCount(result.ToString())<=16*1024*1024)
            {
                TableName="godot-messages.csv";
                int suffix=1;
                while(tables.Keys.Contains(TableName,StringComparer.OrdinalIgnoreCase))TableName=$"godot-messages-{suffix++}.csv";
                tables.Add(TableName,Utf8.GetBytes(result.ToString()));
            }
            else omitted+=accepted;
        }
        report.AppendLine($"Godot compiled resources: {files}. Unsupported or unreadable: {unsupported}. Skipped messages: {omitted}.");
        if(TableName==null)report.AppendLine("No usable compiled source table. Choose the source language or provide the original CSV.");
        else report.AppendLine($"{TableName}: recovered keys. Review before importing. Use the PO for literal line breaks.");
    }

    private sealed class Catalog
    {
        internal string Locale="en";
        internal readonly Dictionary<string,string> Messages=new(StringComparer.Ordinal);
        internal void Add(string key,string value)
        {
            if(key.Length==0 || !Messages.TryAdd(key,value))throw new InvalidDataException();
        }
    }

    private Catalog Resource(byte[] bytes,CancellationToken token)
    {
        using var input=new MemoryStream(bytes,false);
        using var b=new BinaryReader(input);
        uint U()=>b.ReadUInt32();
        string Text()
        {
            int n=b.ReadInt32();
            if(n<1 || n>65537 || n>input.Length-input.Position)throw new InvalidDataException();
            var data=b.ReadBytes(n);
            if(data[^1]!=0 || data.AsSpan(0,n-1).Contains((byte)0))throw new InvalidDataException();
            return Utf8.GetString(data,0,n-1);
        }
        string Atom(uint type)=>type is 5 or 44?Text():throw new InvalidDataException();
        if(U()!=0x43525352 || U()!=0 || U()!=0 || U()!=4 || U() is <4 or >6 || U()!=6 ||
            Text()!="Translation" || b.ReadUInt64()!=0 || U()!=3)throw new InvalidDataException();
        input.Position+=52; // UID and reserved fields
        int n=b.ReadInt32();
        if(n is <1 or >64)throw new InvalidDataException();
        var names=new string[n];
        for(int i=0;i<n;i++)names[i]=Text();
        if(U()!=0 || U()!=1 || !Text().StartsWith("local://",StringComparison.Ordinal))throw new InvalidDataException();
        long offset=b.ReadInt64();
        if(offset!=input.Position || Text()!="Translation")throw new InvalidDataException();
        var result=new Catalog();
        var properties=new HashSet<string>(StringComparer.Ordinal);
        int count=b.ReadInt32();
        if(count<1 || count>n)throw new InvalidDataException();
        for(int i=0;i<count;i++)
        {
            uint index=U(),type=U();
            if(index>=n || !properties.Add(names[index]))throw new InvalidDataException();
            switch(names[index])
            {
                case "locale": result.Locale=Atom(type);break;
                case "resource_name": _=Atom(type);break;
                case "script" when type==1:break;
                case "messages" when type==26:
                    int size=b.ReadInt32();
                    if(size<0 || size>entriesLeft)throw new InvalidDataException();
                    entriesLeft-=size;
                    for(int row=0;row<size;row++)
                    {
                        token.ThrowIfCancellationRequested();
                        uint kind=U();
                        if(kind!=30){result.Add(Atom(kind),Atom(U()));continue;}
                        if(U()!=2)throw new InvalidDataException();
                        string context=Atom(U()),key=Atom(U());
                        if(U()!=30)throw new InvalidDataException();
                        uint forms=U();
                        if(forms is 0 or >64)throw new InvalidDataException();
                        string value=Atom(U());
                        for(int j=1;j<forms;j++)_=Atom(U());
                        if(context.Length!=0 || forms!=1){omitted++;continue;}
                        result.Add(key,value);
                    }
                    break;
                default:throw new InvalidDataException();
            }
        }
        if(U()!=0x43525352 || input.Position!=input.Length)throw new InvalidDataException();
        return result;
    }

    private static string Language(string header)
    {
        var languages=header.Split('\n').Where(s=>s.StartsWith("Language:",StringComparison.OrdinalIgnoreCase)).ToArray();
        if(languages.Length!=1 || languages[0].Length>48)throw new InvalidDataException();
        return languages[0][9..].Trim();
    }

    internal static IReadOnlyDictionary<string,string> PreviousPo(System.IO.Compression.ZipArchive zip,string target,CancellationToken token)
    {
        string file="TranslatorLAB/"+target.Replace('-','_')+".po";
        var entries=zip.Entries.Where(e=>e.FullName=="Godot/"+file || e.FullName=="Godot/Portable/"+file).Take(2).ToArray();
        if(entries.Length==1 && entries[0].Length is >0 and <=16777216)
        {
            try
            {
                using var stream=entries[0].Open();
                var bytes=new byte[(int)entries[0].Length];
                stream.ReadExactly(bytes);
                if(stream.ReadByte()==-1)
                {
                    var catalog=new GodotCompiledCatalog().PortableObject(bytes,token);
                    if(CreatorCsv.Normalize(catalog.Locale)==target)return catalog.Messages;
                }
            }
            catch(Exception e) when(e is InvalidDataException or EndOfStreamException or DecoderFallbackException){}
        }
        return new Dictionary<string,string>();
    }

    private Catalog PortableObject(byte[] bytes,CancellationToken token)
    {
        var catalog=new Catalog();
        using var source=new StringReader(Utf8.GetString(bytes).TrimStart('\uFEFF'));
        var id=new StringBuilder();
        var value=new StringBuilder();
        StringBuilder? part=null;
        bool header=false,skip=false,hasId=false,hasValue=false;

        void Flush()
        {
            if(hasId)
            {
                if(--entriesLeft<0)throw new InvalidDataException();
                if(!header)
                {
                    if(!hasValue || id.Length!=0)throw new InvalidDataException();
                    catalog.Locale=Language(value.ToString());
                    header=true;
                }
                else if(skip || !hasValue || value.Length==0)omitted++;
                else catalog.Add(id.ToString(),value.ToString());
            }
            part=null;
            id.Clear();
            value.Clear();
            hasId=hasValue=skip=false;
        }

        while(source.ReadLine() is {} raw)
        {
            token.ThrowIfCancellationRequested();
            var line=raw.Trim();
            if(line.Length==0){Flush();continue;}
            if(line.StartsWith('#'))
            {
                if(hasId)Flush();
                if(line.StartsWith("#,",StringComparison.Ordinal) && line.Contains("fuzzy",StringComparison.Ordinal))skip=true;
                continue;
            }
            if(line.StartsWith("msgctxt ",StringComparison.Ordinal))
            {
                if(hasId)Flush();
                skip=true;
                part=null;
                continue;
            }
            if(line.StartsWith("msgid ",StringComparison.Ordinal))
            {
                if(hasId)Flush();
                hasId=true;
                part=id;
                line=line[6..].TrimStart();
            }
            else if(line.StartsWith("msgstr ",StringComparison.Ordinal) && hasId && !hasValue)
            {
                hasValue=true;
                part=value;
                line=line[7..].TrimStart();
            }
            else if(hasId && (line.StartsWith("msgid_plural ",StringComparison.Ordinal) || line.StartsWith("msgstr[",StringComparison.Ordinal)))
            {
                skip=true;
                part=null;
                continue;
            }
            if(line.Length<2 || line[0]!='"' || line[^1]!='"')throw new InvalidDataException();
            if(part==null)
            {
                if(skip)continue;
                throw new InvalidDataException();
            }
            for(int i=1;i<line.Length-1;i++)
            {
                char ch=line[i];
                if(ch is '"' or '\0')throw new InvalidDataException();
                if(ch=='\\')
                {
                    if(++i>=line.Length-1)throw new InvalidDataException();
                    ch=line[i] switch{'n'=>'\n','t'=>'\t','r'=>'\r','"'=>'"','\\'=>'\\',_=>throw new InvalidDataException()};
                }
                if(part.Length>=65536)throw new InvalidDataException();
                part.Append(ch);
            }
        }
        Flush();
        if(!header)throw new InvalidDataException();
        return catalog;
    }

    private Catalog Gettext(byte[] bytes,CancellationToken token)
    {
        if(bytes.Length<28)throw new InvalidDataException();
        int Int(int index)=>BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(index,4));
        if(Int(0)!=unchecked((int)0x950412de) || Int(4)!=0)throw new InvalidDataException();
        int count=Int(8),ids=Int(12),values=Int(16),budget=bytes.Length;
        if(count<1 || count>entriesLeft || ids<28 || values<28 ||
           ids>bytes.Length-8*count || values>bytes.Length-8*count)throw new InvalidDataException();
        entriesLeft-=count;
        string Text(int at)
        {
            int length=Int(at),start=Int(at+4);
            if(length<0 || length>65536 || length>budget || start<28 ||
                start>=bytes.Length-length || bytes[start+length]!=0)throw new InvalidDataException();
            budget-=length;
            return Utf8.GetString(bytes,start,length);
        }
        if(Text(ids)!="")throw new InvalidDataException();
        var result=new Catalog{Locale=Language(Text(values))};
        for(int i=1;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            var key=Text(ids+i*8);
            var value=Text(values+i*8);
            if(key.AsSpan().IndexOfAny('\0','\x04')>=0 || value.Contains('\0')){omitted++;continue;}
            result.Add(key,value);
        }
        return result;
    }
}
