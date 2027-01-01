using System.Text;

namespace TranslatorLab.App;

// Godot 4 PCK v2/v3/v4: read the directory and plain localization CSVs and bounded project settings.
// Resource paths are data, never local paths or ZIP entry names.
internal static class GodotLocalizationPack
{
    private const uint Magic=0x43504447;
    internal static Dictionary<string,byte[]> Read(string file,CancellationToken token)=>Read(file,token,out _);

    internal static Dictionary<string,byte[]> Read(string file,CancellationToken token,out string[]? originals,GodotCompiledCatalog? compiled=null,
        string? csvResource=null, GodotSupplementalText? supplemental=null)
    {
        token.ThrowIfCancellationRequested();
        if(File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked pack.");
        using var input=File.OpenRead(file);
        try
        {
            var tables=Read(input,token,out originals,compiled:compiled,csvResource:csvResource,supplemental:supplemental);
            var dir=Path.GetDirectoryName(Path.GetFullPath(file))!;
            if(Path.Exists(Path.Combine(dir,"override.cfg")) || Path.Exists(Path.Combine(dir,"TranslatorLAB")))originals=null;
            return tables;
        }
        catch(Exception ex) when(ex is EndOfStreamException or OverflowException or DecoderFallbackException)
        { throw new InvalidDataException("Invalid Godot pack directory.",ex); }
    }

    // Live detection shares the bounded PCK directory parser, without reading CSV files.
    // A bridge-enabled copy can only run self-contained packs with override support.
    private sealed class LiveCheck
    {
        internal string? Version;
    }

    internal static string? LiveVersion(string file)
    {
        var check=new LiveCheck();
        using var stream=File.OpenRead(file);
        Read(stream,default,out var paths,check);
        return paths==null ? null : check.Version;
    }

    private static Dictionary<string,byte[]> Read(Stream input,CancellationToken token,out string[]? originals,LiveCheck? live=null,GodotCompiledCatalog? compiled=null,
        string? csvResource=null, GodotSupplementalText? supplemental=null)
    {
        using var reader=new BinaryReader(input,Encoding.UTF8,true);
        long end=input.Length;
        if(reader.ReadUInt32()!=Magic)
        {
            if(end<12)throw new InvalidDataException("No Godot pack.");
            input.Position=end-=12;
            long size=reader.ReadInt64();
            if(reader.ReadUInt32()!=Magic || size<100 || size>end)
                throw new InvalidDataException("No embedded Godot pack.");
            input.Position=end-size;
            if(reader.ReadUInt32()!=Magic)throw new InvalidDataException("Invalid pack header.");
        }
        long start=input.Position-4;
        uint version=reader.ReadUInt32();
        if(version is not (2 or 3 or 4) || reader.ReadUInt32()!=4)
            throw new InvalidDataException("Requires Godot 4 PCK v2, v3 or v4.");
        uint minor=reader.ReadUInt32(),patch=reader.ReadUInt32();
        if(version==4 && (minor!=7 || patch>999))
            throw new InvalidDataException("Requires Godot 4.7 for PCK v4.");
        if(live!=null && (version==4 || minor is >=4 and <=6) && patch<=999)
            live.Version=$"4.{minor}.{patch}";
        uint options=reader.ReadUInt32();
        if(options is not (0 or 2))throw new InvalidDataException("Requires a plain Godot pack.");
        // Godot 4.7 core/io/file_access_pack.cpp uses the same relative bases
        // for v3 and plain v4. Sparse bundles and encrypted directories are
        // excluded by the options check above. v2 has a leading directory.
        bool trailingDirectory=version is 3 or 4;
        long data=checked((trailingDirectory || options==2 ? start : 0)+reader.ReadInt64());
        long index=trailingDirectory ? checked(start+reader.ReadInt64()) : start+96;
        long directoryEnd=trailingDirectory ? end : data;
        long dataEnd=trailingDirectory ? index : end;
        if(data<start+(trailingDirectory?104:100) || data>dataEnd || index>directoryEnd-4 ||
           directoryEnd-index>64*1024*1024)
            throw new InvalidDataException("Invalid pack offsets.");
        input.Position=index;
        uint count=reader.ReadUInt32();
        if(count>250000)throw new InvalidDataException("Too many resources.");
        var tables=new Dictionary<string,byte[]>();
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var utf8=new UTF8Encoding(false,true);
        originals=null;
        bool collision=false,seenSettings=false;
        int budget=16*1024*1024, textProbes=0;
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            int length=reader.ReadInt32();
            if(length is <1 or >4096 || input.Position>directoryEnd-36-length)
                throw new InvalidDataException("Invalid pack record.");
            string name=utf8.GetString(reader.ReadBytes(length)).TrimEnd('\0');
            long relative=reader.ReadInt64();
            long size=reader.ReadInt64();
            input.Position+=16;
            uint flags=reader.ReadUInt32();
            string resource=name.StartsWith("res://",StringComparison.Ordinal)?name[6..]:name;
            // Do not admit encrypted, removal or delta entries in v4, even
            // when importing a localization table without the live bridge.
            if((live!=null || version==4) && (flags!=0 || relative<0 || size<0 || size>dataEnd-data || relative>dataEnd-data-size))
                throw new InvalidDataException("Unsupported or invalid Godot pack record.");
            if(live!=null && (resource.EndsWith(".gdextension",StringComparison.OrdinalIgnoreCase) ||
                resource.EndsWith(".cs",StringComparison.OrdinalIgnoreCase) ||
                resource.StartsWith(".godot/mono/",StringComparison.OrdinalIgnoreCase) ||
                resource.Equals(".godot/extension_list.cfg",StringComparison.OrdinalIgnoreCase) ||
                resource.Equals("live_translator_bridge.gd",StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Unsupported Godot runtime dependencies.");
            if(resource.Equals("override.cfg",StringComparison.OrdinalIgnoreCase) ||
               resource.StartsWith("TranslatorLAB/",StringComparison.OrdinalIgnoreCase))collision=true;
            if(resource=="project.binary")
            {
                if(seenSettings)collision=true;
                seenSettings=true;
                if(flags==0 && size is >=8 and <=4194304 && relative>=0 && relative<=dataEnd-data-size)
                {
                    long resume=input.Position;
                    input.Position=data+relative;
                    originals=CreatorGodot.OriginalPaths(reader.ReadBytes((int)size),live!=null);
                    input.Position=resume;
                }
            }
            if(supplemental!=null && GodotSupplementalText.Supports(resource) && flags==0 &&
                size>0 && size<=dataEnd-data && relative>=0 && relative<=dataEnd-data-size)
            {
                long resume=input.Position;
                input.Position=data+relative;
                supplemental.Read(input,size,token,resource);
                input.Position=resume;
            }
            if(compiled!=null && GodotCompiledCatalog.Supports(name) && flags==0 && size>0)
            {
                if(relative<0 || size>dataEnd-data || relative>dataEnd-data-size)
                    throw new InvalidDataException("Invalid Godot translation offsets.");
                long resume=input.Position;
                input.Position=data+relative;
                if(!name.EndsWith(".tres",StringComparison.OrdinalIgnoreCase) ||
                   (++textProbes<=4096 && GodotCompiledCatalog.IsTextTranslation(input,size)))
                    compiled.Read(input,size,token,resource);
                input.Position=resume;
            }
            if(live!=null || !name.EndsWith(".csv",StringComparison.OrdinalIgnoreCase))continue;
            // The live adapter must match the exact resource used by the game.
            // Editor imports retain their existing all-tables behavior.
            if(csvResource!=null && resource!=csvResource)continue;
            if(!names.Add(csvResource ?? name))throw new InvalidDataException("Ambiguous CSV resource.");
            if(flags!=0 || size==0)continue;
            if(tables.Count>=100 || size<0 || size>budget || relative<0 || relative>dataEnd-data-size)
                throw new InvalidDataException("Invalid or oversized CSV resource.");
            budget-=(int)size;
            long next=input.Position;
            input.Position=data+relative;
            byte[] bytes=new byte[(int)size];
            input.ReadExactly(bytes);
            input.Position=next;
            // Keep ordinary filenames for editor import. Reject unsafe archive names.
            string leaf=name[(name.LastIndexOf('/')+1)..];
            if(leaf.Length>160 || leaf.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
               leaf.StartsWith('.') || leaf.Trim()!=leaf ||
               System.Text.RegularExpressions.Regex.IsMatch(leaf,@"^(con|prn|nul|aux|com[0-9¹²³]|lpt[0-9¹²³]) *\.",System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant) ||
               tables.Keys.Contains(leaf,StringComparer.OrdinalIgnoreCase))
                leaf=$"table-{i:D6}.csv";
            if(tables.Keys.Contains(leaf,StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("Conflicting CSV filenames.");
            tables.Add(leaf,bytes);
        }
        if(collision)originals=null;
        if(live==null && compiled==null && csvResource==null && tables.Count==0)throw new InvalidDataException("No plain CSV found. Select a localization CSV from the editor.");
        return tables;
    }
}
