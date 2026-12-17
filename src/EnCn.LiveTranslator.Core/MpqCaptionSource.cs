using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

// Only classic MPQ v0 tables and plain, uncompressed resources with known
// schemas. Never enumerate arbitrary strings, load scripts or write game data.
internal sealed class MpqCaptionSource(string executable) : ICaptionSource
{
    public string Executable { get; }=executable;
    private sealed record Table(string Name,int Width,params int[] Columns);
    private static readonly Table[] Tables=[
        new("GameTips",10,1),new("QuestInfo",10,1),new("QuestSort",10,1),
        new("AreaTable",25,11),new("Faction",37,19,28),new("SkillLine",22,3,12),
        new("Spell",173,120,138,147)
    ];
    private const string GlobalStrings=@"Interface\FrameXML\GlobalStrings.lua";
    private static readonly UTF8Encoding Utf8=new(false,true);
    // Color spans render only their contents. Keep all other pipe codes
    // out of the caption table, including links and texture references.
    private static readonly Regex ColorSpan=new(@"\|c[0-9a-fA-F]{8}([^|\r\n]+)\|r",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    private static readonly Regex Assignment=new(
        """^([A-Z][A-Z0-9_]*)[ \t]*=[ \t]*"([^"\\]+)"[ \t]*;?[ \t]*(?:--.*)?$""",
        RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);

    public UnityCaptionIndex Read(CancellationToken token)
    {
        var index=new UnityCaptionIndex();
        foreach(var line in VisibleLines(token))
        {
            token.ThrowIfCancellationRequested();
            index.Add(line);
        }
        return index;
    }

    public IReadOnlyCollection<string> VisibleLines(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var lines=new HashSet<string>(StringComparer.Ordinal);
        var root=new DirectoryInfo(Path.GetDirectoryName(Executable)!);
        var data=new DirectoryInfo(Path.Combine(root.FullName,"data"));
        if(!data.Exists || !File.Exists(Executable) || (root.Attributes&FileAttributes.ReparsePoint)!=0 ||
            (data.Attributes&FileAttributes.ReparsePoint)!=0)return lines;
        long budget=64L<<20;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files=data.EnumerateFiles("*.mpq").Where(x=>!x.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .Take(32).OrderByDescending(x=>Path.GetFileNameWithoutExtension(x.Name),StringComparer.OrdinalIgnoreCase);
        foreach(var file in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var stream=file.OpenRead();
                Scan(stream,lines,seen,ref budget,token);
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException)
            { /* A damaged patch must not disable the OCR fallback. */ }
        }
        return lines;
    }

    internal static void Scan(Stream stream,HashSet<string> lines,HashSet<string> seen,ref long budget,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var reader=new BinaryReader(stream,Utf8,true);
        if(stream.Length<32 || reader.ReadUInt32()!=0x1a51504d || reader.ReadUInt32()!=32)return;
        uint size=reader.ReadUInt32();
        if(size>stream.Length || size<32 || reader.ReadUInt16()!=0)return;
        reader.ReadUInt16();
        uint hash=reader.ReadUInt32(),block=reader.ReadUInt32(),nh=reader.ReadUInt32(),nb=reader.ReadUInt32();
        if(nh is 0 or >131072 || (nh&(nh-1))!=0 || nb is 0 or >131072 ||
            hash<32 || block<32 || hash+16L*nh>size || block+16L*nb>size ||
            (hash<block+16L*nb && block<hash+16L*nh))return;
        var hashes=DirectoryTable(reader,hash,nh,"(hash table)",token);
        var blocks=DirectoryTable(reader,block,nb,"(block table)",token);
        foreach(var table in Tables.Prepend(new Table("",0)))
        {
            token.ThrowIfCancellationRequested();
            string name=table.Width==0?GlobalStrings:@"DBFilesClient\"+table.Name+".dbc";
            if(seen.Contains(name))continue;
            uint address=Hash(name,0),a=Hash(name,1),b=Hash(name,2);
            for(uint j=0;j<nh;j++)
            {
                int i=(int)((address+j)&(nh-1))*4;
                if(hashes[i+3]==uint.MaxValue)break;
                if(hashes[i]!=a || hashes[i+1]!=b || hashes[i+2]!=0 || hashes[i+3]>=nb)continue;
                seen.Add(name);
                int p=(int)hashes[i+3]*4;
                uint offset=blocks[p],bytes=blocks[p+1];
                if(blocks[p+3]!=0x80000000 || bytes!=blocks[p+2] || bytes is 0 or >20971520 ||
                    bytes>budget || offset<32 || offset+(long)bytes>size ||
                    (offset<hash+16L*nh && offset+(long)bytes>hash) ||
                    (offset<block+16L*nb && offset+(long)bytes>block))break;
                budget-=bytes;
                stream.Position=offset;
                var buffer=new byte[bytes];
                stream.ReadExactly(buffer);
                try
                {
                    if(table.Width==0)ReadLabels(buffer,lines,token);
                    else ReadDatabase(buffer,table,lines,token);
                }
                catch(DecoderFallbackException){ }
                break;
            }
        }
    }

    private static void ReadLabels(byte[] data,HashSet<string> lines,CancellationToken token)
    {
        if(data.Length>2097152)return;
        var text=Utf8.GetString(data);
        // Do not mistake examples inside Lua long strings or comments for assignments.
        if(Regex.IsMatch(text,@"\[=*\[",RegexOptions.NonBacktracking))return;
        using var reader=new StringReader(text);
        while(reader.ReadLine() is {} line)
        {
            token.ThrowIfCancellationRequested();
            if(line.Length>2048 || Assignment.Match(line) is not {Success:true} m)continue;
            var key=m.Groups[1].Value;
            if(key.StartsWith("SLASH_",StringComparison.Ordinal) || key.StartsWith("KEY_",StringComparison.Ordinal))continue;
            Add(m.Groups[2].Value,lines);
        }
    }

    private static void ReadDatabase(byte[] data,Table schema,HashSet<string> lines,CancellationToken token)
    {
        if(data.Length<21 || !data.AsSpan(0,4).SequenceEqual("WDBC"u8))return;
        int Int(int at)=>BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
        int count=Int(4),stride=Int(12),strings=Int(16);
        if(count is <=0 or >100000 || Int(8)!=schema.Width || stride!=4*schema.Width || strings<=0 ||
            20L+(long)count*stride+strings!=data.Length || data[^strings]!=0 || data[^1]!=0)return;
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            foreach(int column in schema.Columns)
            {
                int offset=Int(20+i*stride+4*column);
                if(offset<=0 || offset>=strings)continue;
                int start=data.Length-strings+offset;
                if(data[start-1]!=0)continue;
                int length=data.AsSpan(start,Math.Min(strings-offset,2049)).IndexOf((byte)0);
                if(length is <2 or >2048)continue;
                var text=Utf8.GetString(data,start,length);
                if(text.Contains('|'))text=ColorSpan.Replace(text,"$1");
                if(text.Contains('\r') || text.Contains('\n'))text=CaptionLookup.Normalize(text);
                Add(text,lines);
            }
        }
    }

