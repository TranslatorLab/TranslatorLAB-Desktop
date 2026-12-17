using System.Text.Json.Nodes;

namespace EnCn.LiveTranslator.App;

// A specific indexed quest journal schema. Do not infer a schema from a
// filename alone: rewards and step scripts can contain human-readable keys.
internal static class RpgMakerQuestTable
{
    private static bool Is<T>(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<T>(out _);

    private static bool Visible(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return false;
        var body=text.AsSpan().Trim();
        return body.Length>0 && !(body[0]=='<' && body[^1]=='>');
    }

    internal static IEnumerable<JsonNode> VisibleFields(JsonNode root, CancellationToken token)
    {
        if (root is not JsonArray rows) yield break;
        for(int index=1; index<rows.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (rows[index] is not JsonObject row ||
                row["id"] is not JsonValue id || !id.TryGetValue<int>(out var key) || key!=index ||
                !Is<int>(row["cat"]) || !Is<int>(row["icon"]) ||
                !Is<string>(row["name"]) || !Is<string>(row["desc"]) ||
                row["rewards"] is not JsonArray || row["steps"] is not JsonArray steps) continue;
            if (Visible(row["name"])) yield return row["name"]!;
            if (Visible(row["desc"])) yield return row["desc"]!;
            foreach (var item in steps)
            {
                token.ThrowIfCancellationRequested();
                if (item is JsonArray { Count: 7 } step && Visible(step[0]) &&
                    Is<bool>(step[1]) && Is<int>(step[2]) && Is<int>(step[3]) &&
                    Is<bool>(step[4]) && Is<string>(step[5]) && Is<bool>(step[6]))
                    yield return step[0]!;
            }
        }
    }
}
