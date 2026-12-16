using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace EnCn.LiveTranslator.UnityIl2Cpp;

internal sealed class TranslationLink : IDisposable
{
    internal sealed record Message(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("id")] string? Id = null,
        [property: JsonPropertyName("kind")] string? Kind = null,
        [property: JsonPropertyName("text")] string? Text = null,
        [property: JsonPropertyName("context")] string? Context = null,
        [property: JsonPropertyName("translation")] string? Translation = null,
        [property: JsonPropertyName("pid")] int? ProcessId = null,
        [property: JsonPropertyName("status")] string? Status = null);

    internal sealed class Connection
    {
        internal readonly Channel<Message> Outgoing = MakeQueue();
        internal readonly Channel<Message> Incoming = MakeQueue();
        private static Channel<Message> MakeQueue() =>
            Channel.CreateBounded<Message>(new BoundedChannelOptions(128)
            { SingleReader = true, SingleWriter = true });
    }

    private static readonly JsonSerializerOptions Json = new()
    { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly CancellationTokenSource _stop = new();
    private Connection? _current;

    internal Connection? Current => Volatile.Read(ref _current);

    internal TranslationLink(int port)
    {
        _ = Task.Run(() => RunAsync(port, _stop.Token));
    }

    private async Task RunAsync(int port, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var token = lifetime.Token;
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                await using var writer = new StreamWriter(stream, Utf8, leaveOpen: true) { AutoFlush = true };
                await Write(writer, new("bridge_hello", ProcessId: Environment.ProcessId), token);
                var hello = await reader.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
                if (hello is null || JsonSerializer.Deserialize<Message>(hello, Json)?.Type != "bridge_reset")
                    throw new IOException("The translator did not accept the Unity bridge.");

                var connection = new Connection();
                Volatile.Write(ref _current, connection);
                var send = SendAsync(writer, connection, token);
                var receive = ReceiveAsync(reader, connection, token);
                await Task.WhenAny(send, receive);
                lifetime.Cancel();
                await Task.WhenAll(send, receive);
            }
            catch (Exception error) when (error is IOException or SocketException or TimeoutException
                or OperationCanceledException or JsonException or DecoderFallbackException)
            { }
            finally { Volatile.Write(ref _current, null); }

            if (!stop.IsCancellationRequested)
            {
                try { await Task.Delay(1000, stop); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private static async Task SendAsync(StreamWriter writer, Connection connection, CancellationToken token)
    {
        await foreach (var message in connection.Outgoing.Reader.ReadAllAsync(token))
            await Write(writer, message, token);
    }

    private static async Task ReceiveAsync(StreamReader reader, Connection connection, CancellationToken token)
    {
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.Length > 64_000) throw new IOException("Unity bridge reply exceeded its size limit.");
            if (JsonSerializer.Deserialize<Message>(line, Json) is { } message)
                await connection.Incoming.Writer.WriteAsync(message, token);
        }
    }

    private static Task Write(StreamWriter writer, Message message, CancellationToken token) =>
        writer.WriteLineAsync(JsonSerializer.Serialize(message, Json).AsMemory(), token);

    public void Dispose() => _stop.Cancel();
}
