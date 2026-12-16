using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
namespace EnCn.LiveTranslator.App.Tests;
public sealed class HyModelDownloadTests:IDisposable
{
    readonly string dir=Directory.CreateTempSubdirectory().FullName;
    static readonly byte[] Data="GGUF-data!"u8.ToArray();
    static string Sha=>Convert.ToHexString(SHA256.HashData(Data));
    sealed class Fake(bool resume):HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
        {
            Requests++;
            Assert.Equal(HyModelDownload.Url,req.RequestUri!.AbsoluteUri);
            int offset=(int)(req.Headers.Range?.Ranges.Single().From??0);
            var r=new HttpResponseMessage(resume?HttpStatusCode.PartialContent:HttpStatusCode.OK);
            r.Content=new ByteArrayContent(resume?Data[offset..]:Data);
            if(resume) r.Content.Headers.ContentRange=new ContentRangeHeaderValue(offset,Data.Length-1,Data.Length);
            return Task.FromResult(r);
        }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandlesRangeAndFullResponse(bool resume)
    {
        var path=Path.Combine(dir,"model");
        File.WriteAllBytes(path+".part",Data[..3]);
        var handler=new Fake(resume);
        using var http=new HttpClient(handler);
        await HyModelDownload.FetchAsync(http,path,Data.Length,Sha,null,default);
        Assert.Equal(Data,File.ReadAllBytes(path));
        Assert.False(File.Exists(path+".part"));
        await HyModelDownload.FetchAsync(http,path,Data.Length,Sha,null,default);
        Assert.Equal(1,handler.Requests);
    }
    [Fact]
    public async Task RejectsCorruptAndPreservesExistingFile()
    {
        var path=Path.Combine(dir,"model");
        File.WriteAllText(path,"existing");
        using var http=new HttpClient(new Fake(false));
        await Assert.ThrowsAsync<InvalidDataException>(()=>HyModelDownload.FetchAsync(http,path,Data.Length,"BAD",null,default));
        Assert.Equal("existing",File.ReadAllText(path));
        Assert.False(File.Exists(path+".part"));
    }
    public void Dispose()=>Directory.Delete(dir,true);
}
