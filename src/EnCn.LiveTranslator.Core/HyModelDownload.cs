using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace EnCn.LiveTranslator.App;

internal static class HyModelDownload
{
    internal const string Relative="models/hy-mt2/Hy-MT2-1.8B-Q4_K_M.gguf";
    internal const long Bytes=1133080448;
    internal const string Sha="dc5f44fcf1fa496ee7ad725982c0c8c553a4de00259b53af84c4b89fb0c06699";
    internal const string Url="https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/resolve/a0c709d9fac510f2c807aa3af52872340dc37a4a/Hy-MT2-1.8B-Q4_K_M.gguf";
    static readonly HttpClient Http=new(new HttpClientHandler {UseCookies=false,AllowAutoRedirect=false})
        {Timeout=TimeSpan.FromSeconds(60)};
    static readonly SemaphoreSlim Gate=new(1,1);
    static string? verified;
    static DateTime stamp;

    internal static async Task<bool> IsReadyAsync(string file,CancellationToken token)
    {
        var info=new FileInfo(file);
        if(!info.Exists || info.Length!=Bytes) return false;
        if(verified==file && info.LastWriteTimeUtc==stamp) return true;
        if(!await Matches(file,Sha,token).ConfigureAwait(false)) return false;
        stamp=info.LastWriteTimeUtc; verified=file; return true;
    }

    internal static async Task EnsureAsync(string root,IProgress<long>? progress,CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string file=UpdateProtocol.Safe(root,Relative);
            if(await IsReadyAsync(file,token).ConfigureAwait(false))return;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await FetchAsync(Http,file,Bytes,Sha,progress,token).ConfigureAwait(false);
            verified=file; stamp=File.GetLastWriteTimeUtc(file);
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
                        throw new InvalidDataException("HY-MT2: invalid download range.");
                    if(response.Content.Headers.ContentLength is long length && length!=size-start)
                        throw new InvalidDataException("HY-MT2: invalid download size.");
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
                        if((total+=n)>size) throw new InvalidDataException("HY-MT2: excessive data.");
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
                throw new InvalidDataException("HY-MT2 SHA-256 verification failed.");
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
