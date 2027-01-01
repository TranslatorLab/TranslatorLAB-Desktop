using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace TranslatorLab.App;

// Installed adapters only. The bridge supplies a scene/control path that is
// not known at scan time. Keep drafts in a separate per-installation/build
// context so a historical game's text-only candidates cannot answer a lookup.
internal sealed record StaticAdapterCatalog(GameEngineKind Engine, string Context, string Target = "zh-CN")
{
    internal static StaticAdapterCatalog? For(GameInfo game, AppSettings settings, string directory)
    {
        // GameDetector has already verified the Godot pack or the supported
        // Mode [LIFE] native assembly and metadata. Other IL2CPP games are not
        // interchangeable even if they have a bundle named data.unity3d.
        if (settings.SourceLanguage is not ("en" or "auto")
            || HyLanguageCatalog.Find(settings.TargetLanguage) is not { Code: not "en", GameTarget: true } target) return null;
        if (game.Engine == GameEngineKind.Godot)
        {
            if (!GodotGameAdapter.UsesLocalText(game.ExecutablePath)) return null;
        }
        else if (game.Engine != GameEngineKind.UnityIl2Cpp
            || !Path.GetFileName(game.ExecutablePath).Equals("Mode [LIFE].exe", StringComparison.OrdinalIgnoreCase))
            return null;
        var identity = Path.GetFullPath(game.ExecutablePath) + "\n" + Path.GetFullPath(directory);
        return new(game.Engine, "static-adapter:" + game.Engine + ":" + GameLibrary.Hash(identity.ToUpperInvariant()), target.Code);
    }

    internal IReadOnlyList<CatalogEntry> Read(GameInfo game, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IReadOnlyList<CatalogEntry> entries = [];
        if (Engine == GameEngineKind.Godot && game.Engine == Engine
            && GodotGameAdapter.PackPath(game.ExecutablePath) is { } pack)
        {
            var supplemental = new GodotSupplementalText();
            var tables = GodotLocalizationPack.Read(pack, token, out _, csvResource: "content_local/text.csv",
                supplemental: supplemental);
            if (!tables.TryGetValue("text.csv", out var table))
                throw new OfflineLiveOnlyException("未找到兼容的 Godot 语言表，请使用游戏内实时翻译。");
            entries = CreatorCsv.ReadStaticGodot(table, Context, token, Target, supplemental.Messages);
            if (supplemental.HasLogToggle && entries.Count > 0)
                entries = [.. entries,
                    new("ui", "Log  ▾", Context, GodotSupplementalText.BattleLog, "log.collapsed"),
                    new("ui", "Log  ▴", Context, GodotSupplementalText.BattleLog, "log.expanded")];
        }
        else if (Engine == GameEngineKind.UnityIl2Cpp && game.Engine == Engine)
            entries = ReadModeLife(game.DataDirectory, token);
        token.ThrowIfCancellationRequested();
        if (entries.Count == 0) throw new InvalidDataException("未发现适用于当前游戏和源语言的静态文本，请使用游戏内实时翻译。");
        return entries;
    }

    internal bool Accepts(string kind, string context)
    {
        if (kind is not ("ui" or "menu" or "dialogue")) return false;
        var prefix = Engine == GameEngineKind.Godot ? "godot:res://" : "unity:mode-life:";
        return context.Length > prefix.Length && context.StartsWith(prefix, StringComparison.Ordinal);
    }

