namespace TranslatorLab.App;

internal sealed record RenPyAutoLanguageInfo(string Source, string? TargetName,
    string? SourceName = null, string BaseLanguage = "auto")
{
    internal RenPySourceLanguageLayer? Layer { get; init; }
}

internal static class RenPyAutoLanguage
{
    internal static bool IsGenericChinese(string name) =>
        name.ToLowerInvariant() is "chinese" or "zh" or "cn";

    internal static RenPyAutoLanguageInfo Inspect(string gameDirectory, string sourceLanguage,
        string targetLanguage, CancellationToken token)
    {
        if (!Directory.Exists(gameDirectory)) return new(sourceLanguage, null);
        var languages = RenPyLanguageInventory.Read(gameDirectory, token);
        return Select(gameDirectory,sourceLanguage,targetLanguage,languages,token);
    }

    internal static RenPyAutoLanguageInfo Select(string gameDirectory, string source, string target,
        IReadOnlyList<RenPyLanguageEvidence> languages, CancellationToken token)
    {
        var chinese = target.StartsWith("zh",StringComparison.OrdinalIgnoreCase);
        string? candidate=null;
        var aliases=RenPySourceLanguageLayer.LanguageAliases(target);
        foreach(var item in languages.OrderByDescending(i=>i.SourceFiles+i.CompiledFiles))
        {
            var generic=chinese && IsGenericChinese(item.Name);
            if(item.Managed || !aliases.Contains(item.Name) && !generic
                || chinese && item.ChineseSourceFiles==0 && item.CompiledFiles==0) continue;
            if (chinese)
            {
                var variant=RenPyLanguageVariant.Detect(gameDirectory,item.Name,token,out var hasChinese);
                if (!hasChinese) continue;
                if (variant!=null && variant!=target || generic && target=="zh-TW" && variant==null) continue;
            }
            candidate=item.Name;
            break;
        }
        if (source != "auto") return new(source,candidate,RenPyLanguageInventory.SourceHint(languages,source));
        var original = RenPyBaseLanguageProbe.Read(gameDirectory,token);
        // A Chinese original is already usable for a Chinese target. Do not
        // switch to a foreign TL solely to translate it back. Non-Chinese
        // entries are still eligible under the normal per-row policy.
        if (original=="zh" && chinese && candidate==null) return new("auto",null,null,original);
        foreach (var code in new[]{"en","ja"})
        {
            token.ThrowIfCancellationRequested();
            if (original == code) return new(code,candidate,null,original);
            var sources=RenPySourceLanguageLayer.LanguageAliases(code);
            foreach(var item in languages.Where(i=>!i.Managed && sources.Contains(i.Name))
                .OrderByDescending(i=>i.SourceFiles+i.CompiledFiles))
            {
                try
                {
                    var layer=RenPySourceLanguageLayer.ReadForAuto(gameDirectory,code,item.Name,token);
                    if (layer!=null)
                        return new(code,candidate,item.Name,original) { Layer=layer };
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // An inaccessible candidate cannot displace a usable base script.
                }
            }
        }
        return new("auto",candidate,null,original);
    }
}
