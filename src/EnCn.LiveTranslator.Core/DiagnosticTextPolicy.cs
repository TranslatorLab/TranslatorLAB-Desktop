using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

/// <summary>Recognizes structured engine reports, without treating story words as diagnostics.</summary>
internal static class DiagnosticTextPolicy
{
    private static readonly Regex PythonFrame = new(
        "\\bFile\\s+\"[^\"\\r\\n]+\\.(?:rpyc?|py)\"\\s*,\\s*line\\s+(?:\\d+|\\{\\d+\\})",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex ExceptionLine = new(
        @"(?:^|\n)\s*(?:\{[^}\r\n]*\})?(?:[A-Za-z_]\w*\.)*(?:[A-Za-z_]\w*(?:Error|Exception)|Exception|Error):",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    internal static bool IsDiagnosticText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var traceback = text.Contains("Traceback (most recent call last):", StringComparison.OrdinalIgnoreCase)
            || text.Contains("-- Full Traceback", StringComparison.OrdinalIgnoreCase);
        var renpyReport = text.Contains("I'm sorry, but an uncaught exception occurred.", StringComparison.OrdinalIgnoreCase)
            && text.Contains("While running game code", StringComparison.OrdinalIgnoreCase);
        if (renpyReport) return true;

        // File/line syntax must be accompanied by another report marker. A
        // character discussing an error or quoting a filename remains text.
        var exception = ExceptionLine.IsMatch(text);
        if (traceback && exception) return true;
        return PythonFrame.IsMatch(text)
            && (traceback || exception || text.Contains(", in script", StringComparison.OrdinalIgnoreCase));
    }
}
