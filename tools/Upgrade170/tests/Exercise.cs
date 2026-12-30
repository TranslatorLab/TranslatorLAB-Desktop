using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace TranslatorLab.App;

internal static class Exercise
{
    private const string Index = "diagnostics/SHA256SUMS.txt";
    private const string Ownership = "diagnostics/current-owned-files.json";
    private const string Launcher = "TranslatorLAB.exe";
    private const string Marker = "diagnostics/update.pending";
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    // Synchronous reporting makes the assertions independent of a GUI message loop.
    private sealed class Reports : IProgress<Step>
    {
        public int Count;
        public bool Committing;
        public bool HasMessage;
        public double LastPercent;

        public void Report(Step step)
        {
            Count++;
            Committing |= step.Committing;
            HasMessage |= !string.IsNullOrWhiteSpace(step.Text);
            LastPercent = Convert.ToDouble(step.Percent, CultureInfo.InvariantCulture);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException("Exercise failed: " + message);
    }

    private static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool Within(string root, string path) =>
        IgnoreCase.Equals(root, path) || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string Folder(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        Require(!string.IsNullOrWhiteSpace(path) && Directory.GetParent(full) != null, "expected a non-root directory");
        for (DirectoryInfo? dir = new(full); dir != null; dir = dir.Parent)
            if (dir.Exists) Require(!dir.Attributes.HasFlag(FileAttributes.ReparsePoint), "linked directory");
        return full;
    }

    private static string FileAt(string root, string relative)
    {
        Require(!string.IsNullOrWhiteSpace(relative) && !Path.IsPathRooted(relative) &&
                !relative.Contains(':') && !relative.Contains('\\'), "invalid relative path");
        var full = root;
        foreach (var part in relative.Split('/'))
        {
            Require(part is not ("" or "." or "..") && part == part.TrimEnd('.', ' '), "unsafe path component");
            full = Path.Combine(full, part);
            if (Directory.Exists(full) || File.Exists(full))
                Require(!File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint), "linked item");
        }
        Require(Within(root, Path.GetFullPath(full)), "path escaped root");
        return full;
    }

    private static Dictionary<string,string> Inventory(string root)
    {
        var hashes = new Dictionary<string,string>(IgnoreCase);
        var file = FileAt(root, Index);
        foreach (var row in File.ReadLines(file, Encoding.UTF8))
        {
            Require(row.Length > 66 && row[64..66] == "  " && row[..64].All(Uri.IsHexDigit), "index format");
            var name = row[66..];
            Require(!name.StartsWith("Library/", StringComparison.OrdinalIgnoreCase) &&
                    !IgnoreCase.Equals(name, Ownership) && !name.StartsWith('.') &&
                    !name.StartsWith("resources/dlss5/runtime/", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".part", StringComparison.OrdinalIgnoreCase), "user data in reference package");
            Require(File.Exists(FileAt(root,name)), "missing input file " + name);
            hashes.Add(name, row[..64].ToUpperInvariant());
        }
        hashes.Add(Index, Hash(file));
        Require(hashes.ContainsKey("diagnostics/release.sig") && (hashes.ContainsKey(Launcher) || hashes.ContainsKey("EnCn.LiveTranslator.exe")) &&
                hashes.ContainsKey("package-layout.json"), "expected signed standard package");
        return hashes;
    }

