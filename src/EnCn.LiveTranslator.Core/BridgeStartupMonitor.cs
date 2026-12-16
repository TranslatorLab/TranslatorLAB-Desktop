using System.Diagnostics;
using System.Text.Json;

namespace EnCn.LiveTranslator.App;

internal static class BridgeStartupMonitor
{
    internal static async Task WaitAsync(Func<bool> isReady, Task firstReady,
        Func<bool> gameExited, string diagnosticPath, DateTime startedAtUtc,
        TimeSpan timeout, CancellationToken cancellationToken, string? renPyRoot = null)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (renPyRoot is not null && ReadRenPyStartupError(renPyRoot, startedAtUtc) is { } engineError)
                throw new InvalidOperationException(engineError);
            if (gameExited()) throw new InvalidOperationException("游戏在文字桥连接前已退出，翻译尚未开始。");
            if (isReady()) return;
            var diagnostic = ReadCurrentDiagnostic(diagnosticPath, startedAtUtc);
            if (diagnostic is not null)
                throw new InvalidOperationException("游戏文字桥初始化失败：" + diagnostic
                    + "。后台翻译尚未开始。诊断文件：" + diagnosticPath);
            if (elapsed.Elapsed >= timeout)
                throw new TimeoutException("游戏已经启动，但文字桥未能连接。后台翻译尚未开始。"
                    + "请正常退出游戏后从新版软件重新启动；如果仍失败，请查看：" + diagnosticPath);
            var delay = Task.Delay(TimeSpan.FromMilliseconds(
                Math.Clamp((timeout - elapsed.Elapsed).TotalMilliseconds, 1, 100)), cancellationToken);
            // Wake immediately for the first handshake. If it disconnected before
            // this continuation, poll again rather than spinning on a completed task.
            if (!firstReady.IsCompleted) await Task.WhenAny(firstReady, delay).ConfigureAwait(false);
            else await delay.ConfigureAwait(false);
        }
    }

    internal static string? ReadRenPyStartupError(string root, DateTime startedAtUtc)
    {
        foreach (var name in new[] { "traceback.txt", "errors.txt" })
        {
            try
            {
                var file = new FileInfo(Path.Combine(root, name));
                if (!file.Exists || file.LastWriteTimeUtc < startedAtUtc || file.Length is <= 0 or > 4 * 1024 * 1024) continue;
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var buffer = new char[8192];
                var content = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
                if (content.Contains("uncaught exception", StringComparison.OrdinalIgnoreCase)
                    || content.Contains("errors were detected", StringComparison.OrdinalIgnoreCase))
                    return "Ren’Py 在加载游戏时报告脚本错误，文字桥尚未就绪。请查看本次报错文件：" + file.FullName;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    internal static string? ReadCurrentDiagnostic(string path, DateTime startedAtUtc)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.LastWriteTimeUtc < startedAtUtc || file.Length > 16_384) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var document = JsonDocument.Parse(stream);
            if (!document.RootElement.TryGetProperty("code", out var code)) return null;
            // Fixed messages only: do not surface arbitrary game-supplied text.
            return code.GetString() switch
            {
                "path_invalid" => "未能定位游戏的 data/js 目录",
                "node_unavailable" => "游戏环境未提供所需的本地文件与通信组件",
                "init_failed" => "桥接插件加载时发生异常",
                _ => null,
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or JsonException or InvalidOperationException)
        {
            return null; // A partial diagnostic write is retried on the next poll.
        }
    }
}
