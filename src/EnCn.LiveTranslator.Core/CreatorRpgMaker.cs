using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

// MV/MZ's database schema, not a recursive walk of arbitrary JSON strings.
// Only replace visible text. Never run project code, even to resolve a variable.
internal static class CreatorRpgMaker
{
    private static readonly Regex Map = new(@"\AMap[0-9]{3,}\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Control = new(
        @"\\(?:[a-zA-Z]+[0-9]*(?:\[[^\]\r\n]*\]|<[^>\r\n]*>)*|[^\r\n]?)|%[0-9]+|%[sdif]|\$\{[^}\r\n]*\}|\{[^}\r\n]*\}|<[^>\r\n]+>|[\r\n\t]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(500));
    // Explicit MV/MZ message keys. Extra plugin-defined properties are not necessarily text.
    private static readonly string[] Messages = (
        "alwaysDash commandRemember touchUI bgmVolume bgsVolume meVolume seVolume possession expTotal expNext " +
        "saveMessage loadMessage file autosave partyName emerge preemptive surprise escapeStart escapeFailure " +
        "victory defeat obtainExp obtainGold obtainItem levelUp obtainSkill useItem criticalToEnemy criticalToActor " +
        "actorDamage actorRecovery actorGain actorLoss actorDrain actorNoDamage actorNoHit enemyDamage enemyRecovery " +
        "enemyGain enemyLoss enemyDrain enemyNoDamage enemyNoHit evasion magicEvasion magicReflection counterAttack " +
        "substitute buffAdd debuffAdd buffRemove actionFailure").Split(' ');

    private static readonly Dictionary<string, string[]> Columns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Actors"] = ["name", "nickname", "profile"],
        ["Classes"] = ["name"],
        ["Skills"] = ["name", "description", "message1", "message2"],
        ["Items"] = ["name", "description"],
        ["Weapons"] = ["name", "description"],
        ["Armors"] = ["name", "description"],
        ["Enemies"] = ["name"],
        ["States"] = ["name", "message1", "message2", "message3", "message4"]
    };

