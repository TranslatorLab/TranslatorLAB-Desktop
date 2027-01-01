using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TranslatorLab.App;

internal sealed record GameProject
{
    public string Id { get; init; } = string.Empty;
    public string ExecutablePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    internal string Title => GameProjectTitle.ForDisplay(this);
    public string SourceLanguage { get; init; } = string.Empty;
    public string TargetLanguage { get; init; } = string.Empty;
    public DateTimeOffset LastOpened { get; init; }
    // Absent in v1 projects. Never inherit another game's last global preference.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnableDlss5 { get; init; }
}

internal sealed record GameProjectLoadResult(IReadOnlyList<GameProject> Projects, string? Error);

internal sealed class GameProjectStore
{
    internal const int MaximumProjects = 1_000;
    private const int CurrentVersion = 1;
    private const int MaximumFileMiB = 16;
    private const int MaximumFileBytes = MaximumFileMiB * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly object _sync = new();
    private bool _loadAttempted;
    private string? _writeBlockedReason;
    private byte[]? _loadedFingerprint;

    internal GameProjectStore(string? storePath = null)
    {
        StorePath = Path.GetFullPath(storePath ?? TestUserDataProfile.DataFile("projects"));
    }

    internal string StorePath { get; }

    internal GameProjectLoadResult Load()
    {
        lock (_sync)
        {
            _loadAttempted = true;
            try
            {
                var bytes = ReadExistingFile();
                var projects = bytes is null ? new List<GameProject>() : DeserializeProjects(bytes);
                _loadedFingerprint = bytes is null ? null : SHA256.HashData(bytes);
                _writeBlockedReason = null;
                return new GameProjectLoadResult(projects, null);
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException
                or System.Security.SecurityException
                or InvalidDataException
                or JsonException
                or ArgumentException)
            {
                _writeBlockedReason = "无法读取游戏项目列表，已保留原文件：" + exception.Message;
                return new GameProjectLoadResult(Array.Empty<GameProject>(), _writeBlockedReason);
            }
        }
    }

    // This helper only changes the caller's in-memory list. The UI decides when
    // to save and whether an old global GameExecutable should be imported.
    internal GameProject GetOrAdd(
        IList<GameProject> projects,
        string executablePath,
        string sourceLanguage = "en",
        string targetLanguage = "zh-CN",
        DateTimeOffset? lastOpened = null)
    {
        ArgumentNullException.ThrowIfNull(projects);
        var normalized = ValidateProjects(projects.ToArray());
        var path = NormalizeExecutablePath(executablePath);
        var opened = (lastOpened ?? DateTimeOffset.UtcNow).ToUniversalTime();
        ValidateLastOpened(opened);
        for (var index = 0; index < normalized.Count; index++)
        {
            if (string.Equals(normalized[index].ExecutablePath, path, StringComparison.OrdinalIgnoreCase))
            {
                var existing = normalized[index] with { LastOpened = opened };
                projects[index] = existing;
                return existing;
            }
        }

        if (projects.Count >= MaximumProjects)
        {
            throw new InvalidOperationException($"最多保存 {MaximumProjects} 个游戏项目，请先移除不再需要的项目。");
        }

        var project = new GameProject
        {
            Id = Guid.NewGuid().ToString("N"),
            ExecutablePath = path,
            DisplayName = WebGameFiles.IsPage(path) && Path.GetFileNameWithoutExtension(path).Equals("index", StringComparison.OrdinalIgnoreCase)
                ? GameProjectTitle.FromWindow(Path.GetFileName(Path.GetDirectoryName(path))) ?? "HTML"
                : Path.GetFileNameWithoutExtension(path),
            SourceLanguage = NormalizeLanguage(sourceLanguage, allowAuto: true),
            TargetLanguage = NormalizeLanguage(targetLanguage, allowAuto: false),
            LastOpened = opened,
        };
        project = ValidateProject(project);
        projects.Add(project);
        return project;
    }