    private static string VersionOf(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(FileAt(path, "package-layout.json")));
        var layout = doc.RootElement;
        Require(layout.GetProperty("distribution").GetString() == "standard", "expected a standard package");
        return layout.GetProperty("version").GetString()!;
    }

    private static void ConfirmFiles(string root, Dictionary<string,string> hashes)
    {
        foreach (var (name, h) in hashes)
            Require(Hash(FileAt(root,name)) == h, "content mismatch " + name);
    }

    private static void ConfirmOwnership(string root, Dictionary<string,string> hashes, bool expected)
    {
        string file = FileAt(root, Ownership);
        Require(File.Exists(file) == expected, "ownership presence");
        if (!expected) return;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        Require(doc.RootElement.GetProperty("schemaVersion").GetInt32() == 1, "ownership schema");
        var remaining = new Dictionary<string,string>(hashes, IgnoreCase);
        foreach (var item in doc.RootElement.GetProperty("files").EnumerateArray())
        {
            string name = item.GetProperty("path").GetString()!.Replace('\\', '/');
            Require(remaining.Remove(name, out string? h) && IgnoreCase.Equals(h,item.GetProperty("sha256").GetString()),
                    "ownership mismatch " + name);
        }
        Require(remaining.Count == 0, "incomplete ownership");
    }

    private static Dictionary<string,string> Seed(string root)
    {
        var hashes = new Dictionary<string,string>(IgnoreCase);
        string[] names = {
            "Library/Index/example.json",
            "Library/Games/example/Versions/test/translations.json",
            "Library/Games/example/Versions/test/translation-timeline.jsonl",
            "Library/Games/example/Versions/test/runtime/game/saves/slot.save",
            "resources/offline/runtime/models/hy-mt3/测试 模型.gguf",
            "resources/offline/runtime/models/custom/partial.gguf.part",
            "resources/dlss5/runtime/test-data/keep.bin",
            "resources/dlss5/runtime/runtime-manifest.json",
            "tools/edge-local-translator/test-profile/preferences.json",
            "diagnostics/用户报告/保留.txt",
            "原有自定义文件.txt"
        };
        foreach (var name in names)
        {
            var p = FileAt(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            using (var f = new FileStream(p,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                JsonSerializer.Serialize(f,new { fixture = "保留 " + name, id = Guid.NewGuid() });
            hashes[name] = Hash(p);
        }
        return hashes;
    }

    private static void InspectReady(string root, string version)
    {
        var install = Migration.Inspect(root);
        Require(IgnoreCase.Equals(Path.GetFullPath(install.Root), root), "incorrect installation root");
        string value = install.Version.TrimStart('v','V');
        Require(value == version || value == version + ".0", "wrong inspected version " + value);
        Require(!install.Pending && !File.Exists(FileAt(root,Marker)), "unexpected pending transaction");
    }

    private static Exception Rejected(string operation, Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is not (NullReferenceException or IndexOutOfRangeException or OutOfMemoryException))
        {
            Console.WriteLine("PASS {0} [{1}]",operation,ex.GetType().Name);
            return ex;
        }
        throw new InvalidDataException("Expected rejection: " + operation);
    }

    private static void Alter(string path, Func<byte[],byte[]> edit, Action check)
    {
        byte[] original = File.ReadAllBytes(path);
        var modified = edit((byte[])original.Clone());
        File.WriteAllBytes(path,modified);
        try
        {
            check();
            Require(File.ReadAllBytes(path).SequenceEqual(modified), "a rejected migration overwrote edited bytes");
        }
        finally { File.WriteAllBytes(path,original); }
    }

    private static void ConfirmBackup(string folder, string root, Dictionary<string,string> before,
                                      Dictionary<string,string> after)
    {
        Require(Directory.Exists(folder), "no backup folder");
        var backups = Directory.EnumerateFiles(folder, "*.bak", new EnumerationOptions {
            RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
        }).ToArray();
        Require(backups.Length > 0, "no backup files");
        var stored = backups.Select(Hash).ToHashSet(IgnoreCase);
        int replaced = 0;
        foreach (var (name,old) in before)
        {
            if (after.TryGetValue(name,out var expected) ? old==expected : File.Exists(FileAt(root,name))) continue;
            Require(stored.Contains(old), "original missing from backup " + name);
            replaced++;
        }
        Require(replaced > 0, "no actual replacement");
        Console.WriteLine("PASS retained backup, {0} originals, {1} backup files",replaced,backups.Length);
    }

    private static (long bytes, long ticks) Stat(string file)
    {
        var info = new FileInfo(file);
        return (info.Length,info.LastWriteTimeUtc.Ticks);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            Require(args.Length==3,"arguments: signed-old signed-new empty-sandbox");
            var old = Folder(args[0]);
            var updated = Folder(args[1]);
            var sandbox = Folder(args[2]);
            foreach (var input in new[]{old,updated})
                Require(!Within(input,sandbox) && !Within(sandbox,input), "sandbox and reference package overlap");
            Require(!Directory.Exists(sandbox) || !Directory.EnumerateFileSystemEntries(sandbox).Any(),
                    "test directory must be empty");
            string version = VersionOf(old);
            Require(Version.Parse(version)<new Version(1,4,170) && VersionOf(updated)=="1.4.170","wrong versions");
            var before = Inventory(old);
            string oldLauncher = version=="1.4.131" ? "EnCn.LiveTranslator.exe" : Launcher;
            var after = Inventory(updated);
            Require(after.Count==686,"unexpected target file count");
            bool owned = version=="1.4.169";
            Directory.CreateDirectory(sandbox);
            string root = Path.Combine(sandbox,"升级 测试 中文 "+version);
            Require(!Directory.Exists(root) && !File.Exists(root), "fixture exists");
            Directory.CreateDirectory(root);
            foreach (var name in before.Keys)
            {
                string copy = FileAt(root,name);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(FileAt(old,name),copy,false);
            }
            string ownership = FileAt(root, Ownership);
            if (owned)
            {
                var entries = before.Select(p=>new { path=p.Key.Replace('/','\\'), sha256=p.Value }).ToArray();
                using var file = new FileStream(ownership,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                JsonSerializer.Serialize(file,new { schemaVersion=1, updatedAt=DateTime.UtcNow, files=entries });
            }
            string? originalOwner = owned ? Hash(ownership) : null;
            var markers = Seed(root);
            InspectReady(root,version);
            Console.WriteLine("PASS isolated input {0}, files {1}, ownership {2}",version,before.Count,owned);

            void Unchanged()
            {
                foreach (var name in new[]{Index,oldLauncher,"package-layout.json","update-url.txt"})
                    Require(Hash(FileAt(root,name))==before[name],"unexpected write "+name);
                Require((File.Exists(ownership) ? Hash(ownership) : null)==originalOwner,"ownership unexpectedly changed");
                Require(!File.Exists(FileAt(root,Marker)), "mixed installation state");
                ConfirmFiles(root,markers);
            }

            void Denied(string title,CancellationToken token=default)
            {
                var report = new Reports();
                int invoked = 0;
                var ex = Rejected(title,()=>Migration.Apply(root,report,token,()=>{ invoked++; return false; }));
                Require(invoked==0, title+" reached health check");
                if (token.IsCancellationRequested) Require(ex is OperationCanceledException, "cancellation was not propagated");
            }

            string idx=FileAt(root,Index);
            Alter(idx, _=>Encoding.UTF8.GetBytes("invalid index\n"),
                  ()=>Rejected("malformed index",()=>Migration.Inspect(root)));
            Alter(idx, b=>{b[0]=b[0]==(byte)'0' ? (byte)'1' : (byte)'0';return b;},
                  ()=>Rejected("untrusted index",()=>Migration.Inspect(root)));
            Unchanged();
            using (var held=new FileStream(FileAt(root,".update.lock"),FileMode.CreateNew,FileAccess.ReadWrite,
                                           FileShare.None,1,FileOptions.DeleteOnClose))
                Denied("exclusive lock");
            using (var cancel=new CancellationTokenSource())
            {
                cancel.Cancel();
                Denied("pre-cancelled",cancel.Token);
            }
            Alter(FileAt(root,"CHANGELOG.md"), b=>{b[0]^=1;return b;},()=>Denied("modified managed file"));
            Unchanged();

            var rollback = new Reports();
            int calls=0;
            bool reachedNew=false;
            Rejected("forced health failure",()=>Migration.Apply(root,rollback,CancellationToken.None,()=>{
                calls++;
                reachedNew = Hash(idx)==after[Index] && Hash(FileAt(root,Launcher))==after[Launcher];
                return false;
            }));
            Require(calls==1 && reachedNew && rollback.Committing,"rollback must follow a real commit");
            Unchanged();
            InspectReady(root,version);
            ConfirmFiles(root,before);
            foreach (var added in after.Keys.Except(before.Keys,IgnoreCase))
                Require(!File.Exists(FileAt(root,added)), "rollback left new file "+added);
            Console.WriteLine("PASS rollback, verified {0} original files and {1} sentinels",before.Count,markers.Count);

            var progress = new Reports();
            calls=0;
            string backup = Migration.Apply(root,progress,CancellationToken.None,()=>{
                calls++;
                return Hash(idx)==after[Index] && Hash(FileAt(root,Launcher))==after[Launcher];
            });
            Require(calls==1 && progress.Committing && progress.Count>0 && progress.HasMessage, "missing health or progress callback");
            Require(!string.IsNullOrWhiteSpace(backup) && Within(sandbox,Folder(backup)), "backup outside sandbox");
            InspectReady(root,"1.4.170");
            ConfirmOwnership(root,after,owned);
            ConfirmFiles(root,markers);
            ConfirmBackup(backup,root,before,after);
            Console.WriteLine("PASS upgrade {0} -> 1.4.170, reports {1}, last {2}%",version,progress.Count,progress.LastPercent);

            // Verify every target hash once, after checking that the second invocation does not rewrite files.
            var stamps = after.Keys.Concat(markers.Keys).ToDictionary(p=>p,p=>Stat(FileAt(root,p)),IgnoreCase);
            var backupStamps = Directory.EnumerateFiles(backup,"*.bak",SearchOption.AllDirectories).ToDictionary(p=>p,Stat);
            string? ownerHash=owned ? Hash(ownership) : null;
            int repeated=0;
            string rerun = Migration.Apply(root,new Reports(),CancellationToken.None,()=>{ repeated++;return false; });
            Require(rerun=="" && repeated==0,"second invocation should be a no-op");
            foreach(var (name,stamp) in stamps)
                Require(stamp==Stat(FileAt(root,name)),"second run replaced "+name);
            foreach(var (file,stamp) in backupStamps)
                Require(stamp==Stat(file),"second run changed previous backup");
            Require((File.Exists(ownership)?Hash(ownership):null)==ownerHash,"second run changed ownership");
            ConfirmFiles(root,after);
            ConfirmFiles(root,markers);
            Require(!File.Exists(FileAt(root,Marker)),"pending marker remains");
            Console.WriteLine("PASS idempotence, verified {0} release files and {1} sentinels",after.Count,markers.Count);
            // Simulate power loss immediately before the pending marker is cleared.
            File.WriteAllText(FileAt(root,Marker), Path.GetFileName(backup), Encoding.ASCII);
            Require(Migration.Inspect(root).Pending, "missing interruption");
            string restored = Migration.Apply(root,new Reports(),CancellationToken.None);
            Require(IgnoreCase.Equals(backup, restored),"wrong journal restored");
            InspectReady(root,version);
            Unchanged();
            ConfirmFiles(root,before);
            Console.WriteLine("PASS interruption recovery, original files, data and ownership restored");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
