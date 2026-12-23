using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace TranslatorLab.App;

internal static class HyModelDownload
{
    internal const string FileName="Hy-MT3-1.8B-Q4_K_M.gguf";
    internal const string Relative="models/hy-mt3/"+FileName;
    internal const long Bytes=1348432160;
    internal const string Sha="bae6e591103654ff43ef0de7d1492f6e6df1f955505f6bb2cc52e86fc399a942";
    internal const string Url="https://huggingface.co/tencent/Hy-MT3-1.8B-GGUF/resolve/02969629feae5b30a9c084179517a5de188f8862/"+FileName;
    static readonly HttpClient Http=new(new HttpClientHandler {UseCookies=false,AllowAutoRedirect=false})
        {Timeout=TimeSpan.FromSeconds(60)};
    static readonly SemaphoreSlim Gate=new(1,1);
    private sealed record VerifiedFile(string Path,DateTime LastWrite);
    static volatile VerifiedFile? verified;

    internal static async Task<bool> IsReadyAsync(string file,CancellationToken token)
    {
        var info=new FileInfo(file);
        if(!info.Exists || info.Length!=Bytes) return false;
        var prior=verified;
        if(prior?.Path==file && info.LastWriteTimeUtc==prior.LastWrite) return true;
        if(!await Matches(file,Sha,token).ConfigureAwait(false)) return false;
        verified=new(file,info.LastWriteTimeUtc); return true;
    }

    // A manually installed copy of the exact pinned model can serve as the
    // default in place. Never assume a filename is proof of its contents.
    internal static async Task<string?> VerifiedPathAsync(string root,CancellationToken token)
    {
        var path=UpdateProtocol.Safe(root,Relative);
        if(await IsReadyAsync(path,token).ConfigureAwait(false)) return path;
        var local=HyModels.FileFor(root,FileName);
        return await IsReadyAsync(local,token).ConfigureAwait(false) ? local : null;
    }

    internal static async Task EnsureAsync(string root,IProgress<long>? progress,CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string file=UpdateProtocol.Safe(root,Relative);
            if(await VerifiedPathAsync(root,token).ConfigureAwait(false)!=null)return;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await FetchAsync(Http,file,Bytes,Sha,progress,token).ConfigureAwait(false);
            verified=new(file,File.GetLastWriteTimeUtc(file));
        }
        finally { Gate.Release(); }
    }

    static async Task<bool> Matches(string file,string sha,CancellationToken token)
    {
        await using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream,token).ConfigureAwait(false)).Equals(sha,StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task FetchAsync(HttpClient http,string file,long size,string sha,IProgress<long>? progress,CancellationToken token,string source=Url)
    {
        var dir=Path.GetDirectoryName(file)!;
        var part=UpdateProtocol.Safe(dir,Path.GetFileName(file)+".part");
        var lockPath=UpdateProtocol.Safe(dir,Path.GetFileName(file)+".lock");
        using var lease=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
        if(File.Exists(file) && new FileInfo(file).Length==size && await Matches(file,sha,token).ConfigureAwait(false)) return;
        for(int attempt=0;attempt<3;attempt++)
        {
            token.ThrowIfCancellationRequested();
            long start=File.Exists(part)?new FileInfo(part).Length:0;
            if(start>size) { File.Delete(part);start=0; }
            progress?.Report(start);
            try
            {
                if(start<size)
                {
                    using var response=await ModelCatalog.Send(http,source,start,token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    if(response.StatusCode==HttpStatusCode.OK) start=0;
                    else if(response.StatusCode!=HttpStatusCode.PartialContent ||
                            response.Content.Headers.ContentRange is not {Unit:"bytes"} range ||
                            range.From!=start || range.To!=size-1 || range.Length!=size)
                        throw new InvalidDataException("HY: invalid download range.");
                    if(response.Content.Headers.ContentLength is long length && length!=size-start)
                        throw new InvalidDataException("HY: invalid download size.");
                    await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    await using var output=new FileStream(part,start==0?FileMode.Create:FileMode.Append,FileAccess.Write,FileShare.None,131072,true);
                    byte[] buffer=new byte[131072];
                    long total=start,reported=start;
                    using var idle=CancellationTokenSource.CreateLinkedTokenSource(token);
                    while(true)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(60));
                        int n=await input.ReadAsync(buffer,idle.Token).ConfigureAwait(false);
                        if(n==0) break;
                        if((total+=n)>size) throw new InvalidDataException("HY: excessive data.");
                        await output.WriteAsync(buffer.AsMemory(0,n),token).ConfigureAwait(false);
                        if(total-reported>=262144 || total==size) { progress?.Report(total); reported=total; }
                    }
                    if(total!=size) throw new EndOfStreamException();
                }
            }
            catch(Exception e) when(!token.IsCancellationRequested && attempt<2 && e is HttpRequestException or OperationCanceledException or EndOfStreamException or HttpIOException)
            { await Task.Delay(1500*(attempt+1),token).ConfigureAwait(false); continue; }
            if(!await Matches(part,sha,token).ConfigureAwait(false))
            {
                File.Delete(part);
                if(start>0 && attempt<2) continue;
                throw new InvalidDataException("HY SHA-256 verification failed.");
            }
            token.ThrowIfCancellationRequested();
            using(var input=new FileStream(part,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if(new BinaryReader(input).ReadUInt32()!=0x46554747)
                    throw new InvalidDataException("Invalid GGUF header.");
            }
            File.Move(part,file,true);
            return;
        }
    }
}
