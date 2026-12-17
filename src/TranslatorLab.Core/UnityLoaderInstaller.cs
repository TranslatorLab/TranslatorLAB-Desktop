using System.Security.Cryptography;

namespace TranslatorLab.App;

internal sealed class UnityLoaderInstaller
{
    internal const string PluginName = "TranslatorLab.UnityPlugin.dll";

    private static readonly IReadOnlyDictionary<string, string> PreviousCoreHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["0Harmony.dll"] = "1a21cc03424fc82c3dd1346905d16494536b9595ae4162228d99fb7c285c1031",
        ["0Harmony20.dll"] = "553f73c1beba0f0401612820e2c5ba44bed2e1ec4db96596daea8b4766477070",
        ["BepInEx.dll"] = "9fe4a88d4f949fcdb3222a05c1902fec94f99655501e5eb60408543492ce9884",
        ["BepInEx.Harmony.dll"] = "05d5a58c532dcd7e95bcc0835243b133c56954b11847f818c105e5b842e4ade3",
        ["BepInEx.Preloader.dll"] = "9ab1376bb0d4ca87b6b63d493d3ffd5f025e94ac401d47243f0e46fd771909bd",
        ["HarmonyXInterop.dll"] = "c5f3c4f55e80f463b68ae61f63f01cbec2d1fa03153c6d16eeed8233708e6a3f",
        ["Mono.Cecil.dll"] = "7ae470288fff4a402899c254d0a76cefef55877f5c54f96e83c797cc5bb6e2f6",
        ["Mono.Cecil.Mdb.dll"] = "5896d1898f616701fff18f3b2c71e6b844d2390ef9f41e1c5fccce8cb27c698e",
        ["Mono.Cecil.Pdb.dll"] = "174db44a067f58561510af746f3caeb032037762c57a31c8d9ee32db25174984",
        ["Mono.Cecil.Rocks.dll"] = "54ac539fb5ddc8b44c0e9acd0fcb7324f89d1a072edf8ebc1b06dd691e3d3927",
        ["MonoMod.RuntimeDetour.dll"] = "40e49bb314391cd7bddc2644f8553eeba92c194b940836b103df16955c464e0c",
        ["MonoMod.Utils.dll"] = "9d1495f147ac93c4f81f84538c1a326e8f8a6aefc78d6289d798f3ce1162c5e9",
    };

    internal static IEnumerable<string> ExportFiles(bool withLoader)
    {
        yield return "BepInEx/plugins/"+PluginName;
        if(!withLoader)yield break;
        foreach(var name in new[]{".doorstop_version","doorstop_config.ini","winhttp.dll","LICENSE-BepInEx.txt","PROVENANCE.md"})
            yield return name;
        foreach(var name in PreviousCoreHashes.Keys)yield return "BepInEx/core/"+name;
    }

    public void Install(string gameRoot, string? payloadRoot = null)
    {
        var sourceRoot = payloadRoot ?? PackagePaths.ResolveResourceDirectory("unity-loader");
        var sourcePlugin = Path.Combine(sourceRoot, "BepInEx", "plugins", PluginName);
        var sourceCore = Path.Combine(sourceRoot, "BepInEx", "core", "BepInEx.dll");
        if (!File.Exists(sourcePlugin) || !File.Exists(sourceCore))
        {
            throw new InvalidOperationException("程序输出目录缺少 Unity Mono 翻译桥或 BepInEx 运行库。");
        }

        var targetBepInEx = Path.Combine(gameRoot, "BepInEx");
        var targetCore = Path.Combine(targetBepInEx, "core", "BepInEx.dll");
        var existingInstall = File.Exists(targetCore);
        if (!existingInstall)
        {
            if (Directory.Exists(targetBepInEx))
            {
                throw new InvalidOperationException("游戏目录存在不完整或未知的 BepInEx 文件夹，未自动覆盖。");
            }

            foreach (var name in new[] { "winhttp.dll", "doorstop_config.ini", ".doorstop_version" })
            {
                if (File.Exists(Path.Combine(gameRoot, name)))
                {
                    throw new InvalidOperationException($"游戏目录已有 {name}，可能属于其他加载器，未自动覆盖。");
                }
            }

            CopyFreshRuntime(sourceRoot, gameRoot);
        }
        else
        {
            UpgradeKnownTranslatorRuntime(sourceRoot, gameRoot);
        }

        var targetPluginDirectory = Path.Combine(targetBepInEx, "plugins");
        Directory.CreateDirectory(targetPluginDirectory);
        var previousPlugin=Path.Combine(targetPluginDirectory,"EnCn.LiveTranslator.UnityPlugin.dll");
        CopyIfDifferent(sourcePlugin, File.Exists(previousPlugin) ? previousPlugin : Path.Combine(targetPluginDirectory, PluginName));
    }

    private static void CopyFreshRuntime(string sourceRoot, string gameRoot)
    {
        // Validate the entire root payload before creating a partial installation.
        foreach (var name in new[] { ".doorstop_version", "doorstop_config.ini", "winhttp.dll" })
            if (!File.Exists(Path.Combine(sourceRoot, name)))
                throw new InvalidOperationException($"Unity 加载器缺少 {name}。");

        foreach (var name in new[] { ".doorstop_version", "doorstop_config.ini", "winhttp.dll" })
        {
            var source = Path.Combine(sourceRoot, name);
            if (!File.Exists(source))
            {
                throw new InvalidOperationException($"Unity 加载器缺少 {name}。");
            }

            File.Copy(source, Path.Combine(gameRoot, name), overwrite: false);
        }

        var sourceCoreDirectory = Path.Combine(sourceRoot, "BepInEx", "core");
        var targetCoreDirectory = Path.Combine(gameRoot, "BepInEx", "core");
        Directory.CreateDirectory(targetCoreDirectory);
        foreach (var source in Directory.EnumerateFiles(sourceCoreDirectory, "*.dll", SearchOption.TopDirectoryOnly))
        {
            File.Copy(source, Path.Combine(targetCoreDirectory, Path.GetFileName(source)), overwrite: false);
        }
    }

    internal static bool IsKnownPreviousCore(Func<string, string?> hash) =>
        PreviousCoreHashes.All(pair => string.Equals(hash(pair.Key), pair.Value, StringComparison.OrdinalIgnoreCase));

    private static string? HashFile(string path) => File.Exists(path)
        ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant() : null;

    private static void UpgradeKnownTranslatorRuntime(string sourceRoot, string gameRoot)
    {
        if (!File.Exists(Path.Combine(gameRoot, "BepInEx", "plugins", PluginName)) && !File.Exists(Path.Combine(gameRoot,"BepInEx","plugins","EnCn.LiveTranslator.UnityPlugin.dll"))
            || HashFile(Path.Combine(gameRoot, ".doorstop_version")) != "84fa42545c0993edf8a5559d2a0772260f85f4a7ed29ec75e6590be64ed98067"
            || HashFile(Path.Combine(gameRoot, "winhttp.dll")) != "93406d0a02e7c164b89828cbfe3b289930a112d2eca50bd4a52e72ece169e6a8"
            || !IsKnownPreviousCore(name => HashFile(Path.Combine(gameRoot, "BepInEx", "core", name)))) return;

        // Only the exact runtime shipped by previous translator builds is owned.
        // Keep third-party loaders, custom configs and unrelated plugins intact.
        var paths = new[] { ".doorstop_version", "winhttp.dll" }
            .Concat(PreviousCoreHashes.Keys.Select(name => Path.Combine("BepInEx", "core", name))).ToArray();
        foreach (var path in paths)
            if (!File.Exists(Path.Combine(sourceRoot, path)))
                throw new InvalidOperationException($"Unity 加载器升级包缺少 {path}。");
        var changed = paths.Where(path => HashFile(Path.Combine(sourceRoot, path)) != HashFile(Path.Combine(gameRoot, path))).ToArray();
        if (changed.Length == 0) return;
        var backup = Path.Combine(gameRoot, "BepInEx", "LiveTranslator-runtime-backups", Guid.NewGuid().ToString("N"));
        foreach (var path in changed)
        {
            var saved = Path.Combine(backup, path);
            Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
            File.Copy(Path.Combine(gameRoot, path), saved, overwrite: false);
        }
        try
        {
            foreach (var path in changed)
                File.Copy(Path.Combine(sourceRoot, path), Path.Combine(gameRoot, path), overwrite: true);
        }
        catch
        {
            foreach (var path in changed)
                File.Copy(Path.Combine(backup, path), Path.Combine(gameRoot, path), overwrite: true);
            throw;
        }
    }

    private static void CopyIfDifferent(string source, string target)
    {
        var sourceBytes = File.ReadAllBytes(source);
        if (File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(sourceBytes))
        {
            return;
        }

        File.Copy(source, target, overwrite: true);
    }
}
