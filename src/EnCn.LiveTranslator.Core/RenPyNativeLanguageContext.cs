using System.Text;

namespace EnCn.LiveTranslator.App;

/// <summary>Stable data-only source-layer scope; unrelated to session epochs or engine code.</summary>
internal static class RenPyNativeLanguageContext
{
    internal const string Prefix = "renpy-native-v1:";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static string Scope(string language, string context) => Prefix
        + Convert.ToBase64String(Utf8.GetBytes(language)) + ":" + Convert.ToBase64String(Utf8.GetBytes(context));
    internal static bool TryRead(string? context, out string language, out string original)
    {
        language = ""; original = "";
        if (context is null || !context.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = context[Prefix.Length..].Split(':');
        if (parts.Length != 2 || parts.Any(part => part.Any(char.IsWhiteSpace)) || context.Length > 8192) return false;
        try
        {
            language = Utf8.GetString(Convert.FromBase64String(parts[0]));
            original = Utf8.GetString(Convert.FromBase64String(parts[1]));
            return language.Length <= 128 && !language.Any(char.IsControl) && original.Length <= 4096 && !original.Contains('\0')
                && context == Scope(language, original);
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException or EncoderFallbackException) { return false; }
    }
}
