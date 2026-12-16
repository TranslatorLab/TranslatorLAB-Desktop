using System.Text.Json;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

// Read-only control-flow fences. A catalog contains text, not enough information
// to infer that later text is on the current branch. Never evaluate game code.
internal sealed partial class RpgMakerStraightLineIndex(string gameRoot)
{
    internal const long MaximumFileBytes = 16 * 1024 * 1024;
    internal const int MaximumCommandsPerList = 100_000;
    private const int MaximumCachedLists = 32;
    private readonly Dictionary<(string Path, string Scope), (long Length, long Stamp, int[] Fences)> _lists = new();
    private readonly Queue<(string Path, string Scope)> _order = new();

    internal bool TryGetEnd(CatalogSourceBatch batch, int ordinal, out int end)
    {
        end = ordinal;
        if (ordinal < 0 || ordinal >= batch.PositionedEntries.Count
            || !TryPosition(batch.PositionedEntries[ordinal].Entry.Node, out var scope, out var command)) return false;
        var scopeEnd = CatalogSourceBatchIndex.GetPredictionScopeEnd(batch, ordinal);
        try
        {
            var root = Path.GetFullPath(gameRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(Path.Combine(root, batch.Source));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
            for (var directory = new FileInfo(path).Directory; directory is not null; directory = directory.Parent)
            {
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                if (directory.FullName.TrimEnd(Path.DirectorySeparatorChar).Equals(root.TrimEnd(Path.DirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase)) break;
            }
            var name = Path.GetFileName(path);
            if (!name.Equals("CommonEvents.json", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("Troops.json", StringComparison.OrdinalIgnoreCase)
                && !MapFile().IsMatch(name)) return false;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaximumFileBytes || (file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            var key = (path, scope);
            if (!_lists.TryGetValue(key, out var indexed) || indexed.Length != file.Length || indexed.Stamp != file.LastWriteTimeUtc.Ticks)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (stream.Length > MaximumFileBytes) return false;
                var bytes = new byte[checked((int)stream.Length)];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1) return false;
                using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
                var parts = scope.Split(':');
                var eventId = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                JsonElement list;
                if (parts[0] == "map") list = document.RootElement.GetProperty("events")[eventId]
                    .GetProperty("pages")[int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)].GetProperty("list");
                else if (parts[0] == "troop") list = document.RootElement[eventId]
                    .GetProperty("pages")[int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)].GetProperty("list");
                else list = document.RootElement[eventId].GetProperty("list");
                if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MaximumCommandsPerList
                    || command >= list.GetArrayLength()) return false;
                var fences = new List<int>();
                for (var i = 0; i < list.GetArrayLength(); i++)
                {
                    if (!list[i].TryGetProperty("code", out var code) || !code.TryGetInt32(out var value)) return false;
                    if (!IsStraightLine(value) || MessageInvokesCode(value, list[i])) fences.Add(i);
                }
                var length = file.Length;
                var stamp = file.LastWriteTimeUtc.Ticks;
                file.Refresh();
                if (file.Length != length || file.LastWriteTimeUtc.Ticks != stamp) return false;
                indexed = (length, stamp, fences.ToArray());
                if (!_lists.ContainsKey(key))
                {
                    _order.Enqueue(key);
                    while (_order.Count > MaximumCachedLists) _lists.Remove(_order.Dequeue());
                }
                _lists[key] = indexed;
            }
            var fenceIndex = Array.FindIndex(indexed.Fences, value => value >= command);
            var boundary = fenceIndex >= 0 ? indexed.Fences[fenceIndex] : int.MaxValue;
            end = scopeEnd;
            for (var i = ordinal; i < scopeEnd; i++)
            {
                if (!TryPosition(batch.PositionedEntries[i].Entry.Node, out var nextScope, out var nextCommand)
                    || nextScope != scope) { end = i; break; }
                if (nextCommand >= boundary) { end = Math.Max(ordinal + 1, i); break; }
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException or ArgumentOutOfRangeException or IndexOutOfRangeException
            or FormatException or OverflowException)
        { return false; }
    }

    // Known message, comment, wait and presentation commands only. Variables,
    // movement routes and unknown plugin opcodes can execute code or redirect
    // the interpreter; they must not establish a future text route.
    private static bool IsStraightLine(int code) => code is 101 or 105 or 108 or 401 or 405 or 408 or 230
        or 221 or 222 or 223 or 224 or 225 or 231 or 232 or 233 or 234 or 235 or 236
        or 241 or 242 or 243 or 244 or 245 or 246 or 249 or 250 or 251 or 261;

    private static bool MessageInvokesCode(int code, JsonElement command)
    {
        if (code is not (401 or 405)) return false;
        if (!command.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Array)
            return true;
        return parameters.EnumerateArray().Any(parameter => parameter.ValueKind == JsonValueKind.String
            && MessageCode().IsMatch(parameter.GetString()!));
    }

    private static bool TryPosition(string node, out string scope, out int command)
    {
        var match = Position().Match(node);
        scope = ""; command = 0;
        if (!match.Success || !int.TryParse(match.Groups["command"].Value, out command)) return false;
        if (match.Groups["map"].Success) scope = "map:" + match.Groups["map"].Value + ":" + match.Groups["page"].Value;
        else scope = match.Groups["page"].Success ? "troop:" + match.Groups["event"].Value + ":" + match.Groups["page"].Value
            : "common:" + match.Groups["event"].Value;
        return true;
    }

    [GeneratedRegex(@"^Map[0-9]+\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MapFile();
    [GeneratedRegex(@"(?:\\|\x1b)(?:CE|EVAL|JS|SCRIPT|EXEC)\s*(?:\[|\{|\()", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MessageCode();
    [GeneratedRegex(@"^\$(?:\.events\[(?<map>[0-9]+)\]|\[(?<event>[0-9]+)\])(?:\.pages\[(?<page>[0-9]+)\])?\.list\[(?<command>[0-9]+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex Position();
}
