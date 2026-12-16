namespace EnCn.LiveTranslator.App;

internal sealed record RenPyLaunchLanguagePlan(RenPySourceLanguageLayer? Layer,
    string? RuntimeSourceLanguage, string? Notice, IReadOnlyList<RenPyLanguageEvidence> Languages)
{
    internal bool RuntimeOnly => Notice is not null;

    internal static RenPyLaunchLanguagePlan Inspect(string gameDirectory, string sourceLanguage,
        CancellationToken cancellationToken = default)
    {
        var languages = RenPyLanguageInventory.Read(gameDirectory, cancellationToken);
        try
        {
            var layer = RenPySourceLanguageLayer.Load(gameDirectory, sourceLanguage, cancellationToken);
            return new(layer, layer?.LanguageName, null, languages);
        }
        catch (InvalidDataException exception)
        {
            var existing = RenPyLanguageInventory.SourceHint(languages, sourceLanguage);
            if (existing is null) throw;
            // A TL file need not be reconstructible by our conservative exporter
            // to be usable by its own engine. Let Ren'Py load that language and
            // capture the live AST. Do not index the wrong base-language catalog.
            return new(null, existing, "来源语言改用引擎运行时读取（" + existing + "）：" + exception.Message, languages);
        }
    }
}
