namespace TranslatorLab.App;

internal sealed partial class TranslationCache
{
    // Only catalogue-declared labels are eligible. A runtime sentence, a name,
    // an acronym and a reviewed spelling must not be invalidated by a UI miss.
    private HashSet<string> _rpgDisplayKeys = new(StringComparer.Ordinal);

    private static bool RpgDisplayLabel(CatalogEntry row)
    {
        if (row.Kind!="ui" || row.Text.Length is < 3 or > 128) return false;
        var context=row.Context ?? "";
        if (!(context is "Skills:name" or "States:name" or "Enemies:name" or "Items:name"
                or "Weapons:name" or "Armors:name" or "plugin:EventInformation" or "plugin:TMSoloMenu"
            || context.StartsWith("Map",StringComparison.Ordinal) && context.EndsWith(":displayName",StringComparison.Ordinal)
            || context.StartsWith("plugin:CBR_eroStatus_",StringComparison.Ordinal))) return false;
        var text=row.Text;
        if (text.Contains('\\') || text.Contains('/') || text.Contains('_') || text.Contains('@') || text.Contains('%')
            || text.Contains("://",StringComparison.Ordinal) || text.Any(c=>c>127 && char.IsLetter(c))) return false;
        int lower=0;
        foreach(var ch in text)
            if(char.IsAsciiLetterLower(ch) && ++lower>=2) return true;
        return false;
    }

    internal void IndexRpgDisplays(IReadOnlyList<CatalogEntry> entries, GameEngineKind engine,
        string source,string target,CancellationToken token)
    {
        if (!UsesRpgMakerTextSyntax) return;
        var keys=new HashSet<string>(StringComparer.Ordinal);
        if (engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz
            && source is "en" or "auto" && target is "zh-CN" or "zh-TW")
            foreach(var row in entries)
            {
                token.ThrowIfCancellationRequested();
                if (RpgDisplayLabel(row)) keys.Add(Key(source,target,"ui",TextIdentity.Canonicalize(row.Text)));
            }
        lock (_gate) _rpgDisplayKeys=keys;
    }

    internal bool IsRpgDisplay(string source,string target,string text)
    {
        lock (_gate) return _rpgDisplayKeys.Count!=0 && _rpgDisplayKeys.Contains(Key(source,target,"ui",text));
    }

    // A failed retry leaves the previous bytes on disk. An accepted replacement
    // uses the normal publication path and raises the usual progress event.
    private bool CopiedRpgDisplay(string key,string value,TranslationResultQuality? quality=null) =>
        _rpgDisplayKeys.Count!=0 && _rpgDisplayKeys.Contains(key)
        && (quality ?? QualityForKey(key))==TranslationResultQuality.MachineDraft
        && key.AsSpan(key.LastIndexOf('\u001e')+1).Equals(value.AsSpan().Trim(),StringComparison.OrdinalIgnoreCase);
}
