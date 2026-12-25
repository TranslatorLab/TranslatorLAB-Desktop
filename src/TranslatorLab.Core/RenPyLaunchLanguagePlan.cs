namespace TranslatorLab.App;

internal sealed record RenPyLaunchLanguagePlan(RenPySourceLanguageLayer? Layer,
    string? RuntimeSourceLanguage, string? Notice, IReadOnlyList<RenPyLanguageEvidence> Languages)
{
    internal RenPyAutoLanguageInfo? Selection { get; init; }
    internal bool RuntimeOnly => Notice is not null;

    internal static RenPyLaunchLanguagePlan Inspect(string gameDirectory, string sourceLanguage,
        CancellationToken cancellationToken = default,string targetLanguage="zh-CN")
    {
        var languages = RenPyLanguageInventory.Read(gameDirectory, cancellationToken);
        var choice=RenPyAutoLanguage.Select(gameDirectory,sourceLanguage,targetLanguage,languages,cancellationToken);
        if (sourceLanguage=="auto")
            return new(choice.Layer,choice.SourceName,null,languages) { Selection=choice };
        try
        {
            var layer = RenPySourceLanguageLayer.Load(gameDirectory, sourceLanguage, cancellationToken);
            return new(layer, layer?.LanguageName, null, languages) { Selection=choice };
        }
        catch (InvalidDataException exception)
        {
            var existing = RenPyLanguageInventory.SourceHint(languages, sourceLanguage);
            if (existing is null) throw;
            // A compiled layer can be safe to read even though it cannot be
            // reconstructed as an executable source-language fallback.
            var aliases=RenPySourceLanguageLayer.LanguageAliases(sourceLanguage);
            if (languages.Count(i=>!i.Managed && aliases.Contains(i.Name))==1
                && languages.Any(i=>i.Name==existing && i.CompiledFiles>0))
            {
                var code=sourceLanguage.Split('-','_')[0].ToLowerInvariant();
                try
                {
                    if (code is "en" or "ja" &&
                        RenPySourceLanguageLayer.ReadForAuto(gameDirectory,code,existing,cancellationToken) is { } readable)
                    {
                        var catalog=readable.TextOnlyForExport();
                        return new(catalog,existing,null,languages) { Selection=choice with { Layer=catalog } };
                    }
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    // Keep the runtime-only notice for unsafe or unreadable input.
                }
            }
            // A TL file need not be reconstructible by our conservative exporter
            // to be usable by its own engine. Let Ren'Py load that language and
            // capture the live AST. Do not index the wrong base-language catalog.
            return new(null, existing, "来源语言改用引擎运行时读取（" + existing + "）：" + exception.Message, languages) { Selection=choice };
        }
    }
}
