using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TranslatorLab.App;

namespace TranslatorLab.Adapters;

internal sealed record OnlineService(string Id, string Name, string BaseUrl, string DefaultModel, string KeyPage);

internal static class OnlineServices
{
    // ChatAdapter appends /chat/completions. The official base paths differ.
    internal static IReadOnlyList<OnlineService> All { get; } = Array.AsReadOnly<OnlineService>(
    [
        new("openai", "OpenAI", "https://api.openai.com/v1",
            "gpt-5.4-nano", "https://platform.openai.com/api-keys"),
        new("deepseek", "DeepSeek", "https://api.deepseek.com",
            "deepseek-flash", "https://platform.deepseek.com/api_keys"),
        new("ark", "豆包 · 火山方舟", "https://ark.cn-beijing.volces.com/api/v3",
            "doubao-seed-2-2-turbo-261215", "https://ark.volcengine.com/region:cn-beijing/apiKey"),
        new("claude", "Claude", "https://api.anthropic.com/v1",
            "claude-haiku-5-5", "https://platform.claude.com/keys/api-keys"),
        new("grok", "Grok · xAI", "https://api.x.ai/v1",
            "grok-4.7", "https://console.x.ai/team/default/api-keys"),
        new("gemini", "Gemini", "https://generativelanguage.googleapis.com/v1beta/openai",
            "gemini-3.1-flash-lite", "https://aistudio.google.com/api-keys")
    ]);
}

// Only an explicit remember-key action calls Save. Keep these files separate
// from settings, installation data and keys used by previous integrations.
internal sealed class ServiceKeyStore(string? directory = null)
{
    private const int MaxKeyBytes = 4096;
    private const int MaxFileBytes = 64 * 1024;
    private readonly string root = directory ?? Path.Combine(TestUserDataProfile.LocalRoot, "credentials", "online-v1");

    private string KeyPath(OnlineService service)
    {
        if (!OnlineServices.All.Contains(service))
            throw new ArgumentException("Unknown online service.", nameof(service));
        return Path.Combine(root, service.Id + ".bin");
    }

    internal void Save(OnlineService service, string key)
    {
        string path = KeyPath(service);
        ArgumentNullException.ThrowIfNull(key);
        key = key.Trim(' ');
        if (key.Length is 0 or > MaxKeyBytes || key.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("Invalid API key.", nameof(key));

        byte[] plaintext = Encoding.ASCII.GetBytes(key);
        byte[] encrypted;
        try { encrypted = Transform(service, plaintext, protect: true); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }

        Directory.CreateDirectory(root);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal string? Read(OnlineService service)
    {
        string path = KeyPath(service);
        byte[] encrypted;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long size = file.Length;
            if (size is <= 0 or > MaxFileBytes) throw new InvalidDataException("Invalid saved API key.");
            encrypted = new byte[(int)size];
            file.ReadExactly(encrypted);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }

        byte[] plaintext = Transform(service, encrypted, protect: false);
        try
        {
            if (plaintext.Length is 0 or > MaxKeyBytes || plaintext.Any(b => b is < 33 or > 126))
                throw new InvalidDataException("Invalid saved API key.");
            return Encoding.ASCII.GetString(plaintext);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    internal void Delete(OnlineService service)
    {
        try { File.Delete(KeyPath(service)); }
        catch (DirectoryNotFoundException) { }
    }

    // Windows DPAPI defaults to the current user. Binding both ID and origin
    // prevents a renamed credential file from authenticating another service.
    private static byte[] Transform(OnlineService service, byte[] input, bool protect)
    {
        const uint uiForbidden = 1; // CRYPTPROTECT_UI_FORBIDDEN
        byte[] entropy = Encoding.UTF8.GetBytes($"TranslatorLAB|online-v1|{service.Id}|{service.BaseUrl}");
        GCHandle source = default, binding = default;
        Blob result = default;
        try
        {
            source = GCHandle.Alloc(input, GCHandleType.Pinned);
            binding = GCHandle.Alloc(entropy, GCHandleType.Pinned);
            var data = new Blob { Size = input.Length, Address = source.AddrOfPinnedObject() };
            var context = new Blob { Size = entropy.Length, Address = binding.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref data, 0, ref context, 0, 0, uiForbidden, out result)
                : CryptUnprotectData(ref data, 0, ref context, 0, 0, uiForbidden, out result);
            if (!ok || result.Address == 0 || result.Size is <= 0 or > MaxFileBytes)
                throw new CryptographicException("Cannot protect or recover the API key for this Windows user.");
            var bytes = new byte[result.Size];
            Marshal.Copy(result.Address, bytes, 0, result.Size);
            return bytes;
        }
        finally
        {
            if (source.IsAllocated) source.Free();
            if (binding.IsAllocated) binding.Free();
            if (result.Address != 0)
            {
                if (!protect)
                    for (int i = 0; i < result.Size; i++) Marshal.WriteByte(result.Address, i, 0);
                LocalFree(result.Address);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { internal int Size; internal nint Address; }

    [DllImport("crypt32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CryptProtectData(ref Blob input, nint description, ref Blob entropy,
        nint reserved, nint prompt, uint flags, out Blob output);

    [DllImport("crypt32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, ref Blob entropy,
        nint reserved, nint prompt, uint flags, out Blob output);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LocalFree(nint address);
}