    internal static bool Visible(string text, int limit) =>
        text.Length <= limit && text.Any(char.IsLetter)
        && !text.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))
        && !DiagnosticTextPolicy.IsDiagnosticText(text);

    private static readonly UTF8Encoding Utf8 = new(false, true);

    // Unity 6000.6.11f1, little-endian player data. Resolve m_Script via
    // the serialized file's external table, never by a hardcoded PathID.
    // Arbitrary aligned strings include method names, commands, object IDs,
    // sample assets and parameters that must not enter the offline catalog.
    private IReadOnlyList<CatalogEntry> ReadModeLife(string directory, CancellationToken token)
    {
        var path = Path.Combine(directory, "data.unity3d");
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)
            || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("不能从链接读取游戏资源。");
        var manager = new AssetsManager();
        var result = new List<CatalogEntry>();
        try
        {
            var bundle = manager.LoadBundleFile(path, false);
            var global = manager.LoadAssetsFileFromBundle(bundle, "globalgamemanagers.assets", false);
            var level = manager.LoadAssetsFileFromBundle(bundle, "level0", false);
            if (global == null || level == null) throw new InvalidDataException("未识别游戏场景。");
            var scripts = new Dictionary<long, string>();
            foreach (var info in global.file.GetAssetsOfType(AssetClassID.MonoScript))
            {
                token.ThrowIfCancellationRequested();
                if (info.ByteSize is < 32 or > 65536) continue;
                var bytes = ReadBytes(global, info);
                int position = 0;
                var name = ReadString(bytes, ref position);
                if (name is not ("Say" or "Menu" or "Character" or "TextMeshProUGUI" or "TypewriterText")) continue;
                position += 20; // execution order and properties hash
                if (ReadString(bytes, ref position) != name) continue;
                var ns = ReadString(bytes, ref position);
                var assembly = ReadString(bytes, ref position);
                if (name is "Say" or "Menu" or "Character" && ns == "Fungus" && assembly == "Fungus"
                    || name == "TextMeshProUGUI" && ns == "TMPro" && assembly == "Unity.TextMeshPro"
                    || name == "TypewriterText" && ns == "" && assembly == "Assembly-CSharp")
                    scripts[info.PathId] = name;
            }
            var files = level.file.Metadata.Externals.Select(e => e.PathName).ToArray();
            int sayCount = 0;
            foreach (var info in level.file.GetAssetsOfType(AssetClassID.MonoBehaviour))
            {
                token.ThrowIfCancellationRequested();
                if (info.ByteSize is < 32 or > 4 * 1024 * 1024) continue;
                var bytes = ReadBytes(level, info);
                var file = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16));
                if (file <= 0 || file > files.Length || files[file - 1] != "globalgamemanagers.assets"
                    || !scripts.TryGetValue(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(20)), out var script)) continue;
                var before = result.Count;
                ReadComponent(script, bytes, info.PathId, result);
                if (script == "Say") sayCount += result.Count - before;
                if (result.Count > 100000) throw new InvalidDataException("游戏文字数量超过离线读取上限。");
            }
            if (sayCount == 0) throw new InvalidDataException("未识别此版本的对白数据。");
        }
        finally { manager.UnloadAll(); }
        return result;
    }

    private static byte[] ReadBytes(AssetsFileInstance asset, AssetFileInfo info)
    {
        var reader = asset.file.Reader;
        reader.Position = info.GetAbsoluteByteOffset(asset.file);
        return reader.ReadBytes(checked((int)info.ByteSize));
    }

    private static string ReadString(byte[] bytes, ref int position)
    {
        if (position < 0 || position > bytes.Length - 4) throw new InvalidDataException("无效的文字字段。");
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(position));
        position += 4;
        if (length < 0 || length > bytes.Length - position || length > 65536)
            throw new InvalidDataException("无效的文字字段长度。");
        var text = Utf8.GetString(bytes, position, length);
        position = (position + length + 3) & ~3;
        return text;
    }

    internal void ReadComponent(string script, byte[] bytes, long pathId, List<CatalogEntry> result)
    {
        int position = script switch
        {
            "Say" or "Menu" => 40, "TextMeshProUGUI" => 88, "Character" => 32, "TypewriterText" => 48, _ => -1
        };
        if (position < 0) return;
        // Serialized scene components have an empty m_Name. A changed
        // header shifts every field, so don't guess a string offset.
        if (bytes.Length < position || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(28)) != 0)
            throw new InvalidDataException("游戏控件布局与适配版本不符。");
        int count = script == "TypewriterText" ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(44)) : 1;
        if (count is < 0 or > 4096) throw new InvalidDataException("无效的控件文本列表。");
        for (int i = 0; i < count; i++)
        {
            var offset = position;
            var text = TextIdentity.Canonicalize(ReadString(bytes, ref position));
            if (text.Length < 2 || !Visible(text, 8000) || text.StartsWith("Story textfff", StringComparison.Ordinal)
                || text is "New Text" or "New Text (TMP)" or "Button" or "Label"
                || text.Contains('{') || text.Contains('}')) continue;
            // Object order is not script order. Do not join unrelated Say
            // commands into a story or infer where the player branched.
            result.Add(new("ui", text, Context, "data.unity3d!level0",
                $"PathID:{pathId}/{script}/offset:0x{offset:X}"));
        }
    }
}

