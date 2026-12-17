using System.Text;

namespace EnCn.LiveTranslator.App;

internal interface ICaptionSource
{
    string Executable {get;}
    IReadOnlyCollection<string> VisibleLines(CancellationToken token);
    UnityCaptionIndex Read(CancellationToken token);
}

// Only offered after native game detection fails. Container signatures identify
// an available caption route, never an executable format or permission to launch.
internal sealed record CaptionRoute(string Executable,string Label,UnityCaptionSource? Unity)
{
    internal ICaptionSource? Source=>Label switch
    {
        "MPQ"=>new MpqCaptionSource(Executable),
        "TKPK"=>new TkpkCaptionSource(Executable),
        _=>Unity
    };
    internal static CaptionRoute? Find(string? path)
    {
        if(UnityCaptionSource.Find(path) is {} unity)return new(unity.Executable,"Unity IL2CPP",unity);
        if(string.IsNullOrWhiteSpace(path))return null;
        try
        {
            var exe=Path.GetFullPath(path.Trim());
            if(!exe.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) || !File.Exists(exe))return null;
            var folder=new DirectoryInfo(Path.Combine(Path.GetDirectoryName(exe)!,"data"));
            if(!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))return null;
            Span<byte> header=stackalloc byte[4];
            foreach(var file in folder.EnumerateFiles().Where(f=>
                f.Extension.Equals(".mpq",StringComparison.OrdinalIgnoreCase) ||
                f.Extension.Equals(".assets",StringComparison.OrdinalIgnoreCase)).Take(32))
            {
                if(file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length<4)continue;
                using var stream=file.OpenRead();
                stream.ReadExactly(header);
                if(header.SequenceEqual("MPQ\u001a"u8))return new(exe,"MPQ",null);
                if(header.SequenceEqual("TKPK"u8))return new(exe,"TKPK",null);
            }
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){}
        return null;
    }
}

// This type cannot be passed to a launcher or a plugin installer.
internal sealed class UnityCaptionSource : ICaptionSource
{
    private readonly string root,data;
    public string Executable {get;}
    private UnityCaptionSource(string exe,string root,string data) =>
        (Executable,this.root,this.data)=(exe,root,data);

    internal static UnityCaptionSource? Find(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        try
        {
            string exe=Path.GetFullPath(path.Trim());
            if(!exe.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) || !File.Exists(exe))return null;
            string parent=Path.GetDirectoryName(exe)!;
            string data=Path.Combine(parent,Path.GetFileNameWithoutExtension(exe)+"_Data");
            if(!Directory.Exists(data) || !File.Exists(Path.Combine(parent,"UnityPlayer.dll")) ||
                !File.Exists(Path.Combine(parent,"GameAssembly.dll")) && !Directory.Exists(Path.Combine(data,"il2cpp_data")))return null;
            if((File.GetAttributes(data)&FileAttributes.ReparsePoint)!=0 ||
               (File.GetAttributes(parent)&FileAttributes.ReparsePoint)!=0)return null;
            return new(exe,parent,data);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {return null;}
    }

    public IReadOnlyCollection<string> VisibleLines(CancellationToken token)
    {
        if(Find(Executable)==null)throw new InvalidDataException("Select a Unity IL2CPP game.");
        var lines=new HashSet<string>(StringComparer.Ordinal);
        var sink=new CatalogSink(new UnityCaptionIndex(),lines);
        new GameTextCatalogScanner().ScanUnityAssetsOnly(root,data,sink,token);
        token.ThrowIfCancellationRequested();
        return lines;
    }

    public UnityCaptionIndex Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var index=new UnityCaptionIndex();
        if(Find(Executable)==null)return index;
        var sink=new CatalogSink(index);
        try {new GameTextCatalogScanner().ScanUnityAssetsOnly(root,data,sink,token);}
        catch(CatalogLimitException) {}
        token.ThrowIfCancellationRequested();
        return index;
    }

    private sealed class CatalogLimitException : Exception {}
    private sealed class CatalogSink(UnityCaptionIndex index,HashSet<string>? lines=null):ICollection<CatalogEntry>
    {
        public int Count {get;private set;}
        public bool IsReadOnly=>false;
        public void Add(CatalogEntry item)
        {
            if(++Count>300000 || index.AtLimit)throw new CatalogLimitException();
            if(lines==null)index.Add(item.Text);
            else if(item.Text.Length<=512 && GameTextCatalogScanner.IsPlayerVisibleCandidate(item.Text))
            {
                var text=CaptionLookup.Normalize(item.Text);
                if(text.Length>=2 && text.IndexOfAny(['<','>','{','}','[',']','\\','/','_','=','@','#','$','%','|'])<0 &&
                    text.Count(char.IsLetter)>=2 && !text.Any(char.IsControl))lines.Add(text);
                if(lines.Count>100000)throw new InvalidDataException("Too many caption entries.");
            }
        }
        public void Clear()=>throw new NotSupportedException();
        public bool Contains(CatalogEntry item)=>throw new NotSupportedException();
        public bool Remove(CatalogEntry item)=>throw new NotSupportedException();
        public void CopyTo(CatalogEntry[] array,int index)=>throw new NotSupportedException();
        public IEnumerator<CatalogEntry> GetEnumerator()=>throw new NotSupportedException();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>GetEnumerator();
    }
}

