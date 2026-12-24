using System.Text;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed record RenPyLanguageEvidence(string Name, int SourceFiles, int CompiledFiles,
    int ChineseSourceFiles, bool Managed);

/// <summary>Read-only hints; the running engine verifies actual native TL entries.</summary>
internal static class RenPyLanguageInventory
{
    internal static IReadOnlyList<RenPyLanguageEvidence> Read(string gameDirectory, CancellationToken cancellationToken = default)
    {
        var paths = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        bool Include(string name)
        {
            if(name.StartsWith("game/",StringComparison.OrdinalIgnoreCase)) name=name[5..];
            var parts = name.Replace('\\', '/').Split('/');
            return parts.Length >= 3 && parts[0].Equals("tl", StringComparison.OrdinalIgnoreCase)
                && Regex.IsMatch(parts[1], @"\A[A-Za-z_][A-Za-z0-9_]*\z")
                && (name.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase));
        }
        foreach (var archive in Directory.EnumerateFiles(gameDirectory, "*.rpa").Order(StringComparer.Ordinal))
            foreach (var file in GameTextCatalogScanner.ReadRenPySourceArchiveFiles(archive, Include, cancellationToken))
            {
                var name=file.Key.Replace('\\','/');
                paths[name.StartsWith("game/",StringComparison.OrdinalIgnoreCase) ? name[5..] : name] = file.Value;
            }
        var tl = Path.Combine(gameDirectory, "tl");
        if (Directory.Exists(tl))
            foreach (var path in GameTextCatalogScanner.EnumerateFiles(tl, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(gameDirectory, path).Replace('\\', '/');
                if (!Include(relative)) continue;
                if (new FileInfo(path).Length > 64L * 1024 * 1024) continue;
                paths[relative] = path.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) ? File.ReadAllBytes(path) : null;
            }
        return paths.GroupBy(pair => pair.Key.Split('/')[1], StringComparer.Ordinal)
            .Select(group =>
            {
                var external = group.Where(pair => !IsManagedPath(pair.Key)
                    && (pair.Value is null || !Encoding.UTF8.GetString(pair.Value.AsSpan(0, Math.Min(512, pair.Value.Length))).Replace("# EN-CN Live Translator","# TranslatorLAB",StringComparison.Ordinal).Contains("# TranslatorLAB", StringComparison.Ordinal))).ToArray();
                return new RenPyLanguageEvidence(group.Key, external.Count(pair => pair.Value is not null),
                    external.Count(pair => pair.Value is null),
                    external.Count(pair => pair.Value is not null && Encoding.UTF8.GetString(pair.Value).Any(c => c is >= '\u3400' and <= '\u9fff')),
                    external.Length == 0);
            }).OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
    }

    internal static bool IsManagedPath(string path) => path.Replace('\\', '/').Split('/')
        .Any(part => part.Equals("live_translator", StringComparison.OrdinalIgnoreCase)
            || part.StartsWith("live_translator_", StringComparison.OrdinalIgnoreCase)
            || part.StartsWith("zz_live_translator_", StringComparison.OrdinalIgnoreCase));

    internal static string? SourceHint(IEnumerable<RenPyLanguageEvidence> evidence, string language) => evidence
        .Where(item => !item.Managed && RenPySourceLanguageLayer.LanguageAliases(language).Contains(item.Name))
        .OrderByDescending(item => item.SourceFiles + item.CompiledFiles).ThenBy(item => item.Name, StringComparer.Ordinal)
        .Select(item => item.Name).FirstOrDefault();
}
