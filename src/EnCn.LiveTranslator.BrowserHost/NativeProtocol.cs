using System.Buffers.Binary;
using System.Text.Json;

namespace EnCn.LiveTranslator.BrowserHost;

internal static class NativeProtocol
{
    // Both directions are deliberately below Edge's one MiB response ceiling.
    internal const int MaximumBytes = 256 * 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<JsonDocument?> ReadAsync(Stream input, CancellationToken token)
    {
        var header = new byte[4];
        var first = await input.ReadAsync(header.AsMemory(0, 1), token);
        if (first == 0) return null;
        await input.ReadExactlyAsync(header.AsMemory(1), token);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (size is 0 or > MaximumBytes) throw new InvalidDataException("本机消息长度无效。");
        var payload = new byte[(int)size];
        await input.ReadExactlyAsync(payload, token);
        return JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 12 });
    }

    internal static void Write(Stream output, object message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("本机消息超过大小限制。");
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)bytes.Length);
        output.Write(header);
        output.Write(bytes);
        output.Flush();
    }
}
