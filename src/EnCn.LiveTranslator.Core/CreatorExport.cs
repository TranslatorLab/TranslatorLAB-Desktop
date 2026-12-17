using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace EnCn.LiveTranslator.App;

internal enum CreatorFormat { RenPy, RpgMaker, Csv, RenPyProject, Twine, UnityMono, UnityCaptions, RenPyDialogue }

internal static class CreatorExport
{
    internal static bool SupportsReuse(CreatorFormat format)=>format is CreatorFormat.RenPyProject
        or CreatorFormat.RenPyDialogue or CreatorFormat.RpgMaker or CreatorFormat.Csv or CreatorFormat.Twine
        or CreatorFormat.UnityMono or CreatorFormat.UnityCaptions;

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static async Task<int> RunAsync(CreatorFormat format, string input, string destination,
        AppSettings settings, string modelId, ITranslationProvider provider, IProgress<int>? progress, CancellationToken token, string? fontDirectory = null, string? previousPack = null)
    {
        token.ThrowIfCancellationRequested();
        bool dialogue=format==CreatorFormat.RenPyDialogue;
        if(dialogue)format=CreatorFormat.RenPyProject;
        input = Path.GetFullPath(input);
        destination = Path.GetFullPath(destination);
        var root = new DirectoryInfo(File.Exists(input) ? Path.GetDirectoryName(input)! : input);
        if (format == CreatorFormat.RenPy && root.Parent?.Name == "tl" && root.Parent.Parent?.Name == "game")
            root = root.Parent.Parent.Parent ?? root.Parent.Parent;
        if (settings.SourceLanguage == settings.TargetLanguage)
            throw new InvalidDataException("Choose two different languages.");
        if (!destination.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || File.Exists(destination)
            || GameLibrary.Inside(root.FullName,destination) || GameLibrary.Inside(root.FullName,GameLibrary.Root))
            throw new IOException("Choose a new ZIP outside the project.");
        for (var d = Directory.GetParent(destination); d != null; d = d.Parent)
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked output folder.");
        if((format is CreatorFormat.UnityMono or CreatorFormat.UnityCaptions) && provider is ApiTranslationProvider)
            throw new InvalidOperationException("Unity project scans require a local provider.");
        var reuse=format==CreatorFormat.RpgMaker ? new RpgMakerReuse(settings.SourceLanguage,settings.TargetLanguage) : null;
        if(previousPack!=null && format is not (CreatorFormat.RenPyProject or CreatorFormat.Twine or CreatorFormat.Csv or CreatorFormat.UnityMono or CreatorFormat.UnityCaptions))
        {
            if(reuse==null)throw new InvalidOperationException("This format cannot import a previous ZIP.");
            reuse.Load(previousPack,token);
        }
        var key = Digest(string.Join("\n","v1",format,input,settings.SourceLanguage,settings.TargetLanguage,modelId));
        var journal = Path.Combine(GameLibrary.Root,"Creator",key+".log");
        GameLibrary.Guard(journal);
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        var cache = new Dictionary<string,string>();
        using var file = new FileStream(journal,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.Read);
        using var reader = new StreamReader(file,leaveOpen:true);
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.Length <= 130 || line[64]!=' ' || line[129]!=' ' || Digest(line[130..])!=line[65..129]) continue;
            try { cache[line[..64]]=Encoding.UTF8.GetString(Convert.FromBase64String(line[130..])); }
            catch (FormatException) { }
        }
        using var writer = new StreamWriter(file,new UTF8Encoding(false),leaveOpen:true);
        var batch=new CreatorBatch(format,settings,provider,cache,writer,progress);
        var temp=Path.Combine(Path.GetDirectoryName(destination)!,Guid.NewGuid().ToString("N")+".zip");
        try
        {
            int count=await (format switch
            {
                CreatorFormat.RenPyProject => CreatorRenPy.ProjectAsync(input,temp,settings.SourceLanguage,settings.TargetLanguage,batch,token,fontDirectory,previousPack,dialogue),
                CreatorFormat.RenPy => CreatorRenPy.ExportAsync(input,temp,batch.Translate,token),
                CreatorFormat.RpgMaker => CreatorRpgMaker.ExportAsync(input,temp,batch.Translate,token,batch,reuse),
                CreatorFormat.Twine => CreatorTwine.ExportAsync(input,temp,settings.TargetLanguage,batch,token,settings.SourceLanguage,previousPack),
                CreatorFormat.UnityCaptions => CreatorCaptions.ExportAsync(input,temp,settings.SourceLanguage,settings.TargetLanguage,batch,token,previousPack),
                CreatorFormat.UnityMono => CreatorUnity.ExportAsync(input,temp,settings.SourceLanguage,settings.TargetLanguage,batch,token,previousPack),
                CreatorFormat.Csv => CreatorCsv.ExportAsync(input,temp,settings.SourceLanguage,settings.TargetLanguage,batch.Translate,token,batch,previousPack),
                _ => throw new ArgumentOutOfRangeException(nameof(format))
            }).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp,destination);
            return count;
        }
        finally { File.Delete(temp); }
    }
}
