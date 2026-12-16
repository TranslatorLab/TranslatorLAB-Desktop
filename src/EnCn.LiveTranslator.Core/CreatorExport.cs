using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

internal enum CreatorFormat { RenPy, RpgMaker, Csv, RenPyProject }

internal static class CreatorExport
{
    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static async Task<int> RunAsync(CreatorFormat format, string input, string destination,
        AppSettings settings, string modelId, ITranslationProvider provider, IProgress<int>? progress, CancellationToken token, string? fontDirectory = null)
    {
        token.ThrowIfCancellationRequested();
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
        using var writer = new StreamWriter(file,new UTF8Encoding(false),leaveOpen:true) { AutoFlush=true };
        int processed=0;
        async Task<string> Translate(string text,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var id=Digest(text);
            if (!cache.TryGetValue(id,out var value))
            {
                var prefix=format is CreatorFormat.RenPy or CreatorFormat.RenPyProject ? Regex.Match(text,@"__RPT[0-9]*_(?=[0-9]{4}__)").Value : "";
                var request=new TranslationRequestItem("creator","dialogue",text,ProtectedPlaceholderPrefix:prefix);
                var output=await provider.TranslateAsync([request],settings,null,ct).ConfigureAwait(false);
                if (!output.TryGetValue(request.Id,out value) || string.IsNullOrWhiteSpace(value))
                    throw new InvalidDataException("Empty translation.");
                var encoded=Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
                writer.Write($"\n{id} {Digest(encoded)} {encoded}");
                cache[id]=value;
            }
            progress?.Report(++processed);
            return value;
        }
        var temp=Path.Combine(Path.GetDirectoryName(destination)!,Guid.NewGuid().ToString("N")+".zip");
        try
        {
            int count=await (format switch
            {
                CreatorFormat.RenPyProject => CreatorRenPy.ProjectAsync(input,temp,settings.SourceLanguage,settings.TargetLanguage,Translate,token,fontDirectory),
                CreatorFormat.RenPy => CreatorRenPy.ExportAsync(input,temp,Translate,token),
                CreatorFormat.RpgMaker => CreatorRpgMaker.ExportAsync(input,temp,Translate,token),
                CreatorFormat.Csv => CreatorCsv.ExportAsync(input,temp,settings.SourceLanguage,settings.TargetLanguage,Translate,token),
                _ => throw new ArgumentOutOfRangeException(nameof(format))
            }).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (format == CreatorFormat.RpgMaker)
            {
                using var zip=ZipFile.Open(temp,ZipArchiveMode.Update);
                using var report=new StreamWriter(zip.CreateEntry("TranslatorLAB-report.txt").Open());
                report.WriteLine($"RPG Maker MV/MZ | {settings.SourceLanguage} -> {settings.TargetLanguage} | {count} changes\nMerge only into a separate copy of the same version. Check dialogue, variables and layout. Scripts and plugins are excluded.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp,destination);
            return count;
        }
        finally { File.Delete(temp); }
    }
}
