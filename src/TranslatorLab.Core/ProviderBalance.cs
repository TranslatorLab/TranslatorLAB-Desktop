using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;

namespace TranslatorLab.Adapters;

// Optional after a successful test translation. Never infer account credit from
// usage, token counts, rate limits, or the application's session request cap.
internal static class ProviderBalance
{
    private const string Host = "api.deepseek.com";
    private const int MaxBytes = 16 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = Connect
    });

    internal static string? Dashboard(string id) => id switch
    {
        "codex" => "https://chatgpt.com/codex/settings/usage",
        "openai" => "https://platform.openai.com/analytics/usage",
        "grok" => "https://console.x.ai/team/default/usage",
        "ark" => "https://ark.volcengine.com/region:cn-beijing/usageTracking",
        "claude" => "https://platform.claude.com/usage",
        "gemini" => "https://aistudio.google.com/usage",
        "deepseek" => "https://platform.deepseek.com/usage",
        _ => null
    };

    // Connect to the same public address we checked. TLS and hostname validation
    // remain with SocketsHttpHandler. No endpoint, proxy or redirect comes from a project.
    private static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken token)
    {
        if (context.DnsEndPoint is not { Host: Host, Port: 443 }) throw new HttpRequestException();
        var addresses = (await Dns.GetHostAddressesAsync(Host, token).ConfigureAwait(false))
            .Where(PublicAddress).ToArray();
        if (addresses.Length == 0) throw new HttpRequestException();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, 443, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket:true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal static bool PublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var ip = address.GetAddressBytes();
        if (ip.Length == 16)
            return address.ScopeId == 0 && (ip[0] & 0xe0) == 0x20 && !address.IsIPv6Teredo
                && ip is not [0x20, 0x02, ..] and not [0x20, 0x01, 0x0d, 0xb8, ..]
                and not [0x3f, 0xff, ..];
        return ip.Length == 4 && ip[0] is > 0 and < 224 and not 10 and not 127 &&
            ip is not [100, >=64 and <=127, ..] and not [169, 254, ..] and not [172, >=16 and <=31, ..]
            and not [192, 168, ..] and not [192, 0, 0 or 2, ..] and not [192, 88, 99, ..]
            and not [198, 18 or 19, ..] and not [198, 51, 100, ..] and not [203, 0, 113, ..];
    }

    internal static Task<string?> ReadAsync(string id, string key, CancellationToken token) =>
        ReadAsync(id, key, token, Client);

    internal static async Task<string?> ReadAsync(string id, string key, CancellationToken token, HttpClient client) =>
        (await ReadAllowanceAsync(id,key,token,client).ConfigureAwait(false))?.Text;

    internal static Task<OnlineAllowance?> ReadAllowanceAsync(string id, string key, CancellationToken token) =>
        ReadAllowanceAsync(id,key,token,Client);

    internal static async Task<OnlineAllowance?> ReadAllowanceAsync(string id, string key, CancellationToken token, HttpClient client)
    {
        token.ThrowIfCancellationRequested();
        if (id != "deepseek" || string.IsNullOrWhiteSpace(key) || key.Length > 4096 ||
            key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) return null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://" + Host + "/user/balance");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",key);
            using var response = await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes) return null;
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var bytes = new byte[MaxBytes+1];
            int n = await stream.ReadAtLeastAsync(bytes,bytes.Length,false,deadline.Token).ConfigureAwait(false);
            if (n == 0 || n > MaxBytes) return null;
            using var doc = JsonDocument.Parse(bytes.AsMemory(0,n),new JsonDocumentOptions {MaxDepth=6});
            if (!doc.RootElement.TryGetProperty("balance_infos",out var balances) ||
                balances.ValueKind != JsonValueKind.Array || balances.GetArrayLength() is < 1 or > 2) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var values = new List<string>();
            foreach (var row in balances.EnumerateArray())
            {
                if (!row.TryGetProperty("currency",out var currency) || !row.TryGetProperty("total_balance",out var amount)) return null;
                var code = currency.GetString();
                var text = amount.GetString();
                if (code is not ("USD" or "CNY") || !seen.Add(code) || text is not { Length: >=1 and <=30 } ||
                    text.Any(c => !char.IsAsciiDigit(c) && c is not ('.' or '-')) ||
                    !decimal.TryParse(text,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture,out decimal total)) return null;
                values.Add(code+" "+total.ToString("0.00##########################",CultureInfo.InvariantCulture));
            }
            return new OnlineAllowance(string.Join(" · ",values),Array.Empty<AllowanceWindow>());
        }
        catch (Exception)
        {
            // No raw diagnostics from account requests. A failed optional lookup
            // must not turn a successful test translation into a failed connection.
            token.ThrowIfCancellationRequested();
            return null;
        }
    }
}
