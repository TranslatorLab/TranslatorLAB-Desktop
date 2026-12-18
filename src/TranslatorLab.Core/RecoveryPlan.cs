using System.IO.Compression;
using System.Text.Json;
using static TranslatorLab.App.UpdateProtocol;

namespace TranslatorLab.App;

internal sealed class RecoveryPlan
{
    private readonly string root;
    private readonly byte[] signed;
    private readonly RecoveryMap map;
    private readonly RelayEdge[] route;
    private readonly Dictionary<string,string?> before=new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RepairFile> changed=[];
    private readonly Dictionary<string,string> staged=new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string,string,long,long,CancellationToken,Task<HttpResponseMessage>> get;
    internal long Size {get;}
    internal int Hops=>route.Length;
    internal bool Needed=>changed.Count>0 || before.Count>map.Files.Length;

    internal RecoveryPlan(string root,string version,string target,byte[] signed,
        Func<string,string,long,long,CancellationToken,Task<HttpResponseMessage>> get,CancellationToken token)
    {
        this.root=root;
        this.signed=signed;
        this.get=get;
        map=RecoveryMap.Read(signed);
        if(map.Version!=target || Version.Parse(version)>Version.Parse(target))throw new InvalidDataException("Wrong release.");
        foreach(var f in map.Files)
        {
            token.ThrowIfCancellationRequested();
            var path=RecoveryMap.Managed(root,f.Path);
            var actual=File.Exists(path)?Hash(path):null;
            before.Add(f.Path,actual);
            if(actual!=f.Hash)changed.Add(f);
        }
        foreach(var (name,known) in map.Retired)
        {
            var path=RecoveryMap.Managed(root,name);
            if(File.Exists(path) && known.Contains(Hash(path)))before[name]=Hash(path);
        }
        route=map.Route(version,before[Checksums]);
        long full=changed.Sum(f=>f.Size);
        if(route.Sum(e=>e.Size)>=full)route=[];
        // A damaged source cannot supply copy blocks. Plan exact file repair instead.
        if(route.Length>0 && File.ReadLines(Safe(root,Checksums)).Any(l=>before.TryGetValue(l[66..],out var h) && h!=l[..64]))
            route=[];
        Size=Math.Max(1,route.Length>0?route.Sum(e=>e.Size):full);
    }

    private string? Source(string name)
    {
        if(staged.TryGetValue(name,out var path))return path;
        var existing=RecoveryMap.Managed(root,name);
        return File.Exists(existing)?existing:null;
    }

