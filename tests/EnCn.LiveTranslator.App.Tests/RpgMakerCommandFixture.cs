using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.App.Tests;

internal static class RpgMakerCommandFixture
{
    internal static void Write(string root, IReadOnlyList<CatalogEntry> entries)
    {
        foreach (var file in entries.GroupBy(entry => entry.Source))
        {
            var maps = new JsonArray();
            var common = new JsonArray();
            var isMap = Path.GetFileName(file.Key).StartsWith("Map", StringComparison.Ordinal);
            foreach (var entry in file)
            {
                var match = Regex.Match(entry.Node, @"^\$(?:\.events\[(?<map>\d+)\]|\[(?<common>\d+)\])(?:\.pages\[(?<page>\d+)\])?\.list\[(?<command>\d+)\]");
                if (!match.Success) continue;
                var events = isMap ? maps : common;
                var eventId = int.Parse(match.Groups[isMap ? "map" : "common"].Value);
                Fill(events, eventId);
                if (events[eventId] is not JsonObject) events[eventId] = new JsonObject();
                var eventObject = (JsonObject)events[eventId]!;
                JsonObject owner = eventObject;
                if (match.Groups["page"].Success)
                {
                    if (eventObject["pages"] is not JsonArray) eventObject["pages"] = new JsonArray();
                    var pages = (JsonArray)eventObject["pages"]!;
                    var pageId = int.Parse(match.Groups["page"].Value);
                    Fill(pages, pageId);
                    if (pages[pageId] is not JsonObject) pages[pageId] = new JsonObject();
                    owner = (JsonObject)pages[pageId]!;
                }
                if (owner["list"] is not JsonArray) owner["list"] = new JsonArray();
                var list = (JsonArray)owner["list"]!;
                var command = int.Parse(match.Groups["command"].Value);
                while (list.Count <= command) list.Add(new JsonObject { ["code"] = 108, ["parameters"] = new JsonArray() });
                list[command] = new JsonObject { ["code"] = entry.Kind == "menu" ? 102 : 401,
                    ["parameters"] = new JsonArray(JsonValue.Create(entry.Text)) };
            }
            if ((isMap ? maps : common).Count == 0) continue;
            var path = Path.Combine(root, file.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, isMap ? new JsonObject { ["events"] = maps }.ToJsonString() : common.ToJsonString());
        }
    }
    private static void Fill(JsonArray array, int index) { while (array.Count <= index) array.Add((JsonNode?)null); }
}
