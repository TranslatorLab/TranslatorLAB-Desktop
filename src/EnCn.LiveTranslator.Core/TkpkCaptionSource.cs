using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;

namespace EnCn.LiveTranslator.App;

// A TKPK v2 project may keep its dialogue in separate read-only Windows
// string tables. Never load the executable, follow a process pointer, or
// inspect settings, saved games or the contents of the asset containers.
internal sealed class TkpkCaptionSource(string executable) : ICaptionSource
{
    public string Executable {get;}=executable;
    private static readonly UTF8Encoding Utf8=new(false,true);

    public UnityCaptionIndex Read(CancellationToken token)
    {
        var index=new UnityCaptionIndex();
        foreach(var text in VisibleLines(token))
        {
            token.ThrowIfCancellationRequested();
            index.Add(text);
        }
        return index;
    }

    public IReadOnlyCollection<string> VisibleLines(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file=new FileInfo(Executable);
        var root=file.Directory;
        if(root==null || !file.Exists || file.Length is <512 or >134217728 ||
            file.Attributes.HasFlag(FileAttributes.ReparsePoint) || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return Array.Empty<string>();
        var data=new DirectoryInfo(Path.Combine(root.FullName,"data"));
        if(!data.Exists || data.Attributes.HasFlag(FileAttributes.ReparsePoint))return Array.Empty<string>();
        Span<byte> header=stackalloc byte[16];
        foreach(var part in data.EnumerateFiles("*.assets").Take(32))
        {
            token.ThrowIfCancellationRequested();
            if(part.Attributes.HasFlag(FileAttributes.ReparsePoint) || part.Length<16)continue;
            using var stream=part.OpenRead();
            stream.ReadExactly(header);
            if(!header[..4].SequenceEqual("TKPK"u8) || BinaryPrimitives.ReadUInt32LittleEndian(header[4..])!=2 ||
                BinaryPrimitives.ReadUInt32LittleEndian(header[8..])==0 ||
                BinaryPrimitives.ReadUInt32LittleEndian(header[12..])!=0)continue;
            using var input=file.OpenRead();
            return ReadImage(input,token);
        }
        return Array.Empty<string>();
    }

    internal static IReadOnlyCollection<string> ReadImage(Stream input,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var image=new PEReader(input,PEStreamOptions.LeaveOpen);
            var headers=image.PEHeaders;
            if(headers.CoffHeader.Machine!=Machine.Amd64 || headers.PEHeader is not {Magic:PEMagic.PE32Plus} pe ||
                headers.CorHeader!=null || headers.SectionHeaders.Length>96)return Array.Empty<string>();
            var sections=headers.SectionHeaders.Where(s=>s.Name==".rdata").ToArray();
            if(sections.Length!=1)return Array.Empty<string>();
            var section=sections[0];
            const SectionCharacteristics mask=SectionCharacteristics.MemRead|SectionCharacteristics.MemWrite|
                SectionCharacteristics.MemExecute|SectionCharacteristics.ContainsCode|SectionCharacteristics.ContainsInitializedData;
            int length=Math.Min(section.VirtualSize,section.SizeOfRawData);
            if((section.SectionCharacteristics&mask)!=(SectionCharacteristics.MemRead|SectionCharacteristics.ContainsInitializedData)
                || section.VirtualAddress<0 || section.PointerToRawData<pe.SizeOfHeaders || section.PointerToRawData<0 ||
                length is <256 or >8388608 || (long)section.PointerToRawData+length>input.Length ||
                pe.ImageBase>ulong.MaxValue-(uint)section.VirtualAddress-(uint)length)return Array.Empty<string>();
            var bytes=new byte[length];
            input.Position=section.PointerToRawData;
            input.ReadExactly(bytes);
            return ReadTables(bytes,pe.ImageBase+(uint)section.VirtualAddress,token);
        }
        catch(Exception ex) when(ex is BadImageFormatException or EndOfStreamException or OverflowException)
        {return Array.Empty<string>();}
    }

