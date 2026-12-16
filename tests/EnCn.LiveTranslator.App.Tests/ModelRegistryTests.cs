using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using TranslatorLab.Adapters;

namespace EnCn.LiveTranslator.App.Tests;

public sealed class ModelRegistryTests
{
    private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> run):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
            =>Task.FromResult(run(request));
    }

    [Fact]
    public async Task ApprovedCatalogOrOnlineProbe()
    {
        var path=Environment.GetEnvironmentVariable("TL_MODEL_FIXTURE");
        if(string.IsNullOrEmpty(path))return;
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var data=File.ReadAllBytes(path);
            var catalog=ModelCatalog.Parse(data,0);
            var model=catalog.Models.Single(m=>m.IsDefault);
            Assert.Equal(HyModelDownload.Url,model.Urls[0]);
            Assert.Throws<InvalidDataException>(()=>ModelCatalog.Parse(data,catalog.Serial+1));
            var envelope=JsonSerializer.Deserialize<UpdateEnvelope>(data)!;
            var payload=Convert.FromBase64String(envelope.Payload);payload[1]^=1;
            Assert.Throws<CryptographicException>(()=>ModelCatalog.Parse(JsonSerializer.SerializeToUtf8Bytes(
                envelope with {Payload=Convert.ToBase64String(payload)}),0));
            var local=Environment.GetEnvironmentVariable("TL_MODEL_HOME");
            if(local!=null)
            {
                using var fake=new HttpClient(new Handler(_=>throw new Exception("unexpected download")));
                await model.Install(local,null,default,fake);
            }
            if(Environment.GetEnvironmentVariable("TL_ONLINE")=="yes")
            {
                var remote=await ModelCatalog.GetAsync(default,dir.FullName);
                Assert.Equal(catalog.Serial,remote.Serial);
                Assert.Equal(data,File.ReadAllBytes(Path.Combine(dir.FullName,"model-catalog-v1.json")));
            }
        }
        finally {dir.Delete(true);}
    }

    [Fact]
    public async Task MirrorAndResumeNeverChangeActiveChoice()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var data="GGUFunit-test"u8.ToArray();
            var hash=Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var model=new CatalogModel("tiny",2,"hy-mt2-gguf-v1","Sample","MIT",["ja"],data.Length,hash,
                ["https://github.com/example/project/releases/download/v1/tiny.gguf",HyModelDownload.Url]);
            Directory.CreateDirectory(HyModels.Folder(dir.FullName));
            var file=model.PathIn(dir.FullName);
            File.WriteAllBytes(file+".part",data[..4]);
            using var http=new HttpClient(new Handler(req=>{
                if(req.RequestUri!.Host=="github.com")return new(HttpStatusCode.Found){Headers={Location=new Uri("http://127.0.0.1/redirect")}};
                Assert.Equal(4L,req.Headers.Range!.Ranges.Single().From);
                var response=new HttpResponseMessage(HttpStatusCode.PartialContent){Content=new ByteArrayContent(data[4..])};
                response.Content.Headers.ContentRange=new(4,data.Length-1,data.Length);
                return response;
            }));
            await model.Install(dir.FullName,null,default,http);
            Assert.Equal(data,File.ReadAllBytes(file));
            Assert.Null(HyModels.Read(dir.FullName));
            Assert.Throws<InvalidDataException>(()=>(model with {Urls=["file:///bad.gguf"]}).Validate());
            Assert.Throws<InvalidDataException>(()=>(model with {Adapter="run-command"}).Validate());
        }
        finally {dir.Delete(true);}
    }

    private sealed class EchoAdapter:ITextAdapter
    {
        public Task<string> TranslateAsync(string text,string from,string to,CancellationToken token)
        {
            Assert.Equal("Hello",text);
            return Task.FromResult("你好");
        }
    }

    [Fact]
    public async Task GameRequestUsesOnlyTextAndSessionAdapterDoesNotPersist()
    {
        var settings=new AppSettings{SessionAdapter=new EchoAdapter()};
        Assert.DoesNotContain("SessionAdapter",JsonSerializer.Serialize(settings));
        TranslationRuntime.ValidateTranslationProviderPreflight(settings);
        var api=TranslationRuntime.CreateTranslationProvider(settings,null!,"");
        var actual=await api.TranslateAsync([new("x","dialogue","Hello","private-context")],settings,null,default);
        Assert.Equal("你好",actual["x"]);
        Assert.IsType<ApiTranslationProvider>(api);
    }
}
