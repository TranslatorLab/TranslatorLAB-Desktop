using System.Collections.Concurrent;
using System.Text.Json;

namespace EnCn.LiveTranslator.BrowserHost;

internal static class Program
{
    private sealed record HostConfig(string ExtensionId, string RuntimeRoot);
    private static async Task<int> Main(string[] args)
    {
        using var shutdown = new CancellationTokenSource();
        var writes = new object();
        var output = Console.OpenStandardOutput();
        void Send(object value) { lock (writes) NativeProtocol.Write(output, value); }
        try
        {
            var config = JsonSerializer.Deserialize<HostConfig>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "host-config.json")), NativeProtocol.Json)
                ?? throw new InvalidDataException("本机服务未配置。");
            if (config.ExtensionId.Length != 32 || config.ExtensionId.Any(c => c is < 'a' or > 'p')
                || args.Length == 0 || args[0] != "chrome-extension://" + config.ExtensionId + "/"
                || !Path.IsPathFullyQualified(config.RuntimeRoot)) return 2;
            var worker = Path.Combine(AppContext.BaseDirectory, "worker.py");
            await using var session = new BrowserTranslationSession(() => new OfflineBrowserBackend(config.RuntimeRoot, worker));
            session.Changed += status => Send(new { type = "status", status });
            var jobs = new ConcurrentDictionary<int, Task>();
            var serial = 0;
            var timer = Task.Run(async () => {
                using var interval = new PeriodicTimer(TimeSpan.FromSeconds(1));
                try { while (await interval.WaitForNextTickAsync(shutdown.Token)) await session.CheckIdleAsync(); }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            });
            Send(new { type = "status", status = session.Status,
                version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "unknown" });
            try
            {
                var input = Console.OpenStandardInput();
                while (await NativeProtocol.ReadAsync(input, shutdown.Token) is { } document)
                {
                    using (document)
                    {
                        var message = document.RootElement.Clone();
                        var number = Interlocked.Increment(ref serial);
                        // A hostile or broken extension cannot create an unbounded task list.
                        if (jobs.Count >= 16) throw new InvalidDataException("本机消息队列超限。");
                        var task = HandleAsync(message, session, Send, shutdown.Token);
                        jobs[number] = task;
                        _ = task.ContinueWith(_ => jobs.TryRemove(number, out var removed), TaskScheduler.Default);
                    }
                }
            }
            finally
            {
                shutdown.Cancel();
                await session.DisposeAsync();
                await Task.WhenAll(jobs.Values.Append(timer));
            }
            return 0;
        }
        catch (Exception ex)
        {
            // stdout is reserved exclusively for framed JSON, never logs or stack traces.
            Console.Error.WriteLine(BrowserTranslationSession.PublicError(ex));
            return 1;
        }
    }

    private static async Task HandleAsync(JsonElement msg, BrowserTranslationSession session, Action<object> send, CancellationToken token)
    {
        var id = msg.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String ? idValue.GetString() : "";
        try
        {
            if (string.IsNullOrEmpty(id) || id.Length > 80) throw new InvalidDataException("请求标识无效。");
            var type = msg.GetProperty("type").GetString();
            switch (type)
            {
                case "status": send(new { id, ok = true, status = session.Status }); break;
                case "cancel": session.Cancel(msg.GetProperty("requestId").GetString() ?? ""); send(new { id, ok = true }); break;
                case "unload": await session.UnloadAsync(); send(new { id, ok = true, status = session.Status }); break;
                case "translate":
                    var options = msg.GetProperty("options").Deserialize<BrowserOptions>(NativeProtocol.Json)
                        ?? throw new InvalidDataException("缺少模型设置。");
                    var items = msg.GetProperty("items").Deserialize<BrowserText[]>(NativeProtocol.Json)
                        ?? throw new InvalidDataException("缺少网页文本。");
                    var translated = await session.TranslateAsync(id, items, options,
                        item => send(new { type = "item", id, item }), token);
                    send(new { id, ok = true, items = translated.Items.Select(kv => new BrowserText(kv.Key, kv.Value)),
                        failures = translated.Failures, status = session.Status });
                    break;
                default: throw new InvalidDataException("不支持的本机指令。");
            }
        }
        catch (OperationCanceledException) { send(new { id, ok = false, cancelled = true, error = "翻译已停止。" }); }
        catch (Exception ex) { send(new { id, ok = false, error = BrowserTranslationSession.PublicError(ex) }); }
    }
}
