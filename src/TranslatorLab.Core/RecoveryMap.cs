using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed record RepairFile(string Path,string Hash,long Length,bool Zip,long Offset,long Size);
internal sealed record RelayEdge(string From,string To,string Index,string Next,string Hash,long Size);
internal sealed record RecoveryMap(string Version,RepairFile[] Files,RelayEdge[] Edges,Dictionary<string,string[]> Retired)
{
    internal const string FileName="repair.json";
    internal const int Limit=4194304;
    internal static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static bool ValidHash(string s)=>Regex.IsMatch(s,@"\A[0-9a-f]{64}\z");
    internal static string Managed(string root,string name)
    {
        if(name.StartsWith("resources/dlss5/runtime/",StringComparison.OrdinalIgnoreCase) ||
           name.EndsWith(".gguf",StringComparison.OrdinalIgnoreCase) ||
           name.EndsWith(".part",StringComparison.OrdinalIgnoreCase) ||
           name.Equals(UpdateProtocol.Ownership,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Protected data");
        return UpdateProtocol.Safe(root,name);
    }

    internal static RecoveryMap Read(byte[] raw)
    {
        if(raw.Length>Limit)throw new InvalidDataException();
        var envelope=JsonSerializer.Deserialize<UpdateEnvelope>(raw)!;
        var bytes=Convert.FromBase64String(envelope.Payload);
        using var key=ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateProtocol.Key),out _);
        if(!key.VerifyData(Encoding.ASCII.GetBytes("TranslatorLAB recovery v1\n").Concat(bytes).ToArray(),
            Convert.FromBase64String(envelope.Signature),HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException("Invalid recovery signature.");
        var map=JsonSerializer.Deserialize<RecoveryMap>(bytes)!;
        var unique=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in map.Files)
            if(!unique.Add(row.Path) || !ValidHash(row.Hash) || row.Size is <=0 or >2147483648 ||
               row.Offset is <0 or >4294967296 || row.Length is <0 or >4294967296)throw new InvalidDataException();
        foreach(var name in map.Retired.Keys)if(!unique.Add(name))throw new InvalidDataException();
        foreach(var edge in map.Edges)
            if(!ValidHash(edge.Hash) || !ValidHash(edge.Next) || !ValidHash(edge.Index) ||
               edge.Size is <=0 or >67108864 || System.Version.Parse(edge.From)>=System.Version.Parse(edge.To))
                throw new InvalidDataException();
        return map;
    }

    // Each edge goes strictly forward. Identity includes the signed file index, not just a version label.
    internal RelayEdge[] Route(string version,string? index)
    {
        if(index==null)return [];
        var paths=new Dictionary<(string,string),(long Cost,RelayEdge[] Hops)>{[(version,index)]=(0,[])};
        foreach(var e in Edges.OrderBy(e=>System.Version.Parse(e.From)))
        {
            if(!paths.TryGetValue((e.From,e.Index),out var prior))continue;
            long cost=checked(prior.Cost+e.Size);
            if(paths.TryGetValue((e.To,e.Next),out var current) && current.Cost<=cost)continue;
            paths[(e.To,e.Next)]=(cost,[..prior.Hops,e]);
        }
        var final=Files.Single(x=>x.Path==UpdateProtocol.Checksums).Hash;
        return paths.TryGetValue((Version,final),out var best)?best.Hops:[];
    }
}