    private static void Add(string text,HashSet<string> lines)
    {
        if(text.Length is <2 or >512 || lines.Count>=50000 ||
            text.IndexOfAny(['<','>','{','}','[',']','\\','/','_','=','@','#','$','%','|','~'])>=0 ||
            text.Any(char.IsControl) || text.Count(char.IsLetter)<2 ||
            !GameTextCatalogScanner.IsPlayerVisibleCandidate(text))return;
        lines.Add(CaptionLookup.Normalize(text));
    }

    // MPQ v0 directory word encoding. No file payload keys or payload decryption.
    private static readonly uint[] Words=BuildWords();
    private static uint[] BuildWords()
    {
        var words=new uint[1280];
        uint seed=0x100001;
        for(int i=0;i<256;i++)
            for(int j=i;j<1280;j+=256)
            {
                seed=(seed*125+3)%0x2aaaab;
                uint high=seed<<16;
                seed=(seed*125+3)%0x2aaaab;
                words[j]=high|(seed&65535);
            }
        return words;
    }
    private static uint Hash(string name,int kind)
    {
        uint a=0x7fed7fed,b=0xeeeeeeee;
        foreach(char c in name.ToUpperInvariant())
        {
            a=Words[256*kind+c]^unchecked(a+b);
            b=unchecked(c+a+33*b+3);
        }
        return a;
    }
    private static uint[] DirectoryTable(BinaryReader reader,uint offset,uint count,string label,CancellationToken token)
    {
        reader.BaseStream.Position=offset;
        var entries=new uint[4*count];
        uint key=Hash(label,3),seed=0xeeeeeeee;
        for(int i=0;i<entries.Length;i++)
        {
            if((i&4095)==0)token.ThrowIfCancellationRequested();
            seed=unchecked(seed+Words[1024+(key&255)]);
            uint word=entries[i]=reader.ReadUInt32()^unchecked(key+seed);
            key=unchecked(((~key<<21)+0x11111111)|(key>>11));
            seed=unchecked(word+33*seed+3);
        }
        return entries;
    }
}
