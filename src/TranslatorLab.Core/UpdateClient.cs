using System.Diagnostics;
using System.Net;

namespace TranslatorLab.App;

internal sealed class UpdateClient(string root, string version, Uri feed)
{
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
        { Timeout=TimeSpan.FromSeconds(15) };
    internal static Uri ParseFeed(string address) => GitHubFeed.Parse(address);
    internal async Task<ReleaseBulletin> BulletinAsync(CancellationToken token) =>
        ReleaseBulletin.Accept(await DownloadJsonAsync("bulletin.json",token));

    internal async Task<RecoveryPlan?> PlanAsync(ReleaseBulletin bulletin,CancellationToken token)
    {
        if(bulletin.Recovery==null)return null;
        using var response=await GitHubFeed.GetAsync(Http,feed,RecoveryMap.FileName,bulletin.Latest,token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(RecoveryMap.Limit).WaitAsync(token);
        byte[] raw=await response.Content.ReadAsByteArrayAsync(token);
        if(RecoveryMap.Digest(raw)!=bulletin.Recovery)throw new InvalidDataException("Recovery index mismatch.");
        return new RecoveryPlan(root,version,bulletin.Latest,raw,(name,tag,start,end,ct)=>
            GitHubFeed.GetAsync(Http,name.EndsWith(".zip",StringComparison.Ordinal)?
                GitHubFeed.Parse("https://github.com/TranslatorLab/TranslatorLAB-Desktop/"):feed,name,tag,ct,start,end),token);
    }

    internal async Task<(ReleaseDelta Delta,byte[] Json)?> CheckAsync(CancellationToken token,
        ReleaseBulletin bulletin)
    {
        if(!bulletin.Offers.TryGetValue(version,out var expected) ||
           expected.Index!=UpdateProtocol.Hash(UpdateProtocol.Safe(root,UpdateProtocol.Checksums))) return null;
        var json=await DownloadJsonAsync(version+".json",token,bulletin.Latest);
        if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(json)).ToLowerInvariant()!=expected.Manifest)
            throw new InvalidDataException("Release manifest mismatch.");
        var delta=UpdateProtocol.Read(json,version);
        if(delta.To!=bulletin.Latest) throw new InvalidDataException("Unexpected target version.");
        if(UpdateProtocol.Hash(UpdateProtocol.Safe(root,UpdateProtocol.Checksums))!=delta.Index)
            throw new IOException("Package mismatch / 安装版本与增量包不匹配。");
        return (delta,json);
    }

    private async Task<byte[]> DownloadJsonAsync(string name,CancellationToken token,string? target=null)
    {
        using var response=await GitHubFeed.GetAsync(Http,feed,name,target,token);
        response.EnsureSuccessStatusCode();
        using var body=await response.Content.ReadAsStreamAsync(token);
        byte[] buffer=new byte[65537];
        int length=await body.ReadAtLeastAsync(buffer,buffer.Length,false,token);
        if(length>65536) throw new InvalidDataException("Release manifest too large.");
        return buffer[..length];
    }

    internal async Task<string> PrepareAsync(byte[] json, IProgress<long> progress, CancellationToken token)
    {
        var delta=UpdateProtocol.Read(json,version);
        string work=Path.Combine(root,".update-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(work,"release.json"),json,token);
            var package=Path.Combine(work,"package.delta");
            using var response=await GitHubFeed.GetAsync(Http,feed,delta.Hash+".delta",delta.To,token);
            response.EnsureSuccessStatusCode();
            using(var input=await response.Content.ReadAsStreamAsync(token))
            using(var output=new FileStream(package,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
            {
                byte[] buffer=new byte[65536];
                long total=0;
                int count;
                var watch=Stopwatch.StartNew();
                while((count=await input.ReadAsync(buffer,token))!=0)
                {
                    total+=count;
                    if(total>delta.Size) throw new InvalidDataException("Unexpected download size.");
                    await output.WriteAsync(buffer.AsMemory(0,count),token);
                    if(watch.ElapsedMilliseconds>=80 || total==delta.Size){progress.Report(total);watch.Restart();}
                }
                if(total!=delta.Size) throw new EndOfStreamException();
            }
            if(UpdateProtocol.Hash(package)!=delta.Hash) throw new InvalidDataException("Download checksum failed.");
            // Stage an independent host using the installed, hash-pinned .NET runtime.
            var hashes = PinnedFiles(root,delta.Index);
            foreach(var line in hashes)
            {
                token.ThrowIfCancellationRequested();
                var name=line[66..];
                if(name!=Path.GetFileName(name)) throw new InvalidDataException();
                var target=UpdateProtocol.Safe(work,name);
                File.Copy(UpdateProtocol.Safe(root,"app/"+name),target);
                if(UpdateProtocol.Hash(target)!=line[..64]) throw new InvalidDataException("Runtime mismatch: "+name);
            }
            return work;
        }
        catch { Discard(work); throw; }
    }

    // Bind the exact helper list consumed below to the signed delta's baseline.
    internal static string[] PinnedFiles(string root, string indexHash)
    {
        using var index = File.OpenRead(UpdateProtocol.Safe(root,UpdateProtocol.Checksums));
        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(index)).ToLowerInvariant()!=indexHash)
            throw new InvalidDataException("Release index mismatch.");
        index.Position=0;
        using var reader = new StreamReader(index);
        var entries = reader.ReadToEnd().Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Select(row=>row.TrimEnd('\r')).ToDictionary(row=>row[66..],row=>row[..64]);
        foreach (var path in new[]{"TranslatorLAB.exe","app/TranslatorLab.App.dll",
                     "app/TranslatorLab.Core.dll","diagnostics/release.sig"})
            if (entries.TryGetValue(path,out var digest) && UpdateProtocol.Hash(UpdateProtocol.Safe(root,path))!=digest)
                throw new InvalidDataException("Release mismatch: "+path);
        using var list = File.OpenRead(UpdateProtocol.Safe(root,"app/Updater.files"));
        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(list)).ToLowerInvariant()!=entries["app/Updater.files"])
            throw new InvalidDataException("Updater list mismatch.");
        list.Position=0;
        using var lines = new StreamReader(list);
        return lines.ReadToEnd().Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries);
    }

    internal static void Discard(string work)
    {
        try
        {
            if(!Path.GetFileName(work).StartsWith(".update-") || !Guid.TryParseExact(Path.GetFileName(work)[8..],"N",out _)
                || File.GetAttributes(work).HasFlag(FileAttributes.ReparsePoint)) return;
            foreach(var path in Directory.GetFiles(work))
            {
                var name=Path.GetFileName(path);
                if(name is "Updater.files" or "repair.json" or "changes.json" or "journal.json" or "owned.new.bak"
                    || System.Text.RegularExpressions.Regex.IsMatch(name,@"^[0-9a-f]{32}\.stage$")
                    || name is "createdump.exe" or "release.json" or "package.delta" or "owned.new" or "plan.txt" or "result.txt"
                    || System.Text.RegularExpressions.Regex.IsMatch(name,@"^\d+\.new(\.bak)?$")
                    || name.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("TranslatorLab.Updater.",StringComparison.OrdinalIgnoreCase)) File.Delete(path);
            }
            Directory.Delete(work);
        }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
    }
}
