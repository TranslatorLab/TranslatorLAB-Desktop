using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class GameLibrary
{
    // This marker outlives both the project list entry and the selected language.
    // The original install, legacy archives, linked installations and saves stay intact.
    private static string ResetMarker(string executable) => Index(executable) + ".fresh";
    internal static bool IsFreshInstallation(string executable)
    {
        var path = ResetMarker(executable);
        Guard(path);
        return File.Exists(path);
    }

    internal sealed class ProjectRemoval : IDisposable
    {
        private readonly string _exe;
        private readonly List<FileStream> _leases = [];
        private readonly List<string> _versions = [];
        private readonly List<string> _files = [];
        private bool _completed;
        private bool _disposed;
        internal bool HasTranslations => _files.Count != 0;

        private static readonly Regex MemoryFile = new(
            @"\Amemory-[a-f0-9]{20}\.json(?:\.sources\.json)?\z", RegexOptions.CultureInvariant);
        private static readonly Regex RepairFile = new(
            @"\Atranslations-[A-Fa-f0-9]{64}\.json\.backup\z", RegexOptions.CultureInvariant);
        private static readonly string[] Repairs =
            ["label-repairs", "language-repairs", "glossary-repairs", "rpgmaker-text-repairs"];

        // Retain the normal startup locks from the initial inspection through confirmation.
        // A stale click can never change from "clear" to "remove project" after the dialog.
        internal ProjectRemoval(string executable)
        {
            _exe = Path.GetFullPath(executable);
            try
            {
                _leases.Add(LockIndex(_exe));
                if (WebGameFiles.IsPage(_exe))
                {
                    // Hold the index lock while checking every language, including
                    // writers which have not saved their first translation yet.
                    foreach(var cache in WebCaches())
                    {
                        Guard(cache+".lock");
                        _leases.Add(new FileStream(cache+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None));
                        if(File.Exists(cache)) _files.Add(cache);
                    }
                    return;
                }
                var binding = Lookup(_exe);
                var key = Key(_exe);
                var libraryId = binding?.Id ?? key;
                if (binding?.Current is { } active && !active.StartsWith(key + "-", StringComparison.Ordinal))
                    throw new InvalidDataException("游戏资料库索引与所选安装不符。");
                var versions = Path.Combine(Root, "Games", libraryId, "Versions");
                Guard(versions);
                if (!Directory.Exists(versions)) return;
                // Linked installations share a libraryId, but their version keys begin
                // with distinct executable hashes. Never walk the whole shared library.
                foreach (var directory in Directory.EnumerateDirectories(versions, key + "-*").Order())
                {
                    var version = Path.GetFileName(directory);
                    if (!version.StartsWith(key + "-", StringComparison.Ordinal)
                        || !Regex.IsMatch(version, @"\A[a-f0-9]{20}-[a-f0-9]{20}\z")) continue;
                    Guard(directory);
                    var manifest = Path.Combine(directory, "installation.json");
                    Guard(manifest);
                    if (File.Exists(manifest))
                    {
                        var saved = JsonSerializer.Deserialize<LibraryBinding>(File.ReadAllBytes(manifest));
                        if (saved == null || saved.Id != libraryId || saved.Current != version ||
                            !string.Equals(saved.Executable, _exe, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("资料库中的游戏安装记录不匹配。");
                    }
                    Guard(Path.Combine(directory, "translator-writer.lock"));
                    _leases.Add(TranslationRuntime.AcquireWriterLease(directory));
                    _versions.Add(directory);
                    CheckStopped(directory);
                    _files.AddRange(TranslationFiles(directory));
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private IEnumerable<string> WebCaches()
        {
            var folder=Path.Combine(Root,"WebGames",Key(_exe));
            Guard(folder);
            if(!Directory.Exists(folder))yield break;
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var path in Directory.EnumerateFiles(folder))
            {
                var name=Path.GetFileName(path);
                if(!Regex.IsMatch(name,@"\Aen-[a-zA-Z0-9-]+\.json(?:\.lock)?\z"))continue;
                var cache=name.EndsWith(".lock",StringComparison.Ordinal)?path[..^5]:path;
                Guard(cache);
                if(seen.Add(cache))yield return cache;
            }
        }

        private void CheckStopped(string data)
        {
            var replica = Path.Combine(data, "runtime", Path.GetFileName(_exe));
            Guard(RuntimeSessionStore.PathFor(data));
            if (RuntimeSessionStore.TryReadLiveGame(data, replica, out _, out var live)
                || RuntimeSessionStore.TryReadLiveGame(data, _exe, out _, out live))
            {
                live?.Dispose();
                throw new InvalidOperationException("请先退出正在运行的游戏。");
            }
        }

        private static IEnumerable<string> TranslationFiles(string data)
        {
            foreach (var path in Directory.EnumerateFiles(data))
            {
                var name = Path.GetFileName(path);
                if (name is "translations.json" or "translations.json.before-native-v1.json" || MemoryFile.IsMatch(name))
                {
                    Guard(path);
                    yield return path;
                }
            }
            foreach (var name in Repairs)
            {
                var dir = Path.Combine(data, name);
                Guard(dir);
                if (!Directory.Exists(dir)) continue;
                foreach (var path in Directory.EnumerateFiles(dir))
                {
                    if (!RepairFile.IsMatch(Path.GetFileName(path))) continue;
                    Guard(path);
                    yield return path;
                }
            }
        }

        internal void Confirm()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_completed) throw new InvalidOperationException("此操作已确认。");
            foreach (var data in _versions) CheckStopped(data);
            var files=WebGameFiles.IsPage(_exe)?WebCaches().Where(File.Exists):_versions.SelectMany(TranslationFiles);
            if (!_files.Order().SequenceEqual(files.Order()))
                throw new IOException("译文文件已变化，请重新确认。");
            var targets = new List<string>(_files);
            foreach (var data in _versions)
            {
                // Log snapshots contain translated lines and would repopulate the
                // project activity pane. Their presence alone is not a translation.
                foreach (var name in new[] { "translation-timeline.jsonl", "translation-timeline.1.jsonl" })
                {
                    var log = Path.Combine(data, name);
                    Guard(log);
                    if (File.Exists(log)) targets.Add(log);
                }
            }
            var staged = new List<(string Original, string Temporary)>();
            try
            {
                foreach (var target in targets)
                {
                    Guard(target);
                    if ((File.GetAttributes(target) & (FileAttributes.ReadOnly | FileAttributes.Directory)) != 0)
                        throw new IOException("译文文件不可写。");
                    var stagedPath = target + "." + Guid.NewGuid().ToString("N") + ".removing";
                    Guard(stagedPath);
                    File.Move(target, stagedPath);
                    staged.Add((target, stagedPath));
                }
                Atomic(ResetMarker(_exe), new { version = 1, installation = Key(_exe) });
                _completed = true;
            }
            catch
            {
                foreach (var (original, temporary) in staged.AsEnumerable().Reverse())
                {
                    Guard(original);
                    Guard(temporary);
                    File.Move(temporary, original);
                }
                throw;
            }
            foreach (var (_, file) in staged)
            {
                Guard(file);
                File.Delete(file);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var lease in _leases.AsEnumerable().Reverse()) lease.Dispose();
        }
    }
}
