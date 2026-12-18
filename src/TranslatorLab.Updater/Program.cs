using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using TranslatorLab.App;
using static TranslatorLab.App.UpdateProtocol;

var work = new DirectoryInfo(AppContext.BaseDirectory);
if(args.Length==1 && args[0] is "--recover" or "--restore")
{
    try { RecoveryInstall.RestartRecovery(work,args[0]=="--restore");return 0; }
    catch(Exception error){MessageBox(0,error.Message,"TranslatorLAB recovery",16);return 1;}
}
if (args.Length != 1 || !int.TryParse(args[0],out int pid) || !work.Name.StartsWith(".update-")
    || !Guid.TryParseExact(work.Name[8..],"N",out _) || work.Attributes.HasFlag(FileAttributes.ReparsePoint)) return 2;
string root = work.Parent!.FullName;
var launcher = Safe(root,"TranslatorLAB.exe");
var result = Path.Combine(work.FullName,"result.txt");
bool exited = false;
try
{
    try
    {
        using var parent = Process.GetProcessById(pid);
        if (!parent.WaitForExit(120000)) throw new IOException("TranslatorLAB is still running.");
    }
    catch(ArgumentException) { }
    exited = true;
    using var lease = new FileStream(Path.Combine(root,".update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
        FileShare.None,1,FileOptions.DeleteOnClose);
    if(File.Exists(Safe(work.FullName,RecoveryMap.FileName)))
    {
        var map=RecoveryMap.Read(File.ReadAllBytes(Safe(work.FullName,RecoveryMap.FileName)));
        var current=FileVersionInfo.GetVersionInfo(Safe(root,"app/TranslatorLab.App.dll")).FileVersion!;
        if(Version.Parse(map.Version)<Version.Parse(Version.Parse(current).ToString(3)))throw new InvalidDataException();
        RecoveryInstall.Commit(root,work.FullName,()=>RecoveryInstall.StartAndCheck(root));
        File.WriteAllText(result,"Installed "+map.Version);
        return 0;
    }
    var version = FileVersionInfo.GetVersionInfo(launcher).FileVersion!;
    var delta = Read(File.ReadAllBytes(Path.Combine(work.FullName,"release.json")),Version.Parse(version).ToString(3));
    if (Hash(Safe(root,Checksums)) != delta.Index) throw new IOException("Different installation. No changes applied.");
    using var stream = File.OpenRead(Path.Combine(work.FullName,"package.delta"));
    if (stream.Length!=delta.Size || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant()!=delta.Hash)
        throw new IOException("Corrupt download.");
    stream.Position=0;
    Install(root,work.FullName,stream);
    File.WriteAllText(result,"Installed "+delta.To);
}
catch(Exception ex)
{
    File.WriteAllText(result,ex.ToString());
    if(exited && ex is not AggregateException && !File.Exists(Safe(root,"diagnostics/update.pending")) && File.Exists(Path.Combine(work.FullName,RecoveryMap.FileName)))
    {
        Process.Start(new ProcessStartInfo(launcher){WorkingDirectory=root,UseShellExecute=false});
        MessageBox(0,"已保留原版本 / Previous version retained.\n"+result+"\n"+ex.Message,"TranslatorLAB",16);
        return 1;
    }
    MessageBox(0,"更新未完成。请查看 / Update failed. See\n"+result+"\n"+ex.Message,"TranslatorLAB",16);
    if (!exited || ex is AggregateException || File.Exists(Safe(root,"diagnostics/update.pending"))) return 1;
}
Process.Start(new ProcessStartInfo(launcher){WorkingDirectory=root,UseShellExecute=false});
return 0;

[DllImport("user32.dll", CharSet=CharSet.Unicode)]
static extern int MessageBox(nint owner,string text,string caption,int type);

static void Install(string root,string work,Stream input)
{
    using var reader = new BinaryReader(new GZipStream(input,CompressionMode.Decompress));
    var length=reader.ReadInt32();
    if (length is <=0 or > 8_388_608) throw new InvalidDataException();
    var files=JsonSerializer.Deserialize<List<DeltaFile>>(reader.ReadBytes(length))!;
    var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase){Ownership};
    var actions=new List<(string target,string? before,string? after,string staged,string backup)>();
    byte[] block=new byte[8192];
    foreach(var f in files)
    {
        if (!names.Add(f.Path) || f.Length<0) throw new InvalidDataException();
        var target=Safe(root,f.Path);
        if ((File.Exists(target)?Hash(target):null)!=f.Old) throw new IOException("Local file changed: "+f.Path);
        var staged=Path.Combine(work,actions.Count+".new");
        actions.Add((target,f.Old,f.New,staged,staged+".bak"));
        if (f.New==null) continue;
        using(var old=f.Old==null?null:File.OpenRead(target))
        using(var output=new FileStream(staged,FileMode.CreateNew,FileAccess.Write))
        {
            while(output.Length<f.Length)
            {
                int size=reader.ReadInt32();
                int count=Math.Abs(size);
                if(count is 0 or >8192 || count>f.Length-output.Length) throw new InvalidDataException();
                if(size<0)
                {
                    old!.Position=reader.ReadInt64();
                    old.ReadExactly(block,0,count);
                }
                else reader.BaseStream.ReadExactly(block,0,count);
                output.Write(block,0,count);
            }
            output.Flush(true);
        }
        if(Hash(staged)!=f.New) throw new InvalidDataException("Reconstruction failed: "+f.Path);
    }
    if(reader.BaseStream.ReadByte()!=-1) throw new InvalidDataException();
    var index=actions.Single(x=>x.target==Safe(root,Checksums));
    var owned=Safe(root,Ownership);
    if(File.Exists(owned))
    {
        var rows=File.ReadLines(index.staged).Select(line=>new {path=line[66..].Replace('/','\\'),sha256=line[..64].ToUpperInvariant()}).ToList();
        rows.Add(new {path=Checksums.Replace('/','\\'),sha256=index.after!.ToUpperInvariant()});
        var next=Path.Combine(work,"owned.new");
        File.WriteAllBytes(next,JsonSerializer.SerializeToUtf8Bytes(new {files=rows,updatedAt=DateTime.UtcNow,schemaVersion=1}));
        actions.Add((owned,Hash(owned),Hash(next),next,next+".bak"));
    }
    File.WriteAllLines(Path.Combine(work,"plan.txt"),actions.Select(x=>x.target));
    int done=0;
    try
    {
        foreach(var a in actions)
        {
            if ((File.Exists(a.target)?Hash(a.target):null)!=a.before) throw new IOException("Concurrent change: "+a.target);
            Directory.CreateDirectory(Path.GetDirectoryName(a.target)!);
            if(a.before==null) File.Move(a.staged,a.target);
            else if(a.after==null) File.Move(a.target,a.backup);
            else File.Replace(a.staged,a.target,a.backup,true);
            done++;
        }
    }
    catch(Exception failure)
    {
        var errors=new List<Exception>{failure};
        foreach(var a in actions.Take(done).Reverse())
        {
            try
            {
                if(a.before==null) File.Delete(a.target);
                else File.Move(a.backup,a.target,true);
            }
            catch(Exception rollback){errors.Add(rollback);}
        }
        if(errors.Count>1) throw new AggregateException(errors);
        throw;
    }
}
