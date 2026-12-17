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
        Func<string, CancellationToken, Task<string>> translate, CancellationToken token, CreatorBatch? batch = null, RpgMakerReuse? reuse = null)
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

        var files = Collect(root, token);
        var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
                return await WriteFiles(root, files, output, translate, token, batch,reuse).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }

    internal static Task<int> WriteAsync(string root, Stream output, CreatorBatch batch, CancellationToken token,RpgMakerReuse? reuse=null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        CheckPath(root);
        return WriteFiles(root, Collect(root, token), output, batch.Translate, token, batch,reuse);
    }

    private static List<string> Collect(string root, CancellationToken token)
    {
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
                name.ToUpperInvariant() is not ("COMMONEVENTS" or "TROOPS" or "SYSTEM" or "QUESTS")) continue;
            CheckPath(path);
            var bytes = new FileInfo(path).Length;
            if (name.Equals("Quests",StringComparison.OrdinalIgnoreCase) && bytes>64L*1024*1024) continue;
            if (files.Count >= 4096 || bytes > 64L * 1024 * 1024 || (totalBytes += bytes) > 512L * 1024 * 1024)
                throw new InvalidDataException("RPG Maker data exceeds the export limit.");
            files.Add(path);
        }
        if (files.Count == 0) throw new InvalidDataException("No supported RPG Maker data found.");
        return files;
    }

    private static async Task<int> WriteFiles(string root, List<string> files, Stream output,
        Func<string, CancellationToken, Task<string>> translate, CancellationToken token, CreatorBatch? batch,RpgMakerReuse? reuse=null)
    {
        var worker = new Worker(translate, token, batch,reuse);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var path in files.Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                CheckPath(path);
                JsonNode json;
                bool optional=Path.GetFileNameWithoutExtension(path).Equals("Quests",StringComparison.OrdinalIgnoreCase);
                try
                {
                    using var input = File.OpenRead(path);
                    var parsed=await JsonNode.ParseAsync(input, cancellationToken: token).ConfigureAwait(false);
                    if(optional && parsed is not JsonArray)continue;
                    if(optional)
                    {
                        // JsonNode materializes keys lazily. Reject duplicate quest
                        // keys before provider calls or modifications to any row.
                        try
                        {
                            foreach(var row in ((JsonArray)parsed!).OfType<JsonObject>())
                            {
                                token.ThrowIfCancellationRequested();
                                _=row.Count;
                            }
                        }
                        catch(ArgumentException){continue;}
                    }
                    json=parsed ?? throw new InvalidDataException("Empty RPG Maker data.");
                }
                catch(JsonException) when(optional)
                {
                    // Unrelated plugins can own a nonstandard file of the same name.
                    continue;
                }
                // Use the same schema walk for discovery and rendering. Limit pending
                // strings to one database file and keep the project-wide cache.
                if (batch?.CanBatch == true)
                {
                    var pending = new List<string>();
                    var scan = new Worker((text, _) =>
                    {
                        pending.Add(text);
                        return Task.FromResult(text);
                    }, token, batch,reuse,discovery:true);
                    await scan.Process(Path.GetFileNameWithoutExtension(path), json).ConfigureAwait(false);
                    await batch.PrepareAsync(pending, token).ConfigureAwait(false);
                }
                var previous = worker.Count;
                await worker.Process(Path.GetFileNameWithoutExtension(path), json).ConfigureAwait(false);
                if (previous == worker.Count) continue;
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                using var entry = zip.CreateEntry(relative, CompressionLevel.Optimal).Open();
                await JsonSerializer.SerializeAsync(entry, json, cancellationToken: token).ConfigureAwait(false);
            }
            reuse?.Write(zip,token,worker.Count);
        }
        token.ThrowIfCancellationRequested();
        return worker.Count;
    }

    private static void CheckPath(string path)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked paths are not supported in RPG Maker exports.");
    }

    internal static bool SafeFragment(string target) =>
        !string.IsNullOrWhiteSpace(target) && !target.Any(char.IsControl) && !Control.IsMatch(target);

    // Only a recognized name box has a translatable interior. Keep its
    // boundaries as separate controls so the final comparison covers both
    // the frame and any variables, colour codes or font codes inside it.
    private static readonly Regex NameControl = new(
        Control.ToString()+@"|\[[^\]\r\n]*\]", Control.Options, Control.MatchTimeout);

    private static IEnumerable<(int Index,string Value,bool InsideName)> Controls(string source,bool insideName=false)
    {
        foreach (Match match in (insideName ? NameControl : Control).Matches(source))
        {
            if (!insideName && RpgMakerTextSyntax.TryReadNameBox(source,match.Index,out var box)
                && box.Length==match.Length)
            {
                int start=match.Index+box.PrefixLength;
                string body=source.Substring(start,box.BodyLength);
                if (RpgMakerTextSyntax.HasVisibleName(body))
                {
                    yield return (match.Index,source.Substring(match.Index,box.PrefixLength),false);
                    foreach(var inner in Controls(body,true))
                        yield return (start+inner.Index,inner.Value,true);
                    yield return (start+box.BodyLength,">",true);
                    continue;
                }
            }
            int length=RpgMakerTextSyntax.FontCodeLength(source,match.Index);
            bool split=length>0 && match.Length>length && match.Value[^1] is not (']' or '>');
            yield return (match.Index,split ? source.Substring(match.Index,length) : match.Value,insideName);
        }
    }

    internal static bool SafeNameFragment(string value) =>
        SafeFragment(value) && value.AsSpan().IndexOfAny("<>[]")<0 && RpgMakerTextSyntax.HasVisibleName(value);

    internal sealed class Worker(Func<string, CancellationToken, Task<string>> translate, CancellationToken token, CreatorBatch? batch=null,RpgMakerReuse? reuse=null,bool discovery=false)
    {
        public int Count { get; private set; }

        public async Task Process(string name, JsonNode root)
        {
            if (name.Equals("Quests",StringComparison.OrdinalIgnoreCase))
            {
                foreach(var value in RpgMakerQuestTable.VisibleFields(root,token))
                    await Field(value);
            }
            else if (Map.IsMatch(name))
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
                                  && oldLabel == branch.Original[i] && oldLabel != text:
                        args[1] = text;
                        break;
                }
            }
        }

        private async Task Field(JsonNode? node)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var source)) return;
            token.ThrowIfCancellationRequested();
            var key=reuse==null ? "" : RpgMakerReuse.Key(source);
            var old=reuse?.Find(key);
            if(discovery && old!=null)return;
            List<string>? parts=reuse!=null && !discovery ? new() : null;
            async Task<string> TranslatePart(string text)
            {
                if(old!=null && parts!.Count>=old.Length)throw new InvalidDataException("Missing RPG Maker fragment.");
                var reply=old==null ? await translate(text,token).ConfigureAwait(false) : old[parts!.Count];
                parts?.Add(reply);
                return reply;
            }
            void Finish()
            {
                if(parts==null)return;
                if(old!=null && old.Length!=parts.Count)throw new InvalidDataException("Extra RPG Maker fragment.");
                reuse!.Record(key,parts,old!=null);
                if(old!=null)batch?.ReportReuse();
            }
            if (RpgMakerTextSyntax.TryNarration(source,out var left,out var right))
            {
                var body=source[left..right];
                batch?.RegisterNarration(body);
                var draft=await TranslatePart(body).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!SafeFragment(draft) || !RpgMakerTextSyntax.SafeNarrationBody(draft))
                    throw new InvalidDataException("Invalid translated RPG Maker narration.");
                Finish();
                if (draft.Trim()!=body)
                {
                    value.ReplaceWith(source[..left]+draft.Trim()+source[right..]);
                    Count++;
                }
                return;
            }
            var result = new StringBuilder();
            var start = 0;
            foreach (var match in Controls(source))
            {
                await AppendText(source[start..match.Index],match.InsideName);
                result.Append(match.Value);
                start = match.Index + match.Value.Length;
            }
            await AppendText(source[start..]);
            var translated = result.ToString();
            Finish();
            if (translated == source) return;
            if (!Controls(source).Select(m => m.Value).SequenceEqual(Controls(translated).Select(m => m.Value)))
                throw new InvalidDataException("Translation changed RPG Maker control codes.");
            value.ReplaceWith(translated);
            Count++;

            async Task AppendText(string fragment,bool insideName=false)
            {
                if (!fragment.Any(char.IsLetter)) { result.Append(fragment); return; }
                var plain = fragment.Trim();
                var offset = fragment.Length - fragment.TrimStart().Length;
                if (insideName) batch?.RegisterNameFragment(plain);
                var target = await TranslatePart(plain).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!(insideName ? SafeNameFragment(target) : SafeFragment(target)))
                    throw new InvalidDataException("Invalid translated RPG Maker text.");
                result.Append(fragment.AsSpan(0, offset)).Append(target.Trim()).Append(fragment.AsSpan(offset + plain.Length));
            }
        }
    }
}
