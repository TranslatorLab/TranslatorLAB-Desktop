using System.Net;

namespace TranslatorLab.App;

internal static class RangeDownload
{
    // Keep partial bytes only in a dedicated per-content file. Never append a 200 to a partial response.
    internal static async Task Fetch(string path,long offset,long size,bool slice,
        Func<long,long,CancellationToken,Task<HttpResponseMessage>> send, Action<long> report,CancellationToken token)
    {
        if(File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new IOException();
        using var output=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,65536,true);
        if(output.Length>size)output.SetLength(0);
        for(int attempt=0;output.Length<size;attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var idle=CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(TimeSpan.FromSeconds(25));
                long start=offset+output.Length,end=offset+size-1;
                using var response=await send(start,end,idle.Token);
                response.EnsureSuccessStatusCode();
                if(response.StatusCode==HttpStatusCode.PartialContent)
                {
                    var range=response.Content.Headers.ContentRange;
                    if(range==null || range.Unit!="bytes" || range.From!=start || range.To!=end)
                        throw new InvalidDataException("Invalid byte range.");
                }
                else if(!slice && response.StatusCode==HttpStatusCode.OK)output.SetLength(0);
                else throw new InvalidDataException("Server did not honor file range.");
                if(response.Content.Headers.ContentLength is long length && length!=size-output.Length)
                    throw new InvalidDataException("Unexpected length.");
                output.Position=output.Length;
                using var input=await response.Content.ReadAsStreamAsync(idle.Token);
                var buffer=new byte[65536];
                var timer=System.Diagnostics.Stopwatch.StartNew();
                while(output.Position<size)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(25));
                    var n=await input.ReadAsync(buffer.AsMemory(0,(int)Math.Min(buffer.Length,size-output.Position)),idle.Token);
                    if(n==0)throw new EndOfStreamException();
                    await output.WriteAsync(buffer.AsMemory(0,n),token);
                    if(timer.ElapsedMilliseconds>=80){report(output.Position);timer.Restart();}
                }
                await output.FlushAsync(token);
            }
            catch(Exception ex) when(!token.IsCancellationRequested && attempt<3 &&
                ex is HttpRequestException or IOException or OperationCanceledException)
            {
                await output.FlushAsync(token);
                await Task.Delay(300<<attempt,token);
            }
        }
        report(size);
    }
}
