using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using static TranslatorLab.App.UpdateProtocol;

namespace TranslatorLab.App;

internal static partial class Migration
{
    internal const string MapPin170 = "c61386672b2b100f40f11a0ae052e7e32e43db5c0e5b19dcac06dedede3b24fd";
    const string DataPin170 = "64d830799f3b5e841cb6e19f7bacf4cb050fcbd03d926697b53fe7beae36654d";
    const string IndexPin170 = "2543521ce51a45a7b694a004981144d5f5888688a9f388d9d4a5687a70261eea";

    private static Stream Payload(string name) =>
        typeof(Migration).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);

    private static (byte[] Bytes, RecoveryMap Map) ReadPlan()
    {
        using var source = Payload("repair.json");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        var signed = buffer.ToArray();
        if (RecoveryMap.Digest(signed) != MapPin170) throw new InvalidDataException("repair.json");
        var map = RecoveryMap.Read(signed);
        if (map.Version != "1.4.170" || map.Files.Length != 686 || map.Edges.Length != 0 || map.Retired.Count != 13 ||
            map.Files.Single(f => f.Path == Checksums).Hash != IndexPin170)
            throw new InvalidDataException("1.4.170");
        return (signed, map);
    }

    private static void VerifyData(Stream data)
    {
        if (!data.CanSeek || Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() != DataPin170)
            throw new InvalidDataException("repair.bin");
    }

    // No file I/O against an installation, no network and no changes.
    internal static int SelfTest()
    {
        try
        {
            var (_, map) = ReadPlan();
            using var data = Payload("repair.bin");
            VerifyData(data);
            foreach (var row in map.Files.Where(f => !f.Zip))
            {
                data.Position = row.Offset;
                using var inflated = new DeflateStream(data, CompressionMode.Decompress, true);
                if (Convert.ToHexString(SHA256.HashData(inflated)).ToLowerInvariant() != row.Hash) return 2;
            }
            return 0;
        }
        catch { return 1; }
    }

    private static void RequireClosed(string root)
    {
        foreach (var name in new[] { "TranslatorLab.App", "TranslatorLAB", "TranslatorLab.Updater",
                    "TranslatorLab.Captions", "TranslatorLab.BrowserHost", "TranslatorLab.Diagnostics",
                    "EnCn.LiveTranslator", "EnCn.LiveTranslator.App", "EnCn.LiveTranslator.BrowserHost", "EnCn.LiveTranslator.Diagnostics" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    string? location;
                    try { location = process.MainModule?.FileName; }
                    catch (InvalidOperationException) { continue; }
                    catch (System.ComponentModel.Win32Exception) { location = null; }
                    if (location == null || location.StartsWith(Path.TrimEndingDirectorySeparator(root) +
                        Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new IOException(Text("请先保存工作并退出翻译器和相关窗口，再重试。", "請先儲存工作並結束翻譯器和相關視窗，再重試。",
                            "Save your work and exit TranslatorLAB and its helper windows before retrying.") + "\n" + name);
                }
            }
        }
    }

    private static void ExpandFile(Stream data, RepairFile row, string destination, CancellationToken token)
    {
        if (row.Zip || row.Offset > data.Length - row.Size) throw new InvalidDataException(row.Path);
        data.Position = row.Offset;
        using var input = new DeflateStream(data, CompressionMode.Decompress, true);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[131072];
        while (output.Position < row.Length)
        {
            token.ThrowIfCancellationRequested();
            int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, row.Length - output.Position));
            if (count == 0) throw new EndOfStreamException(row.Path);
            output.Write(buffer, 0, count);
        }
        if (input.ReadByte() != -1) throw new InvalidDataException(row.Path);
        output.Flush(true);
    }

    private static FileStream TakeLock(string root)
    {
        try
        {
            return new FileStream(Path.Combine(root, ".update.lock"), FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException e)
        {
            throw new IOException(Text("有其他更新正在进行，或安装目录无法写入。请关闭旧程序后重试。",
                "有其他更新正在進行，或安裝目錄無法寫入。請關閉舊程式後重試。",
                "Another update is in progress or the folder is not writable. Close the old app and retry."), e);
        }
    }

    internal static string Apply(string path, IProgress<Step> progress, CancellationToken token, Func<bool>? healthCheck = null)
    {
        token.ThrowIfCancellationRequested();
        var selection = Inspect(path);
        string root = selection.Root;
        RequireClosed(root);
        using var lease = TakeLock(root);
        var old = Inspect(root);
        if (old.Version != selection.Version || old.Pending != selection.Pending)
            throw new IOException(Text("安装状态已更改，请重新选择。","安裝狀態已變更，請重新選擇。","The installation changed. Select it again."));
        if (old.Pending)
        {
            progress.Report(new Step(Text("正在恢复上次中断前的程序文件","正在還原上次中斷前的程式檔案","Restoring the interrupted installation"), 45, true));
            return RecoveryInstall.RestoreMigration(root);
        }
        if (old.Version == "1.4.170") return string.Empty;

        var checking = Text("正在校验旧版程序和升级文件","正在驗證舊版程式和升級檔案","Verifying your installation and update");
        progress.Report(new Step(checking, 1));
        var (signed, map) = ReadPlan();
        using var data = Payload("repair.bin");
        VerifyData(data);
        var changed = new List<RepairFile>();
        var approved = map.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var modified = Text("旧版文件已改动或缺失，已停止以保护本地内容。请改用完整包安装。",
            "舊版檔案已變更或遺失，已停止以保護本機內容。請改用完整包安裝。",
            "A program file is modified or missing. Use the full ZIP in a new folder to preserve local changes.");
        int last = 0;
        foreach (var row in map.Files)
        {
            token.ThrowIfCancellationRequested();
            var target = RecoveryMap.Managed(root, row.Path);
            var actual = RecoveryInstall.Existing(target, row.Path);
            var expected = old.Hashes.GetValueOrDefault(row.Path);
            if (actual != expected || Directory.Exists(target)) throw new IOException(modified + "\n" + row.Path);
            if (actual != row.Hash)
            {
                if (row.Zip) throw new IOException(modified + "\n" + row.Path);
                changed.Add(row);
            }
            last++;
            if (last % 20 == 0) progress.Report(new Step(checking, 3 + last * 33 / map.Files.Length));
        }
        // A version can have extra licensing files. Never remove them or enumerate user data.
        long required = changed.Sum(x => x.Length) + 160L * 1024 * 1024;
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < required)
            throw new IOException(Text("磁盘空间不足。请至少预留 512 MB。","磁碟空間不足。請至少保留 512 MB。",
                "Insufficient space. Free at least 512 MB on the installation drive."));
        token.ThrowIfCancellationRequested();
        var work = Path.Combine(root, ".update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        bool committing = false;
        var created = new List<string>();
        string NewFile(string name)
        {
            var file = Safe(work, name);
            created.Add(file);
            return file;
        }
        try
        {
            var staging = Text("正在准备离线升级文件","正在準備離線升級檔案","Preparing the offline upgrade");
            var staged = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var actions = new List<DeltaFile>();
            File.WriteAllBytes(NewFile(RecoveryMap.FileName), signed);
            foreach (var row in changed.OrderByDescending(f => f.Path == "app/TranslatorLab.Updater.dll"))
            {
                token.ThrowIfCancellationRequested();
                progress.Report(new Step(staging, 37 + 32 * actions.Count / changed.Count));
                var temp = NewFile(actions.Count + ".new");
                ExpandFile(data, row, temp, token);
                if (Hash(temp) != row.Hash) throw new InvalidDataException(row.Path);
                staged.Add(row.Path, temp);
                actions.Add(new DeltaFile(row.Path, old.Hashes.GetValueOrDefault(row.Path), row.Hash, row.Length));
            }
            // Retire only the signed, unchanged 131 binaries with superseded names.
            // Previously released licenses and user files are never retired.
            if (old.Version == "1.4.131")
            {
                foreach (var (name, hashes) in map.Retired)
                {
                    var expected = old.Hashes[name];
                    if (!hashes.Contains(expected) || RecoveryInstall.Existing(RecoveryMap.Managed(root, name)) != expected)
                        throw new IOException(modified + "\n" + name);
                    actions.Add(new DeltaFile(name, expected, null, 0));
                }
            }
            File.WriteAllBytes(NewFile("changes.json"), JsonSerializer.SerializeToUtf8Bytes(actions));
            // Also supply the normal launcher's independently verified recovery helper.
            string Helper(string name)
            {
                token.ThrowIfCancellationRequested();
                var rel = "app/" + name;
                string from = staged.TryGetValue(rel, out var temp) ? temp : Safe(root, rel);
                var to = NewFile(name);
                File.Copy(from, to);
                if (Hash(to) != approved[rel].Hash) throw new InvalidDataException(name);
                return to;
            }
            foreach (var line in File.ReadLines(Helper("Updater.files")).Where(x => x.Length > 0))
            {
                string name = line[66..];
                if (name != Path.GetFileName(name) || approved["app/" + name].Hash != line[..64])
                    throw new InvalidDataException(name);
                Helper(name);
            }
            RequireClosed(root);
            token.ThrowIfCancellationRequested();
            var replacing = Text("正在备份并替换程序文件，请勿关闭","正在備份並替換程式檔案，請勿關閉",
                "Backing up and replacing program files. Keep this window open.");
            progress.Report(new Step(replacing, 73, true));
            committing = true;
            RecoveryInstall.Commit(root, work, () =>
            {
                progress.Report(new Step(Text("正在复核新版文件","正在複核新版檔案","Verifying installed files"), 92, true));
                foreach (var row in map.Files)
                    if (Hash(RecoveryMap.Managed(root, row.Path)) != row.Hash) return false;
                return healthCheck?.Invoke() ?? true;
            });
            return work;
        }
        finally
        {
            // Retain backups and every recovery record after commit has started.
            if (!committing)
            {
                try
                {
                    foreach (var f in created) File.Delete(Safe(work, Path.GetFileName(f)));
                    Directory.Delete(work, false);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
