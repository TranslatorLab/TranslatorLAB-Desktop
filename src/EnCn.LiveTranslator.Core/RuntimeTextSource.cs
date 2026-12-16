using EnCn.LiveTranslator.Shared;

namespace EnCn.LiveTranslator.App;

internal static class RuntimeTextSource
{
    // Numeric matching is implemented by the UI sinks. Dialogue, menu and
    // script sinks look up the original source exactly, including variables
    // and literal numbers. Their completion/cache identities must do the same.
    internal static string Normalize(string? kind, string source) =>
        string.Equals(kind?.Trim(), "ui", StringComparison.OrdinalIgnoreCase)
        && RuntimeTextTemplate.TryCreate(source, out var template) ? template : source;
}
