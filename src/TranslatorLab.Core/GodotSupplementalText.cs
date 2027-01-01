using System.Text;
using System.Text.Json;

namespace TranslatorLab.App;

// SylvaTreeTag requests skill.<id>.name/effect and falls back to the
// corresponding field in SylvaSkills. Only fill gaps in the CSV catalog.
internal sealed class GodotSupplementalText
{
    private const int MaxBytes = 2 * 1024 * 1024;
    private readonly Dictionary<string, string> messages = new(StringComparer.Ordinal);
    private bool seenTree;

    internal IReadOnlyDictionary<string, string> Messages => messages;
    internal const string BattleLog = "battle/ui/present/BattleLog.tscn";
    internal bool HasLogToggle { get; private set; }
    private bool seenLog;

    internal static bool Supports(string resource) => resource == "data/sylva_tree.json" ||
        (resource.StartsWith(".godot/exported/", StringComparison.Ordinal) &&
         resource.EndsWith("-BattleLog.scn", StringComparison.Ordinal));

    internal void Read(Stream input, long size, CancellationToken token, string resource)
    {
        token.ThrowIfCancellationRequested();
        if (!Supports(resource)) return;
        if (resource != "data/sylva_tree.json")
        {
            // The packed scene stores the collapsed caption as a Godot
            // string Variant. Its script toggles only the arrow on expansion.
            if (seenLog) { HasLogToggle = false; return; }
            seenLog = true;
            if (size is < 16 or > 65536) return;
            var scene = new byte[(int)size];
            input.ReadExactly(scene);
            HasLogToggle = scene.AsSpan().StartsWith("RSRC"u8) &&
                scene.AsSpan().IndexOf("\u0005\0\0\0\u0009\0\0\0Log  ▾\0"u8) >= 0;
            return;
        }
        // Ambiguous pack entries cannot reliably identify the game's data.
        if (seenTree) { messages.Clear(); return; }
        seenTree = true;
        if (size is <= 0 or > MaxBytes) return;

        var bytes = new byte[(int)size];
        input.ReadExactly(bytes);
        try
        {
            var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            using var json = JsonDocument.Parse(bytes.AsMemory(offset), new JsonDocumentOptions { MaxDepth = 24 });
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("nodes", out var nodes) ||
                nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() > 4096) return;

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in nodes.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (node.ValueKind != JsonValueKind.Object || Field(node, "id") is not { Length: > 0 and <= 64 } id ||
                    !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) continue;
                if (!ids.Add(id))
                {
                    messages.Remove($"skill.{id}.name");
                    messages.Remove($"skill.{id}.effect");
                    continue;
                }
                Add("name");
                Add("effect");

                void Add(string field)
                {
                    if (Field(node, field) is { } text && StaticAdapterCatalog.Visible(text, 6000))
                        messages.Add($"skill.{id}.{field}", text);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Malformed JSON or invalid UTF-8 in an optional asset must not
            // suppress the main localization table or leave partial results.
            messages.Clear();
        }
    }

    private static string? Field(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