    internal void Save(IReadOnlyList<GameProject> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        lock (_sync)
        {
            if (!_loadAttempted)
            {
                Load();
            }

            if (_writeBlockedReason is not null)
            {
                throw new InvalidOperationException(_writeBlockedReason + " 修复后重新载入，才能保存。");
            }

            var normalized = ValidateProjects(projects);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                new ProjectDocument { Version = CurrentVersion, Projects = normalized }, JsonOptions);
            if (bytes.Length > MaximumFileBytes)
            {
                throw new InvalidDataException($"游戏项目列表超过 {MaximumFileMiB} MiB，未覆盖原文件。");
            }

            var directory = Path.GetDirectoryName(StorePath)
                ?? throw new InvalidOperationException("游戏项目文件路径没有父目录。");
            Directory.CreateDirectory(directory);
            // The shared lock file coordinates separate app/store instances.
            // Keep the tiny file in place so acquiring a new lock cannot race a deletion.
            using var writeLock = new FileStream(
                StorePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            EnsureFileUnchanged();
            var fingerprint = SHA256.HashData(bytes);
            if (_loadedFingerprint is not null && _loadedFingerprint.AsSpan().SequenceEqual(fingerprint))
            {
                return;
            }

            var temporaryPath = Path.Combine(
                directory, "." + Path.GetFileName(StorePath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                EnsureFileUnchanged();
                if (_loadedFingerprint is null)
                {
                    File.Move(temporaryPath, StorePath, overwrite: false);
                }
                else
                {
                    File.Replace(temporaryPath, StorePath, destinationBackupFileName: null);
                }

                _loadedFingerprint = fingerprint;
            }
            finally
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A failed cleanup must not conceal the original save failure.
                }
            }
        }
    }

    private void EnsureFileUnchanged()
    {
        var current = ReadExistingFile();
        var fingerprint = current is null ? null : SHA256.HashData(current);
        var unchanged = _loadedFingerprint is null
            ? fingerprint is null
            : fingerprint is not null && _loadedFingerprint.AsSpan().SequenceEqual(fingerprint);
        if (!unchanged)
        {
            throw new IOException("游戏项目文件已被外部更改，未覆盖原文件。请重新载入后再保存。");
        }
    }

    private byte[]? ReadExistingFile()
    {
        try
        {
            using var stream = new FileStream(StorePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumFileBytes)
            {
                throw new InvalidDataException($"游戏项目列表超过 {MaximumFileMiB} MiB。");
            }

            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static List<GameProject> DeserializeProjects(byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        RejectDuplicateProperties(json.RootElement);
        var document = JsonSerializer.Deserialize<ProjectDocument>(bytes, JsonOptions)
            ?? throw new InvalidDataException("项目文件没有有效的 JSON 对象。");
        if (document.Version != CurrentVersion || document.Projects is null)
        {
            throw new InvalidDataException("项目文件版本或结构不受支持。");
        }

        return ValidateProjects(document.Projects);
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new InvalidDataException("项目文件包含重复的 JSON 字段。");
                }

                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                RejectDuplicateProperties(child);
            }
        }
    }

    private static List<GameProject> ValidateProjects(IReadOnlyList<GameProject> projects)
    {
        if (projects.Count > MaximumProjects)
        {
            throw new InvalidDataException($"游戏项目超过 {MaximumProjects} 个，未删除任何项目。");
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<GameProject>(projects.Count);
        foreach (var project in projects)
        {
            var valid = ValidateProject(project);
            if (!ids.Add(valid.Id) || !paths.Add(valid.ExecutablePath))
            {
                throw new InvalidDataException("项目文件包含重复的项目 ID 或游戏路径。");
            }

            normalized.Add(valid);
        }

        return normalized;
    }

    private static GameProject ValidateProject(GameProject project)
    {
        if (project is null || !Guid.TryParseExact(project.Id, "N", out _))
        {
            throw new InvalidDataException("游戏项目 ID 无效。");
        }

        var displayName = project.DisplayName?.Trim() ?? string.Empty;
        if (displayName.Length is < 1 or > 256 || displayName.Any(char.IsControl))
        {
            throw new InvalidDataException("游戏项目名称需要为 1 至 256 个字符，且不能包含控制字符。");
        }

        ValidateLastOpened(project.LastOpened);
        return project with
        {
            ExecutablePath = NormalizeExecutablePath(project.ExecutablePath),
            DisplayName = displayName,
            SourceLanguage = NormalizeLanguage(project.SourceLanguage, allowAuto: true),
            TargetLanguage = NormalizeLanguage(project.TargetLanguage, allowAuto: false),
            LastOpened = project.LastOpened.ToUniversalTime(),
        };
    }

    private static string NormalizeExecutablePath(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        var path = executablePath.Trim().Replace('/', '\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            path = @"\\" + path[8..];
        }
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = path[4..];
        }

        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            throw new ArgumentException("请选择完整的 Windows 游戏 EXE 路径。", nameof(executablePath));
        }

        path = Path.GetFullPath(path);
        for (var index = 0; index < path.Length; index++)
        {
            var character = path[index];
            if (char.IsControl(character) || character is '<' or '>' or '"' or '|' or '?' or '*'
                || (character == ':' && index != 1))
            {
                throw new ArgumentException("游戏路径包含无效字符。", nameof(executablePath));
            }
        }

        if ((!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) && !WebGameFiles.IsPage(path))
            || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(path)))
        {
            throw new ArgumentException("请选择游戏 EXE 或 HTML 入口文件。", nameof(executablePath));
        }

        return path;
    }

    private static string NormalizeLanguage(string language, bool allowAuto)
    {
        var value = language?.Trim() ?? string.Empty;
        if (value.Length is < 2 or > 32
            || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')
            || value.StartsWith('-') || value.EndsWith('-')
            || (!allowAuto && string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("游戏项目的源语言或目标语言代码无效。");
        }

        return value;
    }

    private static void ValidateLastOpened(DateTimeOffset lastOpened)
    {
        if (lastOpened == default)
        {
            throw new InvalidDataException("游戏项目的最近打开时间无效。");
        }
    }

    private sealed class ProjectDocument
    {
        public int Version { get; set; }
        public List<GameProject>? Projects { get; set; }
    }
}
