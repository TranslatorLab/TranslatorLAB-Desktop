using System.Net;
using System.Net.Http.Headers;

namespace TranslatorLab.App.Tests;

public class RecoveryTests
{
    [Fact]
    public void CheapestForwardPathUsesExactIndex()
    {
        var map=new RecoveryMap("9.0.0",[new(UpdateProtocol.Checksums,"last",10,false,0,10)],
            [new("1.0.0","9.0.0","a","last","h",100),new("1.0.0","3.0.0","a","b","i",20),
             new("3.0.0","9.0.0","b","last","j",30),new("1.0.0","9.0.0","unrelated","last","x",1)],new());
        Assert.Equal(new[]{"3.0.0","9.0.0"},map.Route("1.0.0","a").Select(e=>e.To));
        Assert.Empty(map.Route("1.0.0","unknown"));
        Assert.Empty(map.Route("1.0.0",null));
        Assert.Empty(map.Route("9.0.0","last"));
    }

    [Theory]
    [InlineData("Library/Games/test/translation.json")]
    [InlineData("resources/dlss5/runtime/test.dll")]
    [InlineData("resources/offline/runtime/models/other.gguf")]
    [InlineData("app/../settings")]
    [InlineData("diagnostics/current-owned-files.json")]
    public void RejectProtectedData(string path)=>
        Assert.Throws<InvalidDataException>(()=>RecoveryMap.Managed(Path.GetTempPath(),path));

    [Fact]
    public async Task ResumeAfterTruncationAndAcrossCalls()
    {
        var file=Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file,[1,2]);
            List<long> offsets=[];
            await RangeDownload.Fetch(file,100,5,true,(a,b,t)=>{
                offsets.Add(a);
                var content=new ByteArrayContent(a==102?[3]:new byte[]{4,5});
                content.Headers.ContentRange=new ContentRangeHeaderValue(a,b,200);
                content.Headers.ContentLength=b-a+1;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent){Content=content});
            },_=>{},default);
            Assert.Equal(new long[]{102,103},offsets);
            Assert.Equal(new byte[]{1,2,3,4,5},File.ReadAllBytes(file));
        }
        finally {File.Delete(file);}
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoDuplicateAppendIfRangeIgnored(bool slice)
    {
        var file=Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file,[9]);
            var fetch=RangeDownload.Fetch(file,0,3,slice,(a,b,t)=>Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent([1,2,3])}),_=>{},default);
            if(slice)await Assert.ThrowsAsync<InvalidDataException>(()=>fetch);
            else {await fetch;Assert.Equal(new byte[]{1,2,3},File.ReadAllBytes(file));}
        }
        finally {File.Delete(file);}
    }

    [Fact]
    public async Task RejectWrongOffset()
    {
        var file=Path.GetTempFileName();
        try
        {
            var content=new ByteArrayContent([1,2]);
            content.Headers.ContentRange=new ContentRangeHeaderValue(4,5,9);
            await Assert.ThrowsAsync<InvalidDataException>(()=>RangeDownload.Fetch(file,1,2,true,
                (a,b,t)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent){Content=content}),_=>{},default));
            Assert.Equal(0,new FileInfo(file).Length);
        }
        finally {File.Delete(file);}
    }
}