    private void Expand(string file,string work,RelayEdge edge,CancellationToken token)
    {
        using var reader=new BinaryReader(new GZipStream(File.OpenRead(file),CompressionMode.Decompress));
        var length=reader.ReadInt32();
        if(length is <=0 or >8388608)throw new InvalidDataException();
        var entries=JsonSerializer.Deserialize<DeltaFile[]>(reader.ReadBytes(length))!;
        byte[] buffer=new byte[8192];
        foreach(var item in entries)
        {
            token.ThrowIfCancellationRequested();
            var old=Source(item.Path);
            if((old==null?null:Hash(old))!=item.Old)throw new InvalidDataException("Different source file.");
            if(item.New==null){staged.Remove(item.Path);continue;}
            var dest=Path.Combine(work,Guid.NewGuid().ToString("N")+".stage");
            using(var input=old==null?null:File.OpenRead(old))
            using(var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write))
            {
                while(output.Position<item.Length)
                {
                    var n=reader.ReadInt32();
                    int count=Math.Abs(n);
                    if(count is 0 or >8192 || count>item.Length-output.Position)throw new InvalidDataException();
                    if(n<0)
                    {
                        if(input==null)throw new InvalidDataException();
                        input.Position=reader.ReadInt64();
                        input.ReadExactly(buffer,0,count);
                    }
                    else reader.BaseStream.ReadExactly(buffer,0,count);
                    output.Write(buffer,0,count);
                }
                output.Flush(true);
            }
            if(Hash(dest)!=item.New)throw new InvalidDataException("Relay file mismatch.");
            staged[item.Path]=dest;
        }
        if(Hash(Source(Checksums)!)!=edge.Next)throw new InvalidDataException("Relay index mismatch.");
    }

    internal async Task<string> Prepare(IProgress<long> progress,CancellationToken token)
    {
        var work=Path.Combine(root,".update-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var cache=Safe(root,"diagnostics/update-parts");
        Directory.CreateDirectory(cache);
        long done=0;
        async Task<string> Download(string name,string release,string id,long offset,long count,bool slice)
        {
            var part=Safe(root,"diagnostics/update-parts/"+id+".part");
            await RangeDownload.Fetch(part,offset,count,slice,(first,last,ct)=>get(name,release,first,last,ct),
                n=>progress.Report(Math.Min(Size,done+n)),token);
            done+=count;
            return part;
        }
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(work,RecoveryMap.FileName),signed,token);
            foreach(var e in route)
            {
                try
                {
                    var part=await Download(e.Hash+".delta",e.To,e.Hash,0,e.Size,false);
                    try
                    {
                        if(Hash(part)!=e.Hash)throw new InvalidDataException("Relay checksum mismatch.");
                        Expand(part,work,e,token);
                    }
                    finally { File.Delete(part); }
                }
                catch(Exception ex) when(ex is InvalidDataException or HttpRequestException or EndOfStreamException)
                {
                    // Missing historical asset or unusable copy block. Only final signed bytes may be staged.
                    staged.Clear();
                    break;
                }
            }
            foreach(var f in changed)
            {
                token.ThrowIfCancellationRequested();
                if(staged.TryGetValue(f.Path,out var prior) && Hash(prior)==f.Hash)continue;
                var part=await Download(f.Zip?"TranslatorLAB-Windows-x64.zip":"repair.bin",f.Zip?"1.4.132":map.Version,
                    f.Hash+"-"+map.Version,f.Offset,f.Size,true);
                var dest=Path.Combine(work,Guid.NewGuid().ToString("N")+".stage");
                try
                {
                    using(var input=new DeflateStream(File.OpenRead(part),CompressionMode.Decompress))
                    using(var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write))
                    {
                        var buffer=new byte[65536];
                        while(output.Position<f.Length)
                        {
                            int n=await input.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,f.Length-output.Position)),token);
                            if(n==0)throw new EndOfStreamException();
                            await output.WriteAsync(buffer.AsMemory(0,n),token);
                        }
                        if(input.ReadByte()!=-1)throw new InvalidDataException();
                        output.Flush(true);
                    }
                    if(Hash(dest)!=f.Hash)throw new InvalidDataException("Repair file checksum mismatch.");
                    staged[f.Path]=dest;
                }
                finally {File.Delete(part);}
            }
            var actions=new List<DeltaFile>();
            foreach(var f in changed)
            {
                var dest=Path.Combine(work,actions.Count+".new");
                File.Move(staged[f.Path],dest);
                staged[f.Path]=dest;
                actions.Add(new(f.Path,before[f.Path],f.Hash,f.Length));
            }
            foreach(var name in map.Retired.Keys.Where(before.ContainsKey))
                actions.Add(new(name,before[name],null,0));
            await File.WriteAllBytesAsync(Path.Combine(work,"changes.json"),JsonSerializer.SerializeToUtf8Bytes(actions),token);
            var approved=map.Files.ToDictionary(f=>f.Path,f=>f.Hash);
            var list=Source("app/Updater.files")!;
            if(Hash(list)!=approved["app/Updater.files"])throw new InvalidDataException();
            File.Copy(list,Safe(work,"Updater.files"));
            foreach(var line in File.ReadLines(list).Where(l=>l.Length>0))
            {
                var name=line[66..];
                if(name!=Path.GetFileName(name) || approved["app/"+name]!=line[..64])throw new InvalidDataException();
                var dest=Safe(work,name);
                File.Copy(Source("app/"+name)!,dest);
                if(Hash(dest)!=line[..64])throw new InvalidDataException("Invalid update host.");
            }
            progress.Report(Size);
            return work;
        }
        catch {UpdateClient.Discard(work);throw;}
    }
}
