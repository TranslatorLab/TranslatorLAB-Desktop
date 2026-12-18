using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static class GlossaryFeed
{
    private static readonly HttpClient Client=new(new HttpClientHandler { AllowAutoRedirect=false,UseCookies=false });
    private static readonly Uri Repo=GitHubFeed.Parse("https://github.com/TranslatorLab/Glossary/");
    private static readonly SemaphoreSlim Gate=new(1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,Pack> Loaded=new();
    private sealed record Index(string Version, Dictionary<string,string> Files);
    internal sealed record Pack(string Language,Dictionary<string,Term> Text);
    private sealed record Cache(byte[] Index,byte[] Data);
    private const int Limit=512*1024;
    private static string Folder=>Path.Combine(TestUserDataProfile.LocalRoot,"game-glossary");

    private static Index Verify(byte[] bytes,string tag)
    {
        if(!Valid(tag) || bytes.Length>32768)throw new InvalidDataException();
        var envelope=JsonSerializer.Deserialize<UpdateEnvelope>(bytes)!;
        var data=Convert.FromBase64String(envelope.Payload);
        using var key=ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateProtocol.Key),out _);
        if(!key.VerifyData(Encoding.ASCII.GetBytes("TranslatorLAB glossary v1\n").Concat(data).ToArray(),
            Convert.FromBase64String(envelope.Signature),HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException();
        var index=JsonSerializer.Deserialize<Index>(data)!;
        if(!Regex.IsMatch(index.Version,@"\A1\.\d{1,5}\.\d{1,5}\z") ||
           index.Files.TryGetValue(tag,out var hash) && !Regex.IsMatch(hash,@"\A[a-f0-9]{64}\z"))throw new InvalidDataException();
        return index;
    }

    internal sealed record Term(string[] Aliases,string Translation,string[] Avoid);
    private static bool Valid(string tag)=>Regex.IsMatch(tag,@"\A(?:[a-z]{2,3}|zh-CN|zh-TW)\z");
    private static Pack Parse(Index index,string tag,byte[] bytes)
    {
        if(bytes.Length>Limit || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(index.Files[tag],StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var pack=JsonSerializer.Deserialize<Pack>(bytes)!;
        if(pack.Language!=tag || pack.Text.Count is <1 or >4000)throw new InvalidDataException();
        foreach(var (source,term) in pack.Text)
        {
            if(term.Aliases.Length>12 || term.Avoid.Length>8 ||
                term.Aliases.Append(source).Any(x=>!Regex.IsMatch(x,@"\A[a-z0-9][a-z0-9 +'-]{0,63}\z")) ||
                term.Avoid.Append(term.Translation).Any(x=>!Regex.IsMatch(x,@"\A[\p{L}\p{M}\p{N} ’'·+-]{1,64}\z")))
                throw new InvalidDataException();
        }
        return pack;
    }
    internal static Pack Current(string tag)
    {
        if(!Valid(tag))return Empty;
        if(!Loaded.ContainsKey(tag)) Read(tag,Folder);
        return Loaded.GetOrAdd(tag,t=>t=="zh-CN"?Starter.Value:Empty);
    }
    private static readonly Pack Empty=new("",new());
    private static readonly Lazy<Pack> Starter=new(()=> {
        using var stream=typeof(GlossaryFeed).Assembly.GetManifestResourceStream("Glossary.zh-CN.json")!;
        return JsonSerializer.Deserialize<Pack>(stream)!;
    });
    internal static async Task Refresh(string tag,CancellationToken token)
    {
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            await Sync(tag,deadline.Token).ConfigureAwait(false);
        }
        catch(Exception) { /* Optional feed. Keep verified snapshot or starter. */ }
    }

    private static Index? Read(string tag,string folder)
    {
        try
        {
            var file=new FileInfo(Path.Combine(folder,tag+".json"));
            if(!file.Exists || file.Length>2*Limit)return null;
            var cache=JsonSerializer.Deserialize<Cache>(File.ReadAllBytes(file.FullName))!;
            var index=Verify(cache.Index,tag);
            Loaded[tag]=Parse(index,tag,cache.Data);
            return index;
        }
        catch {return null;}
    }

    private static async Task<byte[]> Fetch(string name,string? version,CancellationToken token)
    {
        using var response=await GitHubFeed.GetAsync(Client,Repo,name,version,token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(Limit).WaitAsync(token);
        return await response.Content.ReadAsByteArrayAsync(token);
    }

    internal static async Task<bool> Sync(string tag,CancellationToken token,string? folder=null,
        Func<string,string?,CancellationToken,Task<byte[]>>? fetch=null)
    {
        if(!Valid(tag))return false;
        folder??=Folder;
        fetch??=Fetch;
        await Gate.WaitAsync(token);
        try
        {
            var prior=Read(tag,folder);
            var raw=await fetch("glossary.json",null,token);
            var index=Verify(raw,tag);
            if(!index.Files.ContainsKey(tag))return false;
            if(prior!=null && Version.Parse(prior.Version)>=Version.Parse(index.Version))return false;
            var bytes=await fetch(tag+".json",index.Version,token);
            var pack=Parse(index,tag,bytes);
            Directory.CreateDirectory(folder);
            var file=Path.Combine(folder,tag+".json");
            var temp=file+"."+Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(temp,JsonSerializer.SerializeToUtf8Bytes(new Cache(raw,bytes)),token);
                File.Move(temp,file,true);
                Loaded[tag]=pack;
                return true;
            }
            finally {File.Delete(temp);}
        }
        finally {Gate.Release();}
    }
}
