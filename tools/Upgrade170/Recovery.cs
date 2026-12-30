using System.Text.Json;
using static TranslatorLab.App.UpdateProtocol;

namespace TranslatorLab.App;

// Across the signing boundary an old recovery host cannot authenticate the
// new map. This independent host can undo its own interrupted transaction.
internal static partial class RecoveryInstall
{
    internal static string RestoreMigration(string root)
    {
        var marker = Pending(root);
        var name = File.ReadAllText(marker);
        if (name.Length != 40 || !name.StartsWith(".update-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[8..], "N", out _)) throw new InvalidDataException("update.pending");
        string work = Path.Combine(root, name);
        byte[] raw = File.ReadAllBytes(Safe(work, RecoveryMap.FileName));
        if (RecoveryMap.Digest(raw) != Migration.MapPin170) throw new InvalidDataException("repair.json");
        var map = RecoveryMap.Read(raw);
        var targets = map.Files.ToDictionary(f => f.Path, f => f.Hash);
        var journal = JsonSerializer.Deserialize<Journal>(Seal(File.ReadAllBytes(Safe(work, "journal.json")), false))
            ?? throw new InvalidDataException("journal");
        if (!StringComparer.OrdinalIgnoreCase.Equals(journal.Folder, Path.GetFullPath(work)) ||
            journal.Rows.Length is < 1 or > 700) throw new InvalidDataException("journal");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in journal.Rows)
        {
            bool validTarget = a.After == null
                ? a.Before != null && map.Retired.TryGetValue(a.Name, out var hashes) && hashes.Contains(a.Before)
                : RecoveryMap.ValidHash(a.After) && targets.GetValueOrDefault(a.Name) == a.After;
            if (!seen.Add(a.Name) ||
                (a.Name == Ownership ? a.Stage != "owned.new" || a.After == null || a.Before == null :
                    !validTarget ||
                    !System.Text.RegularExpressions.Regex.IsMatch(a.Stage, @"\A[0-9]{1,3}\.new\z")))
                throw new InvalidDataException("journal");
            var current = Existing(Safe(root, a.Name));
            if (current == a.Before) continue;
            if (current != a.After || (a.Before != null && Existing(Safe(work, a.Stage + ".bak")) != a.Before))
                throw new IOException(Migration.Text("文件在中断后被改动，已保留备份。","檔案在中斷後被修改，已保留備份。",
                    "A file changed after interruption. Backups retained.") + "\n" + a.Name);
        }
        foreach (var a in journal.Rows.Reverse()) Restore(root, work, a, interrupted: true);
        File.Delete(marker);
        return work;
    }
}
