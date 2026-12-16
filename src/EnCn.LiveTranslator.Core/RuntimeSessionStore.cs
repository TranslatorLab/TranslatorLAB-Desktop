using System.Diagnostics;
using System.Text.Json;

namespace EnCn.LiveTranslator.App;

internal sealed record RuntimeSession(
    int Version,
    string GameExecutable,
    int GameProcessId,
    int BridgePort)
{
    public string? SourceLanguage { get; init; }
    public string? TargetLanguage { get; init; }
    public string? NativeLanguage { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? GodotBridgeRevision { get; init; }
    public int? UnityIl2CppBridgeRevision { get; init; }
}

internal static class RuntimeSessionStore
{
    // Version 33 captures complete RPG Maker UI text at its native draw boundary.
    // Old processes retain older hooks and need a player-controlled restart.
    // Version 32 captures actual RPG Maker slots and retains a confirmed page
    // across HUD-only updates; older processes need a normal restart.
    // Version 31 loads bridge hooks with private globals under legacy python hide.
    // A process with older hooks needs a normal player-controlled restart.
    // Version 30 keeps Ren'Py translation active across native language switches
    // and isolates current work by the bridge's observed language epoch.
    // Version 28 validates bundled Ren'Py interpolation before native language adoption.
    // Version 27's menu identities, text provenance and pause boundaries are retained.
    // Version 26's read-only RPG indexes and multilingual font routing are retained.
    // Version 22's native stop-position seed for enhancement is retained.
    // Older games still hold old hooks/AST; require a normal player-controlled restart.
    // Version 34 isolates RPG Maker visual cursors from native window accessors.
    private const int CurrentVersion = 34;
    private const string FileName = "runtime-session.json";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, FileName);

    public static RuntimeSession Create(string gameExecutable, int gameProcessId, int bridgePort,
        string? sourceLanguage = null, string? targetLanguage = null, string? nativeLanguage = null,
        int? godotBridgeRevision = null, int? unityIl2CppBridgeRevision = null) => new(
        CurrentVersion,
        Path.GetFullPath(gameExecutable),
        gameProcessId,
        bridgePort)
    {
        SourceLanguage = sourceLanguage,
        TargetLanguage = targetLanguage,
        NativeLanguage = string.IsNullOrEmpty(nativeLanguage) ? null : nativeLanguage,
        GodotBridgeRevision = godotBridgeRevision,
        UnityIl2CppBridgeRevision = unityIl2CppBridgeRevision,
    };

    public static void Save(string dataDirectory, RuntimeSession session)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = PathFor(dataDirectory);
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(session, JsonOptions));
        File.Move(temporaryPath, path, overwrite: true);
    }

    public static bool TryOpenLiveGame(
        string dataDirectory,
        string expectedExecutable,
        out RuntimeSession? session,
        out Process? process)
    {
        if (!TryReadLiveGame(dataDirectory, expectedExecutable, out session, out process)) return false;
        if (session!.Version == CurrentVersion) return true;
        process!.Dispose();
        session = null;
        process = null;
        return false;
    }

    public static bool TryOpenCompatibleLiveGame(
        string dataDirectory,
        string expectedExecutable,
        string sourceLanguage,
        string targetLanguage,
        string? nativeLanguage,
        out RuntimeSession? session,
        out Process? process,
        int? godotBridgeRevision = null, int? unityIl2CppBridgeRevision = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);
        if (!TryReadLiveGame(dataDirectory, expectedExecutable, out session, out process)) return false;
        if (session!.Version == CurrentVersion && session.GodotBridgeRevision == godotBridgeRevision
            && session.UnityIl2CppBridgeRevision == unityIl2CppBridgeRevision
            && string.Equals(session.SourceLanguage, sourceLanguage, StringComparison.Ordinal)
            && string.Equals(session.TargetLanguage, targetLanguage, StringComparison.Ordinal)
            && string.Equals(session.NativeLanguage ?? string.Empty, nativeLanguage ?? string.Empty, StringComparison.Ordinal))
            return true;

        // Only our newly opened handle is released. The verified live game is
        // never stopped, and incompatibility must not look like "no game" to a
        // caller that would consequently launch a second instance.
        process!.Dispose();
        session = null;
        process = null;
        throw new InvalidOperationException("当前游戏仍在运行，但使用旧版文字桥或不同的翻译语言。请先手动重启游戏，再开始翻译。");
    }

    private static bool TryReadLiveGame(
        string dataDirectory,
        string expectedExecutable,
        out RuntimeSession? session,
        out Process? process)
    {
        session = null;
        process = null;
        Process? candidateProcess = null;
        try
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path))
            {
                return false;
            }

            var candidate = JsonSerializer.Deserialize<RuntimeSession>(
                File.ReadAllText(path),
                JsonOptions);
            if (candidate is null
                || candidate.GameProcessId <= 0
                || candidate.BridgePort is < 1 or > 65_535
                || !SamePath(candidate.GameExecutable, expectedExecutable))
            {
                return false;
            }

            candidateProcess = Process.GetProcessById(candidate.GameProcessId);
            if (candidateProcess.HasExited)
            {
                return false;
            }

            var runningExecutable = candidateProcess.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(runningExecutable)
                || !IsRuntimeExecutable(expectedExecutable, runningExecutable))
            {
                return false;
            }

            session = candidate;
            process = candidateProcess;
            candidateProcess = null; // Ownership passes to the caller.
            return true;
        }
        catch
        {
            process?.Dispose();
            process = null;
            session = null;
            return false;
        }
        finally { candidateProcess?.Dispose(); }
    }

    public static void Delete(string dataDirectory)
    {
        var path = PathFor(dataDirectory);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    internal static bool IsRuntimeExecutable(string selectedExecutable, string runningExecutable)
    {
        if (SamePath(selectedExecutable, runningExecutable))
        {
            return true;
        }

        try
        {
            var selectedPath = Path.GetFullPath(selectedExecutable);
            var runningPath = Path.GetFullPath(runningExecutable);
            if (SamePath(GodotGameAdapter.RuntimeExecutable(selectedPath), runningPath))
                return GodotGameAdapter.TryDetect(selectedPath, Path.GetDirectoryName(selectedPath)!) is not null;

            if (SamePath(ModeLifeGameAdapter.RuntimeExecutable(selectedPath), runningPath))
                return ModeLifeGameAdapter.TryDetect(selectedPath, Path.GetDirectoryName(selectedPath)!) is not null;

            var rootDirectory = Path.GetDirectoryName(selectedPath);
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                return false;
            }

            var relative = Path.GetRelativePath(rootDirectory, runningPath);
            if (Path.IsPathRooted(relative)
                || relative.Equals("..", StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return false;
            }

            var parts = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || !parts[0].Equals("lib", StringComparison.OrdinalIgnoreCase)
                || !(parts[1].StartsWith("windows-", StringComparison.OrdinalIgnoreCase)
                    || parts[1].StartsWith("py3-windows-", StringComparison.OrdinalIgnoreCase))) return false;
            var selectedName = Path.GetFileNameWithoutExtension(selectedPath);
            if (selectedName.EndsWith("-32", StringComparison.OrdinalIgnoreCase)) selectedName = selectedName[..^3];
            var runningName = Path.GetFileNameWithoutExtension(runningPath);
            return runningName.Equals(selectedName, StringComparison.OrdinalIgnoreCase)
                || runningName is "python" or "pythonw"
                    && File.Exists(Path.Combine(rootDirectory, selectedName + ".py"))
                    && Directory.Exists(Path.Combine(rootDirectory, "renpy"))
                    && Directory.Exists(Path.Combine(rootDirectory, "game"));
        }
        catch
        {
            return false;
        }
    }

    private static bool SamePath(string first, string second)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