    // Gate this family by its settings and language resource layout as well
    // as the asset header. A generic DLL or arbitrary PE string pool is not a script.
    internal static IReadOnlyCollection<string> ReadTables(byte[] bytes,ulong address,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var lines=new HashSet<string>(StringComparer.Ordinal);
        int options=bytes.AsSpan().IndexOf("\0Options\0"u8);
        if(options<0 || bytes.AsSpan().IndexOf("\0assets/lang/\0"u8)<0)return lines;
        int end=bytes.AsSpan(options,Math.Min(4096,bytes.Length-options)).IndexOf("\0Ambience\0"u8);
        if(end<0)return lines;
        var settings=bytes.AsSpan(options,end+10);
        if(settings.IndexOf("\0Auto dialogue\0"u8)<0 || settings.IndexOf("\0Game language.\0"u8)<0)return lines;
        var group=new List<string>();
        int last=-1,reads=0,prose=0;
        for(int at=0;at<=bytes.Length-8;at+=8)
        {
            if((at&4095)==0)token.ThrowIfCancellationRequested();
            ulong pointer=BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at));
            if(pointer<address || pointer-address>=(ulong)bytes.Length)continue;
            if(++reads>100000)return Array.Empty<string>();
            int offset=(int)(pointer-address);
            if(offset>0 && bytes[offset-1]!=0)continue;
            int n=bytes.AsSpan(offset,Math.Min(1025,bytes.Length-offset)).IndexOf((byte)0);
            if(n<2 || bytes[offset]<32 || bytes[offset]>126)continue;
            if(Decode(bytes.AsSpan(offset,n)) is not {} text)continue;
            if(last>=0 && at-last>64)Flush();
            last=at;
            if(group.Count>16384)return Array.Empty<string>();
            group.Add(text);
        }
        Flush();
        if(prose==0)return Array.Empty<string>();
        // The settings table is inline; never widen it to the surrounding
        // configuration keys, analytics names or user-entered settings.
        AddPanel(settings,lines);
        // Unreferenced labels are eligible only inside a recognized panel.
        // Each span has its own anchors and byte limit; never walk from one
        // panel into adjacent account, telemetry or filesystem constants.
        Panel("\0Close\0"u8,"\0Build a spell\0"u8,"\0NEW\0"u8,3584);
        Panel("\0Log (H)\0"u8,"\0Main Menu\0"u8,"\0Yes\0"u8,384);
        Panel("\0Save\0"u8,"\0Save\0"u8,"\0Continue\0"u8,32);
        return lines;

        void Panel(ReadOnlySpan<byte> first,ReadOnlySpan<byte> required,ReadOnlySpan<byte> final,int limit)
        {
            int begin=bytes.AsSpan().IndexOf(first);
            if(begin<0)return;
            var panel=bytes.AsSpan(begin,Math.Min(limit,bytes.Length-begin));
            int lastLabel=panel.IndexOf(final);
            if(lastLabel<=0)return;
            panel=panel[..(lastLabel+final.Length)];
            if(panel.IndexOf(required)>=0)AddPanel(panel,lines);
        }

        void Flush()
        {
            if(group.Count>=3 && group[0]=="Start" && group[1]=="Load" && group[2]=="Quit")
                lines.UnionWith(group.Take(3));
            if(group.Count>=16)
            {
                int sentences=group.Count(t=>t.Length>=12 && t.Contains(' ') && t.Any(char.IsLower) && Visible(t));
                bool dialogue=sentences*2>=group.Count;
                bool choices=group.Count>=32 && group.All(t=>t.Length<=48 && char.IsUpper(t[0]) && Visible(t));
                if(dialogue || choices)
                {
                    if(dialogue)prose++;
                    foreach(var t in group)
                        if(Visible(t))lines.Add(t);
                }
            }
            group.Clear();
        }
    }

    private static void AddPanel(ReadOnlySpan<byte> panel,HashSet<string> lines)
    {
        while(!panel.IsEmpty)
        {
            int stop=panel.IndexOf((byte)0);
            if(stop<0)break;
            if(Decode(panel[..stop]) is {} text && char.IsUpper(text[0]) && Visible(text))lines.Add(text);
            panel=panel[(stop+1)..];
        }
    }

    private static string? Decode(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length is <2 or >1024 || bytes.IndexOfAnyInRange((byte)0,(byte)8)>=0)return null;
        try
        {
            var value=Utf8.GetString(bytes);
            if(value.Any(c=>char.IsControl(c) && c is not ('\r' or '\n')))return null;
            var text=CaptionLookup.Normalize(value);
            return text.Length is >=2 and <=512?text:null;
        }
        catch(DecoderFallbackException){return null;}
    }

    private static bool Visible(string text) =>
        text.IndexOfAny(['<','>','{','}','[',']','\\','/','_','=','@','#','$','%','|','~','\u0060'])<0 &&
        text.Count(char.IsLetter)>=2 && !text.Contains("::",StringComparison.Ordinal) &&
        !text.Any(c=>char.IsDigit(c)) && (text.Contains(' ') || char.IsUpper(text[0])) &&
        GameTextCatalogScanner.IsPlayerVisibleCandidate(text);
}
