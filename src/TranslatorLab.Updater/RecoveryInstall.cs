using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using static TranslatorLab.App.UpdateProtocol;

namespace TranslatorLab.App;

internal static class RecoveryInstall
{
    private sealed record ActionRow(string Name,string? Before,string? After,string Stage);
    private static string? Existing(string path)=>File.Exists(path)?Hash(path):null;

    // A local journal is not publisher-signed. Bind the backup list to this Windows user
    // and this installation before allowing any post-crash restore.
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll",SetLastError=true)]
    private static extern bool CryptProtectData(ref Blob input,IntPtr description,IntPtr entropy,IntPtr reserved,IntPtr prompt,int flags,out Blob output);
    [DllImport("crypt32.dll",SetLastError=true)]
    private static extern bool CryptUnprotectData(ref Blob input,IntPtr description,IntPtr entropy,IntPtr reserved,IntPtr prompt,int flags,out Blob output);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr data);
    private static byte[] Seal(byte[] bytes,bool protect)
    {
        var pin=GCHandle.Alloc(bytes,GCHandleType.Pinned);
        try
        {
            var src=new Blob {Length=bytes.Length,Data=pin.AddrOfPinnedObject()};
            Blob dest;
            if(!(protect?CryptProtectData(ref src,0,0,0,0,1,out dest):CryptUnprotectData(ref src,0,0,0,0,1,out dest)))
                throw new CryptographicException("Cannot authenticate recovery journal.");
            try
            {
                var result=new byte[dest.Length];
                Marshal.Copy(dest.Data,result,0,result.Length);
                return result;
            }
            finally { LocalFree(dest.Data); }
        }
        finally { pin.Free(); }
    }
    private sealed record Journal(string Folder,ActionRow[] Rows);
    private static string Pending(string root)=>Safe(root,"diagnostics/update.pending");

    internal static void RestartRecovery(DirectoryInfo dir,bool restore)
    {
        var root=dir.Parent!.FullName;
        var marker=Pending(root);
        var name=File.ReadAllText(marker);
        if(!name.StartsWith(".update-",StringComparison.Ordinal) || !Guid.TryParseExact(name[8..],"N",out _))
            throw new InvalidDataException();
        var work=Path.Combine(root,name);
        using var lease=new FileStream(Path.Combine(root,".update.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
        var map=RecoveryMap.Read(File.ReadAllBytes(Safe(work,RecoveryMap.FileName)));
        var approved=map.Files.ToDictionary(f=>f.Path,f=>f.Hash);
        if(!restore)
        {
            // Copy only signed host files into a fresh folder. Never execute a pending folder directly.
            var list=Safe(work,"Updater.files");
            if(Hash(list)!=approved["app/Updater.files"])throw new InvalidDataException();
            var fresh=Directory.CreateDirectory(Path.Combine(root,".update-"+Guid.NewGuid().ToString("N"))).FullName;
            foreach(var l in File.ReadLines(list).Where(x=>x.Length>0))
            {
                var file=l[66..];
                if(file!=Path.GetFileName(file) || approved["app/"+file]!=l[..64])throw new InvalidDataException();
                var dest=Safe(fresh,file);
                File.Copy(Safe(work,file),dest);
                if(Hash(dest)!=l[..64])throw new InvalidDataException();
            }
            lease.Dispose();
            Process.Start(new ProcessStartInfo(Safe(fresh,"TranslatorLab.Updater.exe"),"--restore"){WorkingDirectory=fresh,UseShellExecute=false});
            return;
        }
        var journal=JsonSerializer.Deserialize<Journal>(Seal(File.ReadAllBytes(Safe(work,"journal.json")),false))!;
        if(!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(work),journal.Folder))throw new InvalidDataException();
        foreach(var a in journal.Rows.Reverse())
        {
            var target=Safe(root,a.Name);
            if(Existing(target)==a.Before)continue;
            if(Existing(target)!=a.After)throw new IOException("External change, backups retained: "+target);
            if(a.Before==null)File.Delete(target);
            else
            {
                var backup=Safe(work,a.Stage+".bak");
                if(Existing(backup)!=a.Before)throw new IOException("Recovery backup mismatch.");
                for(int i=0;;i++)
                {
                    try { File.Move(backup,target,true);break; }
                    catch(IOException) when(i<20){Thread.Sleep(200);}
                }
            }
            if(Existing(target)!=a.Before)throw new IOException("Recovery failed.");
        }
        File.WriteAllText(Safe(root,"diagnostics/rollback-"+map.Version+".txt"),"Interrupted");
        File.Delete(marker);
        File.WriteAllText(Safe(dir.FullName,"result.txt"),"Installed recovery helper");
        lease.Dispose();
        Process.Start(new ProcessStartInfo(Safe(root,"TranslatorLAB.exe")){WorkingDirectory=root,UseShellExecute=false});
    }

    internal static void Commit(string root,string work,Func<bool> healthy)
    {
        var map=RecoveryMap.Read(File.ReadAllBytes(Safe(work,RecoveryMap.FileName)));
        var requested=JsonSerializer.Deserialize<DeltaFile[]>(File.ReadAllBytes(Safe(work,"changes.json")))!;
        var files=map.Files.ToDictionary(f=>f.Path);
        var changes=new Dictionary<string,ActionRow>(StringComparer.OrdinalIgnoreCase);
        foreach(var f in requested)
        {
            var path=RecoveryMap.Managed(root,f.Path);
            if(f.New==null)
            {
                if(f.Old==null || !map.Retired.TryGetValue(f.Path,out var known) || !known.Contains(f.Old))
                    throw new InvalidDataException();
            }
            else if(files[f.Path].Hash!=f.New)throw new InvalidDataException("Unapproved target.");
            var stage=changes.Count+".new";
            if(Existing(path)!=f.Old || Existing(Safe(work,stage))!=f.New)throw new IOException("Update inputs changed.");
            changes.Add(f.Path,new(f.Path,f.Old,f.New,stage));
        }
        foreach(var f in map.Files)
            if(!changes.ContainsKey(f.Path) && Existing(RecoveryMap.Managed(root,f.Path))!=f.Hash)
                throw new IOException("Repair required: "+f.Path);
        var owned=Safe(root,Ownership);
        if(File.Exists(owned))
        {
            var rows=map.Files.Select(f=>new {path=f.Path.Replace('/','\\'),sha256=f.Hash.ToUpperInvariant()});
            var next=Safe(work,"owned.new");
            using(var writer=new FileStream(next,FileMode.CreateNew,FileAccess.Write))
            {
                JsonSerializer.Serialize(writer,new {files=rows,updatedAt=DateTime.UtcNow,schemaVersion=1});
                writer.Flush(true);
            }
            changes.Add(Ownership,new(Ownership,Hash(owned),Hash(next),"owned.new"));
        }
        var journal=Safe(work,"journal.json");
        var actions=changes.Values.OrderBy(a=>a.Name==Checksums?2:a.Name=="TranslatorLAB.exe"?1:0).ToArray();
        using(var writer=new FileStream(journal,FileMode.CreateNew,FileAccess.Write))
        {
            writer.Write(Seal(JsonSerializer.SerializeToUtf8Bytes(new Journal(Path.GetFullPath(work),actions)),true));
            writer.Flush(true);
        }
        var pending=Pending(root);
        using(var writer=new FileStream(Safe(work,"pending.new"),FileMode.CreateNew,FileAccess.Write))
        {
            writer.Write(System.Text.Encoding.ASCII.GetBytes(Path.GetFileName(work)));
            writer.Flush(true);
        }
        File.Move(Safe(work,"pending.new"),pending);
        var done=0;
        try
        {
            foreach(var a in actions)
            {
                string target=Safe(root,a.Name),stage=Safe(work,a.Stage),backup=Safe(work,a.Stage+".bak");
                if(Existing(target)!=a.Before || Existing(stage)!=a.After || File.Exists(backup))
                    throw new IOException("Concurrent change: "+a.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if(a.Before==null)File.Move(stage,target);
                else if(a.After==null)File.Move(target,backup);
                else File.Replace(stage,target,backup,true);
                done++;
                if(Existing(target)!=a.After)throw new IOException("Post-install verification failed.");
            }
            if(!healthy())throw new IOException("Startup check failed.");
            File.Delete(pending);
        }
        catch(Exception failure)
        {
            var errors=new List<Exception>{failure};
            foreach(var a in actions.Take(done).Reverse())
            {
                try
                {
                    var path=Safe(root,a.Name);
                    if(Existing(path)!=a.After)throw new IOException("Changed during recovery: "+a.Name);
                    if(a.Before==null)File.Delete(path);
                    else
                    {
                        var backup=Safe(work,a.Stage+".bak");
                        if(Existing(backup)!=a.Before)throw new IOException("Backup mismatch.");
                        File.Move(backup,path,true);
                    }
                    if(Existing(path)!=a.Before)throw new IOException("Rollback mismatch.");
                }
                catch(Exception ex){errors.Add(ex);}
            }
            if(errors.Count>1)throw new AggregateException(errors);
            File.WriteAllText(Safe(root,"diagnostics/rollback-"+map.Version+".txt"),"Rolled back");
            File.Delete(pending);
            throw;
        }
    }

    internal static bool StartAndCheck(string root)
    {
        var name="TranslatorLAB.Ready."+Guid.NewGuid().ToString("N");
        using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,name);
        var start=new ProcessStartInfo(Safe(root,"app/TranslatorLab.App.exe"))
            {WorkingDirectory=Path.Combine(root,"app"),UseShellExecute=false};
        start.Environment["TRANSLATORLAB_READY_EVENT"]=name;
        using var app=Process.Start(start) ?? throw new IOException("Unable to start.");
        var watch=Stopwatch.StartNew();
        while(!app.HasExited && watch.Elapsed<TimeSpan.FromSeconds(90))
            if(ready.WaitOne(250))return !app.HasExited;
        if(!app.HasExited)
        {
            app.CloseMainWindow();
            if(!app.WaitForExit(5000))throw new IOException("Close the unresponsive new version before restoring backups.");
        }
        return false;
    }
}
