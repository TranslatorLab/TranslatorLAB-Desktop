using System.Security.Cryptography;
using System.Text.Json;
namespace EnCn.LiveTranslator.App;

internal enum HyState { Checking, Missing, Paused, Downloading, Ready, Invalid, Failed }
internal sealed record HyChoice(string Name,string Hash);
internal static class HyModels
{
    internal const string Custom="models/custom";
    static string Config(string root)=>UpdateProtocol.Safe(root,"models/selected-hy.json");
    internal static string Folder(string root)=>UpdateProtocol.Safe(root,Custom);
    internal static string FileFor(string root,string name)
    {
        if(name.Length==0 || name!=Path.GetFileName(name) || !name.EndsWith(".gguf",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid GGUF name.");
        return UpdateProtocol.Safe(root,Custom+"/"+name);
    }
    internal static IEnumerable<string> List(string root)
    {
        var dir=Folder(root);
        if(!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir,"*.gguf").Where(f=>(File.GetAttributes(f)&FileAttributes.ReparsePoint)==0)
            .Select(f=>Path.GetFileName(f)).OrderBy(n=>n,StringComparer.OrdinalIgnoreCase).ToArray();
    }
    internal static HyChoice? Read(string root)
    {
        var config=Config(root);
        if(!File.Exists(config))return null;
        var choice=JsonSerializer.Deserialize<HyChoice>(File.ReadAllBytes(config));
        if(choice==null || string.IsNullOrEmpty(choice.Name) || choice.Hash?.Length!=64)throw new InvalidDataException();
        FileFor(root,choice.Name);
        return choice;
    }
    internal static void Save(string root,HyChoice? choice)
    {
        var config=Config(root);
        if(choice==null){File.Delete(config);return;}
        FileFor(root,choice.Name);
        var temp=config+"."+Guid.NewGuid().ToString("N");
        try {File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(choice)); File.Move(temp,config,true);}
        finally {if(File.Exists(temp))File.Delete(temp);}
    }
    internal static async Task<HyChoice> IdentifyAsync(string root,string name,CancellationToken token)
    {
        var path=FileFor(root,name);
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
        byte[] header=new byte[4];
        if(await stream.ReadAtLeastAsync(header,4,false,token).ConfigureAwait(false)!=4 || !header.AsSpan().SequenceEqual("GGUF"u8))
            throw new InvalidDataException("Invalid GGUF header.");
        stream.Position=0;
        return new(name,Convert.ToHexString(await SHA256.HashDataAsync(stream,token).ConfigureAwait(false)));
    }
    internal static async Task VerifyAsync(string root,HyChoice choice,CancellationToken token)
    {
        if(await IdentifyAsync(root,choice.Name,token).ConfigureAwait(false)!=choice)
            throw new InvalidDataException("GGUF changed. Select and test it again.");
    }
    internal static async Task<(HyState State,long Bytes)> InspectAsync(string root,HyChoice? choice,CancellationToken token)
    {
        if(choice!=null)
        {
            await VerifyAsync(root,choice,token).ConfigureAwait(false);
            return (HyState.Ready,0);
        }
        var path=UpdateProtocol.Safe(root,HyModelDownload.Relative);
        if(await HyModelDownload.IsReadyAsync(path,token).ConfigureAwait(false))return (HyState.Ready,HyModelDownload.Bytes);
        var part=new FileInfo(UpdateProtocol.Safe(root,HyModelDownload.Relative+".part"));
        if(part.Exists && part.Length is >0 and <=HyModelDownload.Bytes)return (HyState.Paused,part.Length);
        return (File.Exists(path)?HyState.Invalid:HyState.Missing,0);
    }
}
