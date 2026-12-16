using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

internal sealed record CatalogModel(string Id,int Revision,string Adapter,string Author,string License,
    string[] Languages,long Bytes,string Sha256,string[] Urls)
{
    internal bool IsDefault=>Sha256==HyModelDownload.Sha && Bytes==HyModelDownload.Bytes;
    internal string? Name=>IsDefault ? null : $"tl-{Id}-r{Revision}-{Sha256[..16]}.gguf";
    internal string PathIn(string root)=>Name is string name ? HyModels.FileFor(root,name) : UpdateProtocol.Safe(root,HyModelDownload.Relative);

    internal void Validate()
    {
        const string seg="[a-zA-Z0-9_][a-zA-Z0-9._-]{0,150}";
        const string url=@"\Ahttps://(?:huggingface\.co/"+seg+"/"+seg+@"/resolve/[0-9a-f]{40}/|github\.com/"+
            seg+"/"+seg+"/releases/download/"+seg+"/)"+seg+@"\.gguf\z";
        if(Adapter!="hy-mt2-gguf-v1" || Revision<=0 || Bytes is <4 or >34359738368 ||
            !Regex.IsMatch(Id,@"\A[a-z0-9][a-z0-9-]{1,47}\z") || !Regex.IsMatch(Sha256,@"\A[a-f0-9]{64}\z") ||
            new[]{Author,License}.Any(s=>string.IsNullOrWhiteSpace(s)||!Regex.IsMatch(s,@"\A[A-Za-z0-9 ._+-]{1,64}\z")) ||
            Languages.Length is <1 or >40 || Languages.Any(s=>!Regex.IsMatch(s,@"\A(?:multilingual|[a-z]{2,3}(-[A-Z]{2})?)\z")) ||
            Urls.Length is <1 or >4 || Urls.Any(s=>!Regex.IsMatch(s,url)))
            throw new InvalidDataException("Unsupported model manifest.");
    }

    internal async Task Install(string root,IProgress<long>? progress,CancellationToken token,HttpClient? client=null)
    {
        Validate();
        var file=PathIn(root);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if(!IsDefault && File.Exists(file))
        {
            var existing=await HyModels.IdentifyAsync(root,Name!,token);
            if(!existing.Hash.Equals(Sha256,StringComparison.OrdinalIgnoreCase))throw new IOException("Existing custom file differs.");
            return;
        }
        foreach(var source in Urls)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await HyModelDownload.FetchAsync(client??ModelCatalog.Weights,file,Bytes,Sha256,progress,token,source);
                return;
            }
            catch(Exception e) when(!token.IsCancellationRequested && source!=Urls[^1] &&
                e is HttpRequestException or InvalidDataException or EndOfStreamException or OperationCanceledException){}
        }
    }
}

internal sealed record ModelCatalog(int Version,long Serial,CatalogModel[] Models)
{
    private static readonly HttpClient Index=new(new HttpClientHandler{UseCookies=false,AllowAutoRedirect=false});
    internal static readonly HttpClient Weights=new(new HttpClientHandler{UseCookies=false,AllowAutoRedirect=false})
        {Timeout=TimeSpan.FromSeconds(60)};
    private static readonly SemaphoreSlim Gate=new(1,1);
    private static readonly Uri Repo=GitHubFeed.Parse("https://github.com/TranslatorLab/Models/");
    private const int Limit=131072;
    internal static ModelCatalog Parse(byte[] bytes,long floor)
    {
        if(bytes.Length>Limit)throw new InvalidDataException();
        var envelope=JsonSerializer.Deserialize<UpdateEnvelope>(bytes)!;
        var raw=Convert.FromBase64String(envelope.Payload);
        using var key=ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateProtocol.Key),out _);
        if(!key.VerifyData(Encoding.ASCII.GetBytes("TranslatorLAB models v1\n").Concat(raw).ToArray(),
            Convert.FromBase64String(envelope.Signature),HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException();
        var result=JsonSerializer.Deserialize<ModelCatalog>(raw,new JsonSerializerOptions{
            UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow})!;
        if(result.Version!=1 || result.Serial<=0 || result.Serial<floor || result.Serial>DateTimeOffset.UtcNow.ToUnixTimeSeconds()+600 ||
            result.Models.Length is <1 or >100 || result.Models.DistinctBy(m=>m.Id).Count()!=result.Models.Length)
            throw new InvalidDataException("Invalid catalog.");
        foreach(var m in result.Models)m.Validate();
        return result;
    }

    internal static async Task<ModelCatalog> GetAsync(CancellationToken token,string? folder=null)
    {
        await Gate.WaitAsync(token);
        try
        {
            folder??=Path.Combine(TestUserDataProfile.LocalRoot,"updates");
            Directory.CreateDirectory(folder);
            var file=Path.Combine(folder,"model-catalog-v1.json");
            ModelCatalog? old=null;
            try { if(new FileInfo(file).Length<=Limit)old=Parse(File.ReadAllBytes(file),0); }
            catch(Exception) { /* recover a missing or damaged cache from the signed source */ }
            try
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                using var response=await GitHubFeed.GetAsync(Index,Repo,"catalog.json",null,timeout.Token);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(Limit).WaitAsync(timeout.Token);
                var bytes=await response.Content.ReadAsByteArrayAsync(timeout.Token);
                var catalog=Parse(bytes,old?.Serial??0);
                if(old?.Serial==catalog.Serial)return old;
                var tmp=file+"."+Guid.NewGuid().ToString("N");
                try {await File.WriteAllBytesAsync(tmp,bytes,token);File.Move(tmp,file,true);}
                finally {File.Delete(tmp);}
                return catalog;
            }
            catch(Exception) when(old!=null && !token.IsCancellationRequested){return old;}
        }
        finally {Gate.Release();}
    }

    internal static async Task<HttpResponseMessage> Send(HttpClient http,string source,long start,CancellationToken token)
    {
        var url=new Uri(source);
        for(int i=0;i<=5;i++)
        {
            using var req=new HttpRequestMessage(HttpMethod.Get,url);
            if(start>0)req.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(start,null);
            var response=await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,token);
            if((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))return response;
            using(response)
            {
                if(response.Headers.Location is not Uri loc || !Uri.TryCreate(url,loc,out var next) ||
                    next.Scheme!="https" || !next.IsDefaultPort || next.UserInfo!="" || next.Fragment!="" ||
                    !(next.Host is "huggingface.co" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" ||
                    next.Host.EndsWith(".huggingface.co",StringComparison.Ordinal) || next.Host.EndsWith(".hf.co",StringComparison.Ordinal)))
                    throw new InvalidDataException("Unexpected model redirect.");
                url=next;
            }
        }
        throw new InvalidDataException("Too many redirects.");
    }
}
