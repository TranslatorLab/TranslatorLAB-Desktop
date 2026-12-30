using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed record UpdateOffer(string Index, string Manifest);
internal sealed record NewsEntry(string Version,string Date,Dictionary<string,string[]> Text)
{
    internal string[] Lines(string language)=>Text.GetValueOrDefault(language)
        ?? Text.GetValueOrDefault("en") ?? Text.GetValueOrDefault("zh-Hans") ?? Text.Values.First();
}

internal sealed record ReleaseBulletin(string Channel,long Serial,long Expires,string Latest,
    string Notes,Dictionary<string,UpdateOffer> Offers)
{
    public string? Recovery {get;init;}
    public NewsEntry[]? History {get;init;}
    internal IEnumerable<NewsEntry> Recent()
    {
        if(History is not {Length:>0})return [new NewsEntry(Latest,DateTimeOffset.FromUnixTimeSeconds(Serial).ToLocalTime().ToString("yyyy-MM-dd"),new(){["en"]=[Notes]})];
        return History.OrderByDescending(item=>item.Date,StringComparer.Ordinal).ThenByDescending(item=>Version.Parse(item.Version));
    }

    internal static ReleaseBulletin Parse(byte[] input,long now,long floor)
    {
        if(input.Length>65536) throw new InvalidDataException("Oversized bulletin.");
        var wrapper=JsonSerializer.Deserialize<UpdateEnvelope>(input)!;
        var data=Convert.FromBase64String(wrapper.Payload);
        using var key=ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateProtocol.Key),out _);
        var domain=Encoding.ASCII.GetBytes("TranslatorLAB bulletin v1\n");
        if(!key.VerifyData(domain.Concat(data).ToArray(),Convert.FromBase64String(wrapper.Signature),
            HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException("Invalid bulletin signature.");
        return Validate(JsonSerializer.Deserialize<ReleaseBulletin>(data)!,now,floor);
    }

    internal static ReleaseBulletin Validate(ReleaseBulletin b,long now,long floor)
    {
        if(b.Channel!="TranslatorLAB/stable/v1" || b.Serial<floor || b.Serial>now+600 ||
            b.Serial<now-90L*86400 || b.Expires<=now || b.Expires<=b.Serial || b.Expires>b.Serial+90L*86400 ||
            !Regex.IsMatch(b.Latest,@"\A\d{1,5}\.\d{1,5}\.\d{1,5}\z") || b.Offers==null ||
            string.IsNullOrWhiteSpace(b.Notes) || b.Notes.Length>3200)
            throw new InvalidDataException("Update notice unavailable, expired or outdated.");
        if(b.History!=null && (b.History.Length is <1 or >50 || b.History.Any(entry=>
            entry==null || !Regex.IsMatch(entry.Version,@"\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
            !DateOnly.TryParseExact(entry.Date,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _) ||
            entry.Text is not {Count:>0 and <=20} ||
            entry.Text.Values.Any(lines=>lines is not {Length:>0 and <=12} || lines.Any(line=>string.IsNullOrWhiteSpace(line)||line.Length>500))) ||
            b.Recent().First().Version!=b.Latest))
            throw new InvalidDataException("Invalid release history.");
        return b;
    }

    private static readonly object Gate=new();
    private static string PathFor(string name)=>Path.Combine(TestUserDataProfile.LocalRoot,"updates","stable-170-"+name+".txt");
    private static long Read(string name)
    {
        var p=PathFor(name);
        return File.Exists(p)?long.Parse(File.ReadAllText(p),System.Globalization.CultureInfo.InvariantCulture):0;
    }
    private static void Save(string name,long serial)
    {
        if(Read(name)>=serial) return;
        var file=PathFor(name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp=file+"."+Guid.NewGuid().ToString("N");
        File.WriteAllText(temp,serial.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(temp,file,true);
    }
    internal static ReleaseBulletin Accept(byte[] data)
    {
        lock(Gate)
        {
            var b=Parse(data,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),Read("highest"));
            Save("highest",b.Serial);
            return b;
        }
    }
    internal bool Seen { get {lock(Gate)return Read("opened")>=Serial;} }
    internal void MarkOpened(){lock(Gate)Save("opened",Serial);}
}
