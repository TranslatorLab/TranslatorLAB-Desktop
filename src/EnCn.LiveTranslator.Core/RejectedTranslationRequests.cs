using System.Security.Cryptography;
using System.Text;

namespace EnCn.LiveTranslator.App;

/// <summary>Bounded session-only negative cache; never persists text or failures.</summary>
internal sealed class RejectedTranslationRequests(int capacity = 2048)
{
    private readonly object _gate = new();
    private readonly HashSet<string> _identities = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public static string Identity(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static string Identity(TranslationRequestItem item, AppSettings settings) =>
        item.RequestIdentity.Length > 0 ? item.RequestIdentity : Identity(TranslationCache.Key(
            settings.SourceLanguage, settings.TargetLanguage, item.Kind, item.Context, item.Text));

    public bool Contains(string identity)
    {
        lock (_gate) return _identities.Contains(identity);
    }

    public void Add(string identity)
    {
        lock (_gate)
        {
            if (capacity <= 0 || !_identities.Add(identity)) return;
            _order.Enqueue(identity);
            while (_order.Count > capacity) _identities.Remove(_order.Dequeue());
        }
    }
}
