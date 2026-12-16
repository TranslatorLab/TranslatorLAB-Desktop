using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

// Public language packs contain plain UI strings only. Never load resources or assemblies from a pack.
internal static class UiPacks
{
    internal static readonly (string Tag,string Label)[] Choices =
    [
        ("system","Auto"),("zh-Hans","简体中文"),("zh-Hant","繁體中文"),("en","English"),
        ("ja","日本語"),("ko","한국어"),("yue","粵語"),("de","Deutsch"),("fr","Français"),
        ("es","Español"),("it","Italiano"),("pt","Português"),("ru","Русский"),("uk","Українська"),
        ("pl","Polski"),("cs","Čeština"),("nl","Nederlands"),("tr","Türkçe"),("vi","Tiếng Việt"),
        ("ms","Bahasa Melayu"),("id","Bahasa Indonesia"),("tl","Filipino"),("th","ไทย"),
        ("km","ខ្មែរ"),("my","မြန်မာဘာသာ"),("bo","བོད་ཡིག"),("mn","Монгол"),("kk","Қазақша"),
        ("ar","العربية"),("fa","فارسی"),("he","עברית"),("ur","اردو"),("ug","ئۇيغۇرچە"),
        ("hi","हिन्दी"),("bn","বাংলা"),("mr","मराठी"),("ta","தமிழ்"),("te","తెలుగు"),("gu","ગુજરાતી")
    ];
    internal static bool Remote(string tag)=>Choices.Skip(4).Any(x=>x.Tag==tag);
    internal static string Culture(string tag)=>tag=="tl"?"fil":tag;
    internal static bool Rtl(string tag)=>tag is "ar" or "fa" or "he" or "ur" or "ug";
    private static readonly HttpClient Client=new(new HttpClientHandler { AllowAutoRedirect=false,UseCookies=false });
    private static readonly Uri Repo=GitHubFeed.Parse("https://github.com/TranslatorLab/Languages/");
    private static readonly SemaphoreSlim Gate=new(1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,Pack> Loaded=new();
    private sealed record Index(string Version, Dictionary<string,string> Files);
    private sealed record Pack(string Language,Dictionary<string,string> Text);
    private sealed record Cache(byte[] Index,byte[] Data);
    private const int Limit=512*1024;
    private static string Folder=>Path.Combine(TestUserDataProfile.LocalRoot,"ui-languages");
    internal static string? Lookup(string tag,string key) =>
        Loaded.TryGetValue(tag,out var pack) ? pack.Text.GetValueOrDefault(key) : null;

    private static Index Verify(byte[] bytes,string tag)
    {
        if((!Remote(tag) && tag!="menus") || bytes.Length>32768)throw new InvalidDataException();
        var envelope=JsonSerializer.Deserialize<UpdateEnvelope>(bytes)!;
        var data=Convert.FromBase64String(envelope.Payload);
        using var key=ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateProtocol.Key),out _);
        if(!key.VerifyData(Encoding.ASCII.GetBytes("TranslatorLAB languages v1\n").Concat(data).ToArray(),
            Convert.FromBase64String(envelope.Signature),HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException();
        var index=JsonSerializer.Deserialize<Index>(data)!;
        if(!Regex.IsMatch(index.Version,@"\A1\.\d{1,5}\.\d{1,5}\z") ||
           !Regex.IsMatch(index.Files[tag],@"\A[a-f0-9]{64}\z"))throw new InvalidDataException();
        return index;
    }

    private static string[] Slots(string s)=>Regex.Matches(s,@"\{[0-9]+(?::[A-Za-z][0-9]*)?\}|[{}]")
        .Select(m=>m.Value).Order(StringComparer.Ordinal).ToArray();

    private static Pack Parse(Index index,string tag,byte[] bytes)
    {
        if(bytes.Length>Limit || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(index.Files[tag],StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var pack=JsonSerializer.Deserialize<Pack>(bytes)!;
        if(pack.Language!=tag || pack.Text.Count is <1 or >2000 || tag!="menus" && !pack.Text.ContainsKey("Continue"))
            throw new InvalidDataException();
        foreach(var (source,text) in pack.Text)
        {
            if(tag=="menus" && (text.Length>96 || text.IndexOfAny("[]{}<>%\\\n".ToCharArray())>=0))
                throw new InvalidDataException();
            if(string.IsNullOrWhiteSpace(text) || text.Length>4096 || text.Any(c=>char.IsControl(c)&&c!='\n' || c is >= '\u202a' and <= '\u202e')
                || !Slots(source).SequenceEqual(Slots(text)) || Slots(text).Any(x=>x.Length==1))throw new InvalidDataException();
        }
        return pack;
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

    internal static bool Ready(string tag)=>tag!="menus" && !Remote(tag) || Loaded.ContainsKey(tag) || Read(tag,Folder)!=null;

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
        if(tag!="menus" && !Remote(tag))return false;
        folder??=Folder;
        fetch??=Fetch;
        await Gate.WaitAsync(token);
        try
        {
            var prior=Read(tag,folder);
            var raw=await fetch("languages.json",null,token);
            var index=Verify(raw,tag);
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
