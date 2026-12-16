using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace EnCn.LiveTranslator.App;

internal sealed record Dlss5Capability(bool IsSupported, string Message, string? RuntimeDirectory = null,
    string ReasonCode = "probe_unverified");

internal sealed class Dlss5RuntimeSupport
{
    internal static Dlss5RuntimeSupport Shared { get; } = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dlss5Capability? _cached;
    private DateTime _checkedAt;

    internal async Task<Dlss5Capability> CheckAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cached is not null && DateTime.UtcNow - _checkedAt <
                (_cached.IsSupported ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(30)))
                return _cached;
            var result = await ProbeAsync(cancellationToken).ConfigureAwait(false);
            _cached = result;
            _checkedAt = DateTime.UtcNow;
            return result;
        }
        finally { _gate.Release(); }
    }

    private static async Task<Dlss5Capability> ProbeAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return Unsupported("需要 Windows 64 位运行环境。", "platform_unsupported");
        string runtime, script;
        try
        {
            runtime = PackagePaths.ResolveResourceDirectory("dlss5/runtime");
            script = PackagePaths.ResolveResourceFile("dlss5/scripts/probe.py");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return Unsupported("未安装 DLSS 5 运行组件。", "runtime_missing");
        }
        var python = Path.Combine(runtime, "bin", "python-3.13.15-embed-amd64", "python.exe");
        if (!File.Exists(python)) return Unsupported("DLSS 5 Python 运行组件不完整。", "runtime_missing");
        var session = NewSessionDirectory("probe");
        var resultFile = Path.Combine(session, "result.json");
        var start = CreateStartInfo(python, script, runtime, session);
        start.ArgumentList.Add("--result-file");
        start.ArgumentList.Add(resultFile);
        start.ArgumentList.Add("--timeout-seconds");
        start.ArgumentList.Add("55");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return Unsupported("无法启动 DLSS 5 检测程序。", "probe_start_failed");
            var stdout = DrainBoundedAsync(process.StandardOutput, 32_768);
            var stderr = DrainBoundedAsync(process.StandardError, 32_768);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).WaitAsync(deadline.Token).ConfigureAwait(false);
            if (!File.Exists(resultFile) || new FileInfo(resultFile).Length > 65_536)
                return Unsupported("检测程序未返回有效结果。", "probe_invalid");
            var json = await File.ReadAllTextAsync(resultFile, deadline.Token).ConfigureAwait(false);
            return ParseProbeResult(json, runtime, process.ExitCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unsupported("DLSS 5 试渲染超时。", "timeout");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or JsonException or InvalidOperationException)
        {
            return Unsupported("DLSS 5 组件初始化失败。", "runtime_initialization_failed");
        }
        finally { await StopAndCleanupOwnedSessionAsync(process, session, Path.GetDirectoryName(session)!).ConfigureAwait(false); }
    }

    internal static Dlss5Capability ParseProbeResult(string json, string runtime, int exitCode)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException) { return Unsupported("检测程序返回了无效格式。", "probe_invalid"); }
        using var documentLifetime = document;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return Unsupported("检测程序返回了无效格式。", "probe_invalid");
        if (root.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal).Any(group => group.Count() != 1))
            return Unsupported("检测程序返回了重复字段。", "probe_invalid");
        if (exitCode == 0 && TryInt32(root, "protocolVersion", out var version) && version == 1
            && root.TryGetProperty("supported", out var supported) && supported.ValueKind == JsonValueKind.True
            && TryInt32(root, "featureId", out var featureId) && featureId == 18
            && TryInt32(root, "framesProcessed", out var count) && count == 1
            && TryInt32(root, "width", out var w) && w == 512
            && TryInt32(root, "height", out var h) && h == 288
            && StringEquals(root, "reasonCode", "ready")
            && StringEquals(root, "evidenceScope", "native-worker-session")
            && root.TryGetProperty("gpu", out var gpu) && gpu.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(gpu.GetString())
            && HasFeature18Evidence(root))
            return new(true, "DLSS 5 试渲染通过；启动受支持的 Ren’Py 游戏时生效。", runtime, "ready");
        var reason = root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            ? message.GetString() : null;
        var reasonCode = root.TryGetProperty("reasonCode", out var code) && code.ValueKind == JsonValueKind.String
            && code.GetString() != "ready" ? Dlss5FailureReason.NormalizeCode(code.GetString()) : "probe_unverified";
        return Unsupported(string.IsNullOrWhiteSpace(reason) ? "DLSS 5 实际试渲染未通过。" : reason[..Math.Min(reason.Length, 240)], reasonCode);
    }

    private static bool HasFeature18Evidence(JsonElement root)
    {
        if (!root.TryGetProperty("evidence", out var evidence) || evidence.ValueKind != JsonValueKind.Array) return false;
        var lines = evidence.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!).ToArray();
        // These are the upstream runtime's session-log markers. The word signed
        // inside a log string is not an Authenticode or provenance assertion.
        return lines.Any(line => line.Contains("DLSSNR 310.8.0 D3D12 runtime initialized", StringComparison.Ordinal))
            && lines.Any(line => line.Contains("feature 18 created", StringComparison.Ordinal))
            && lines.Any(line => line.Contains("feature 18 evaluation succeeded", StringComparison.Ordinal));
    }

    internal static bool TryInt32(JsonElement root, string name, out int number)
    {
        number = 0;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number);
    }

    internal static bool StringEquals(JsonElement root, string name, string expected)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String && value.GetString() == expected;

    internal static Dlss5Capability Unsupported(string reason, string reasonCode = "probe_unverified")
        => new(false, "系统暂时不支持。" + reason, ReasonCode: Dlss5FailureReason.NormalizeCode(reasonCode));

    internal static string NewSessionDirectory(string kind)
    {
        var directory = Path.Combine(TestUserDataProfile.LocalRoot, "dlss5", kind + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    internal static ProcessStartInfo CreateStartInfo(string python, string script, string runtime, string session)
    {
        var start = new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(script)!,
        };
        start.ArgumentList.Add("-I");
        // -I ignores PYTHON* environment settings. Keep packaged source read-only
        // and force UTF-8 pipes using explicit interpreter options instead.
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add("-X");
        start.ArgumentList.Add("utf8");
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add(script);
        start.ArgumentList.Add("--runtime-dir");
        start.ArgumentList.Add(runtime);
        start.ArgumentList.Add("--session-dir");
        start.ArgumentList.Add(session);
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        return start;
    }

    internal static async Task<string> DrainBoundedAsync(StreamReader reader, int limit)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            if (text.Length < limit) text.Append(buffer, 0, Math.Min(read, limit - text.Length));
        return text.ToString();
    }

    internal static async Task<bool> StopOwnedProcessAsync(Process process, bool requestGracefulStop = false)
    {
        try
        {
            if (!process.HasExited && requestGracefulStop && process.StartInfo.RedirectStandardInput)
            {
                try
                {
                    await process.StandardInput.WriteLineAsync("stop").WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    await process.StandardInput.FlushAsync().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    process.StandardInput.Close();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { }
            }
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
        return false;
    }

    internal static async Task StopAndCleanupOwnedSessionAsync(Process process, string sessionDirectory,
        string expectedRoot, bool requestGracefulStop = false)
    {
        int ownerPid;
        try { ownerPid = process.Id; }
        catch (InvalidOperationException)
        {
            CleanupSessionWorkload(sessionDirectory, expectedRoot);
            return;
        }
        var workers = new Dictionary<int, Process>();
        try
        {
            var valid = CaptureOwnedWorkerHandles(sessionDirectory, ownerPid, workers);
            var stopped = await StopOwnedProcessAsync(process, requestGracefulStop).ConfigureAwait(false);
            valid &= CaptureOwnedWorkerHandles(sessionDirectory, ownerPid, workers);
            if (!stopped || !valid) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await Task.WhenAll(workers.Values.Select(worker => worker.WaitForExitAsync(deadline.Token))).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception) { return; }
            foreach (var worker in workers.Values) worker.Dispose();
            workers.Clear();
            // Only this recorded session's disposable payload is eligible. A
            // failed validation leaves it in place instead of traversing links.
            // Windows may briefly retain delete-pending entries after native
            // image teardown. Retry only this same validated workload, bounded.
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (CleanupSessionWorkload(sessionDirectory, expectedRoot)) break;
                if (attempt < 3) await Task.Delay(100 * (attempt + 1)).ConfigureAwait(false);
            }
        }
        finally { foreach (var worker in workers.Values) worker.Dispose(); }
    }

    private static bool CaptureOwnedWorkerHandles(string sessionDirectory, int ownerPid, Dictionary<int, Process> workers)
    {
        var manifest = Path.Combine(sessionDirectory, "owned-processes.json");
        try
        {
            if (!File.Exists(manifest)) return true; // No native worker has registered yet.
            if (HasReparseAncestor(manifest) || new FileInfo(manifest).Length > 16_384) return false;
            using var document = JsonDocument.Parse(File.ReadAllText(manifest));
            var root = document.RootElement;
            if (!TryInt32(root, "ownerPid", out var recordedOwner) || recordedOwner != ownerPid
                || !root.TryGetProperty("workerPids", out var ids) || ids.ValueKind != JsonValueKind.Array) return false;
            foreach (var id in ids.EnumerateArray())
            {
                if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var pid) || pid <= 0 || pid == ownerPid) return false;
                if (workers.ContainsKey(pid)) continue;
                try { workers.Add(pid, Process.GetProcessById(pid)); }
                catch (ArgumentException) { } // Already exited. Never kill by a PID from this file.
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return false; }
    }

    internal static bool CleanupSessionWorkload(string sessionDirectory, string expectedRoot)
    {
        try
        {
            var session = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionDirectory));
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedRoot));
            var name = Path.GetFileName(session);
            var separator = name.IndexOf('-');
            if (!Path.IsPathFullyQualified(sessionDirectory) || !Path.IsPathFullyQualified(expectedRoot)
                || !string.Equals(Path.GetDirectoryName(session), root, StringComparison.OrdinalIgnoreCase)
                || separator < 0 || name[..separator] is not ("probe" or "game")
                || !Guid.TryParseExact(name[(separator + 1)..], "N", out _)
                || HasReparseAncestor(session)) return false;
            var disposable = new[] { "runtime", "jobs", "outputs" }.Select(name => Path.Combine(session, name)).ToArray();
            var logs = Path.Combine(session, "logs");
            if (HasReparseAncestor(logs) || disposable.Any(ContainsReparsePoint)) return false;
            var reshade = Path.Combine(session, "runtime", "host", "ReShade.log");
            if (File.Exists(reshade))
            {
                Directory.CreateDirectory(logs);
                var retainedLog = Path.Combine(logs, "ReShade.log");
                if (HasReparseAncestor(retainedLog)) return false;
                File.Copy(reshade, retainedLog, overwrite: true);
            }
            var removed = true;
            foreach (var path in disposable)
            {
                try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { removed = false; }
            }
            return removed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    private static bool ContainsReparsePoint(string path)
    {
        if (!Directory.Exists(path)) return File.Exists(path); // Refuse a workload replaced by a file.
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        while (pending.TryPop(out var directory))
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            foreach (var child in directory.EnumerateFileSystemInfos())
            {
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0) return true;
                if (child is DirectoryInfo nested) pending.Push(nested);
            }
        }
        return false;
    }

    private static bool HasReparseAncestor(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return true;
        return false;
    }
}