    internal static async Task<int> ExportAsync(string inputDirectory, string outputZip,
        Func<string, CancellationToken, Task<string>> translate, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(translate);
        token.ThrowIfCancellationRequested();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inputDirectory));
        var destination = Path.GetFullPath(outputZip);
        CheckPath(root);
        CheckPath(Path.GetDirectoryName(destination)!);
        if (destination.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) || Path.GetFileName(destination).Contains(':'))
            throw new IOException("The export must be outside the source project.");

        var www = Path.Combine(root, "www");
        if (Directory.Exists(www)) CheckPath(www);
        var data = Path.Combine(Directory.Exists(Path.Combine(www, "data")) ? www : root, "data");
        CheckPath(data);
        var files = new List<string>();
        long totalBytes = 0;
        foreach (var path in Directory.EnumerateFiles(data, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileNameWithoutExtension(path);
            if (!Columns.ContainsKey(name) && !Map.IsMatch(name) &&
                name.ToUpperInvariant() is not ("COMMONEVENTS" or "TROOPS" or "SYSTEM")) continue;
            CheckPath(path);
            var bytes = new FileInfo(path).Length;
            if (files.Count >= 4096 || bytes > 64L * 1024 * 1024 || (totalBytes += bytes) > 512L * 1024 * 1024)
                throw new InvalidDataException("RPG Maker data exceeds the export limit.");
            files.Add(path);
        }
        if (files.Count == 0) throw new InvalidDataException("No supported RPG Maker data found.");
        var worker = new Worker(translate, token);
        var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            {
                foreach (var path in files.Order(StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    CheckPath(path);
                    JsonNode json;
                    using (var input = File.OpenRead(path))
                    {
                        json = await JsonNode.ParseAsync(input, cancellationToken: token).ConfigureAwait(false)
                            ?? throw new InvalidDataException("Empty RPG Maker data.");
                    }
                    var previous = worker.Count;
                    await worker.Process(Path.GetFileNameWithoutExtension(path), json).ConfigureAwait(false);
                    if (previous == worker.Count) continue;
                    var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                    using var entry = zip.CreateEntry(relative, CompressionLevel.Optimal).Open();
                    await JsonSerializer.SerializeAsync(entry, json, cancellationToken: token).ConfigureAwait(false);
                }
            }
            token.ThrowIfCancellationRequested();
            return worker.Count;
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }

    private static void CheckPath(string path)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked paths are not supported in RPG Maker exports.");
    }

    private sealed class Worker(Func<string, CancellationToken, Task<string>> translate, CancellationToken token)
    {
        public int Count { get; private set; }

        public async Task Process(string name, JsonNode root)
        {
            if (Map.IsMatch(name))
            {
                await Field(root["displayName"]);
                foreach (var evt in Objects(root["events"])) await Pages(evt);
            }
            else if (name.Equals("System", StringComparison.OrdinalIgnoreCase))
            {
                await Field(root["gameTitle"]);
                await Field(root["currencyUnit"]);
                foreach (var key in new[] { "elements", "equipTypes", "skillTypes", "weaponTypes", "armorTypes" })
                    await Strings(root[key]);
                if (root["terms"] is JsonObject terms)
                {
                    foreach (var key in new[] { "basic", "commands", "params" }) await Strings(terms[key]);
                    if (terms["messages"] is JsonObject messages)
                        foreach (var key in Messages) await Field(messages[key]);
                }
            }
            else if (root is JsonArray array)
            {
                foreach (var row in array.OfType<JsonObject>())
                {
                    token.ThrowIfCancellationRequested();
                    if (Columns.TryGetValue(name, out var fields))
                    {
                        foreach (var field in fields) await Field(row[field]);
                    }
                    else if (name.Equals("CommonEvents", StringComparison.OrdinalIgnoreCase)) await Commands(row["list"]);
                    else if (name.Equals("Troops", StringComparison.OrdinalIgnoreCase)) await Pages(row);
                }
            }
            else throw new InvalidDataException("Expected an RPG Maker database array.");
        }

        private static IEnumerable<JsonObject> Objects(JsonNode? node) =>
            node is JsonArray array ? array.OfType<JsonObject>() : [];

        private async Task Pages(JsonObject parent)
        {
            foreach (var page in Objects(parent["pages"])) await Commands(page["list"]);
        }

        private async Task Strings(JsonNode? node)
        {
            if (node is not JsonArray array) return;
            for (var i = 0; i < array.Count; i++) await Field(array[i]);
        }

        private async Task Commands(JsonNode? list)
        {
            // A 402 label mirrors the parent 102 choice. Nested choices may reuse indices.
            var choices = new Dictionary<int, (JsonArray Labels, string?[] Original)>();
            foreach (var command in Objects(list))
            {
                token.ThrowIfCancellationRequested();
                var indent = command["indent"]?.GetValue<int>() ?? 0;
                var code = command["code"]?.GetValue<int>();
                if (code == 404) choices.Remove(indent);
                if (command["parameters"] is not JsonArray args) continue;
                switch (code)
                {
                    case 101 when args.Count > 4: await Field(args[4]); break; // MZ speaker
                    case 401 or 405 when args.Count > 0: await Field(args[0]); break;
                    case 320 or 324 or 325 when args.Count > 1: await Field(args[1]); break;
                    case 102 when args.Count > 0 && args[0] is JsonArray options:
                        var original = options.Select(option =>
                            option is JsonValue item && item.TryGetValue<string>(out var value) ? value : null).ToArray();
                        await Strings(options);
                        choices[indent] = (options, original);
                        break;
                    case 402 when args.Count > 1 && choices.TryGetValue(indent, out var branch)
                                  && args[0] is JsonValue index && index.TryGetValue<int>(out var i)
                                  && i >= 0 && i < branch.Labels.Count
                                  && branch.Labels[i] is JsonValue label && label.TryGetValue<string>(out var text)
                                  && args[1] is JsonValue mirror && mirror.TryGetValue<string>(out var oldLabel)
                                  && oldLabel == branch.Original[i]:
                        args[1] = text;
                        break;
                }
            }
        }

        private async Task Field(JsonNode? node)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var source)) return;
            token.ThrowIfCancellationRequested();
            var result = new StringBuilder();
            var start = 0;
            foreach (Match match in Control.Matches(source))
            {
                await AppendText(source[start..match.Index]);
                result.Append(match.Value);
                start = match.Index + match.Length;
            }
            await AppendText(source[start..]);
            var translated = result.ToString();
            if (translated == source) return;
            if (!Control.Matches(source).Select(m => m.Value).SequenceEqual(Control.Matches(translated).Select(m => m.Value)))
                throw new InvalidDataException("Translation changed RPG Maker control codes.");
            value.ReplaceWith(translated);
            Count++;

            async Task AppendText(string fragment)
            {
                if (!fragment.Any(char.IsLetter)) { result.Append(fragment); return; }
                var plain = fragment.Trim();
                var offset = fragment.Length - fragment.TrimStart().Length;
                var target = await translate(plain, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(target) || target.Any(char.IsControl))
                    throw new InvalidDataException("Invalid translated RPG Maker text.");
                result.Append(fragment.AsSpan(0, offset)).Append(target.Trim()).Append(fragment.AsSpan(offset + plain.Length));
            }
        }
    }
}
