namespace TranslatorLab.App;

// "name" is also the established cache kind for database labels and Unity
// resource identifiers. Keep those keys; only classify their display/model role.
internal static class CatalogSpeaker
{
    private static readonly HashSet<string> NonActorTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "Armors", "Classes", "Enemies", "Items", "MapInfos", "Quests", "Skills", "States", "Weapons"
    };

    // Legacy RPG Maker bridges used the shared name kind for equipment,
    // skills and quest labels. Only explicit table provenance is evidence.
    // Never retype a runtime label by matching its text against a database.
    internal static string NormalizeRpgMakerHistory(string kind, string location)
    {
        if (kind != "name") return kind;
        var path = location.StartsWith("rpgm:", StringComparison.OrdinalIgnoreCase)
            ? location[5..] : location;
        int split = path.IndexOf(':');
        if (split <= 0) return kind;
        var table = path[..split];
        if (table.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) table = table[..^5];
        return NonActorTables.Contains(table) ? "ui" : kind;
    }

    internal static bool IsSpeaker(CatalogEntry entry)
    {
        if (entry.Kind != "name") return false;
        var source = entry.Source ?? "";
        var context = entry.Context ?? "";
        var node = entry.Node ?? "";
        var file = source[(source.LastIndexOfAny(['/', '\\']) + 1)..];
        if (file.Equals("runtime-misses.tsv", StringComparison.OrdinalIgnoreCase))
            return NormalizeRpgMakerHistory(entry.Kind, context) == "name";
        if (file.Equals("Actors.json", StringComparison.OrdinalIgnoreCase)
            || context is "character" or "event:show-text" or "event:change-name" or "event:change-nickname")
            return true;
        // The ordered catalog can omit Context. File and position evidence
        // still distinguishes RPG Maker's database tables and Unity metadata.
        var colon = context.IndexOf(':');
        if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && NonActorTables.Contains(file[..^5])
            || colon > 0 && NonActorTables.Contains(context[..colon]))
            return false;
        if (file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || node.StartsWith("PathID:", StringComparison.Ordinal)
            || context.StartsWith("TextAsset:", StringComparison.Ordinal)
            || context.StartsWith("MonoBehaviour:", StringComparison.Ordinal)
            || context is "item" or "equipment" or "skill") return false;
        // A typed name from a bridge or a source-less history row carries
        // stronger evidence than a guess from its casing or the language.
        return true;
    }
}