internal static partial class CreatorCsv
{
    private static readonly Regex StoryScene = new(
        @"\A(story\.v[0-9]+\.s[0-9]+_[a-zA-Z0-9_]+)\.[0-9]+\.",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static IReadOnlyList<CatalogEntry> ReadStaticGodot(byte[] bytes, string context, CancellationToken token,
        string target = "zh-CN", IReadOnlyDictionary<string, string>? supplemental = null)
    {
        token.ThrowIfCancellationRequested();
        var csv = Utf8.GetString(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0));
        var rows = Parse(csv, DetectSeparator(csv), token);
        if (rows.Count < 2 || csv.Contains('\0')) throw new InvalidDataException("无可用的游戏语言表。");
        var header = rows[0].Fields;
        var layout = Identify(header, "en", HyLanguageCatalog.Find(target)
            ?? throw new InvalidDataException("不支持的目标语言。"));
        if (layout.Unity) throw new InvalidDataException("语言表格式不符。");
        var ambiguous = new Ambiguity(rows, layout, token);
        var entries = new List<CatalogEntry>();
        var scenes = new Dictionary<string, int>(StringComparer.Ordinal);
        var csvKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.Skip(1))
        {
            token.ThrowIfCancellationRequested();
            if (row.Fields.Length == 1 && row.Fields[0].Value == "") continue;
            if (row.Fields.Length != header.Length) throw new InvalidDataException("游戏语言表列数不一致。");
            var key = row.Fields[layout.Key].Value;
            csvKeys.Add(key);
            if (ambiguous.Contains(row.Fields)) continue;
            var value = row.Fields[layout.From].Value;
            if (value.Length > 12000 || key.Length > 512) continue;
            // Match the Godot CSV importer's escaping, not CSV spelling.
            var text = TextIdentity.Canonicalize(Regex.Replace(value, @"\\[nrt""\\]", m => m.Value[1] switch
            {
                'n' => "\n", 'r' => "\r", 't' => "\t", _ => m.Value[1].ToString()
            }));
            if (!GodotLaunchText.Translatable(text)) continue;
            var scene = StoryScene.Match(key);
            var source = scene.Success ? "text.csv#" + scene.Groups[1].Value : "text.csv#ui";
            if (scene.Success) scenes.TryAdd(source, scenes.Count + 1);
            entries.Add(new(scene.Success ? "dialogue" : "ui", text, context, source, key)
            {
                StoryChapter = scenes.GetValueOrDefault(source), StorySequence = entries.Count + 1
            });
        }
        if (supplemental != null)
        {
            foreach (var (key, value) in supplemental)
            {
                token.ThrowIfCancellationRequested();
                var text = TextIdentity.Canonicalize(value);
                if (csvKeys.Contains(key) || !GodotLaunchText.Translatable(text)) continue;
                entries.Add(new("ui", text, context, "data/sylva_tree.json", key) { StorySequence = entries.Count + 1 });
            }
        }
        return entries;
    }
}

internal sealed partial class TranslationCoordinator
{
    internal StaticAdapterCatalog? AdapterCatalog { get; init; }

    private bool TryAdapterDraft(string kind, string context, string text, out CachedTranslation cached)
    {
        cached = default;
        if (AdapterCatalog is not { } adapter || !adapter.Accepts(kind, context)) return false;
        // Keep the bridge's original reply key and never copy a draft over
        // a curated scene. Only exact original text in this version may match.
        if (adapter.Engine == GameEngineKind.Godot && kind == "dialogue"
            && _cache.TryGetEntry(_settings.SourceLanguage, _settings.TargetLanguage, "dialogue", adapter.Context, text, out cached))
            return true;
        return _cache.TryGetEntry(_settings.SourceLanguage, _settings.TargetLanguage, "ui", adapter.Context, text, out cached);
    }
}
