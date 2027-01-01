using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TranslatorLab.App;

namespace TranslatorLab.Adapters;

// Optional account display following a user-initiated, successful Codex test.
// The signed CLI owns authentication. This client never starts a model turn.
internal static class CodexLimits
{
    internal static async Task<string?> ReadAsync(string executable, CancellationToken token) =>
        (await ReadAllowanceAsync(executable,token).ConfigureAwait(false))?.Text;

    internal static async Task<OnlineAllowance?> ReadAllowanceAsync(string executable, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DirectoryInfo? folder = null;
        try
        {
            if (!Path.IsPathFullyQualified(executable) || executable.StartsWith(@"\\",StringComparison.Ordinal) ||
                !Path.GetFileName(executable).Equals("codex.exe",StringComparison.OrdinalIgnoreCase)) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            var ct = deadline.Token;
            folder = Directory.CreateTempSubdirectory("tl-limits-");
            var info = StartInfo(executable,folder.FullName);
            using var child = await Task.Run(() =>
            {
                // Keep the verified file read-locked until CreateProcess opens it.
                using var file = File.OpenRead(executable);
                if (LocalAgentAdapter.FindOfficial([executable]) == null) return null;
                ct.ThrowIfCancellationRequested();
                return Process.Start(info);
            },ct).ConfigureAwait(false);
            if (child == null) return null;
            void Stop()
            {
                try { if (!child.HasExited) child.Kill(entireProcessTree:true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            using var cancel = ct.Register(Stop);
            try
            {
                var drain = child.StandardError.BaseStream.CopyToAsync(Stream.Null,ct);
                var result = await ExchangeAllowanceAsync(child.StandardOutput,child.StandardInput,ct).ConfigureAwait(false);
                child.StandardInput.Close();
                if (!child.HasExited)
                    await Task.WhenAny(child.WaitForExitAsync(ct), Task.Delay(750,ct)).ConfigureAwait(false);
                Stop();
                await drain.WaitAsync(ct).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return result;
            }
            finally { Stop(); }
        }
        catch (Exception)
        {
            // Never expose CLI diagnostics, profile paths, or raw account responses.
            token.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            try { folder?.Delete(true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // Keep this allowlist in sync with LocalAgentAdapter.InvokeAsync.
    internal static ProcessStartInfo StartInfo(string executable,string folder)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory=folder, UseShellExecute=false, CreateNoWindow=true,
            RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true,
            StandardInputEncoding=new UTF8Encoding(false), StandardOutputEncoding=Encoding.UTF8,
            StandardErrorEncoding=Encoding.UTF8
        };
        info.Environment.Clear();
        foreach(var name in new[]{"SystemRoot","WINDIR","USERPROFILE","APPDATA","LOCALAPPDATA","PROGRAMDATA",
            "PROGRAMFILES","PROGRAMFILES(X86)","CODEX_HOME","HOMEDRIVE","HOMEPATH"})
            if(Environment.GetEnvironmentVariable(name) is { Length:>0 } value) info.Environment[name]=value;
        info.Environment["PATH"]=Environment.SystemDirectory;
        info.Environment["TEMP"]=info.Environment["TMP"]=folder;
        TestUserDataProfile.ApplyCodexProcessIsolation(info);
        foreach(var arg in new[]{"app-server","--listen","stdio://","-c","forced_login_method=\"chatgpt\"",
            "-c","analytics.enabled=false","-c","check_for_update_on_startup=false","-c","mcp_servers={}"})
            info.ArgumentList.Add(arg);
        return info;
    }

    internal static async Task<string?> ExchangeAsync(TextReader reader,TextWriter writer,CancellationToken token) =>
        (await ExchangeAllowanceAsync(reader,writer,token).ConfigureAwait(false))?.Text;

    internal static async Task<OnlineAllowance?> ExchangeAllowanceAsync(TextReader reader,TextWriter writer,CancellationToken token)
    {
        async Task Send(string json)
        {
            await writer.WriteLineAsync(json.AsMemory(),token).ConfigureAwait(false);
            await writer.FlushAsync(token).ConfigureAwait(false);
        }
        async Task<JsonElement?> Receive(int id)
        {
            for(int i=0; i<32; i++)
            {
                var line=await reader.ReadLineAsync(token).ConfigureAwait(false);
                if(line is null || line.Length>65536) return null;
                using var packet=JsonDocument.Parse(line,new JsonDocumentOptions{MaxDepth=16});
                var root=packet.RootElement;
                if(root.ValueKind!=JsonValueKind.Object) return null;
                if(!root.TryGetProperty("id",out var number)) continue; // Notification
                if(root.TryGetProperty("method",out _) || number.ValueKind!=JsonValueKind.Number ||
                    !number.TryGetInt32(out var received) || received!=id) return null;
                if(root.TryGetProperty("error",out _) || !root.TryGetProperty("result",out var result) ||
                    result.ValueKind!=JsonValueKind.Object) return null;
                return result.Clone();
            }
            return null;
        }
        try
        {
            token.ThrowIfCancellationRequested();
            await Send("""{"method":"initialize","id":1,"params":{"clientInfo":{"name":"translatorlab","title":"TranslatorLAB","version":"1.0.0"}}}""").ConfigureAwait(false);
            if(await Receive(1).ConfigureAwait(false) == null) return null;
            await Send("""{"method":"initialized","params":{}}""").ConfigureAwait(false);
            await Send("""{"method":"account/rateLimits/read","id":2}""").ConfigureAwait(false);
            return await Receive(2).ConfigureAwait(false) is { } reply ? Format(reply) : null;
        }
        catch(JsonException) { return null; }
    }

    private static OnlineAllowance? Format(JsonElement reply)
    {
        JsonElement bucket;
        if(reply.TryGetProperty("rateLimitsByLimitId",out var byId) && byId.ValueKind==JsonValueKind.Object &&
            byId.TryGetProperty("codex",out var codex)) bucket=codex;
        else if(!reply.TryGetProperty("rateLimits",out bucket)) return null;
        if(bucket.ValueKind!=JsonValueKind.Object ||
            bucket.TryGetProperty("limitId",out var id) && id.ValueKind!=JsonValueKind.Null &&
            (id.ValueKind!=JsonValueKind.String || id.GetString()!="codex")) return null;
        var windows=new List<AllowanceWindow>(2);
        var text=new List<string>(2);
        foreach(string key in new[]{"primary","secondary"})
        {
            if(!bucket.TryGetProperty(key,out var item) || item.ValueKind!=JsonValueKind.Object ||
                !item.TryGetProperty("usedPercent",out var used) || used.ValueKind!=JsonValueKind.Number ||
                !used.TryGetDecimal(out var percent) || percent is <0 or >100 ||
                !item.TryGetProperty("windowDurationMins",out var duration) || duration.ValueKind!=JsonValueKind.Number ||
                !duration.TryGetInt32(out var mins) || mins<=0) continue;
            var (value,unit)=mins%1440==0?(mins/1440,"d"):mins%60==0?(mins/60,"h"):(mins,"m");
            var label=value.ToString(CultureInfo.InvariantCulture)+unit;
            var remaining=100m-percent;
            windows.Add(new AllowanceWindow(label,(double)remaining));
            text.Add(label+" · "+remaining.ToString("0.##",CultureInfo.InvariantCulture)+"%");
        }
        return windows.Count==0?null:new OnlineAllowance(string.Join(" / ",text),windows.AsReadOnly());
    }
}
