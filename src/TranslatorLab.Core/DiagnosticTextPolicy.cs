using System.Text.RegularExpressions;

namespace TranslatorLab.App;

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

    // Ren'Py serializes deferred parse errors without a traceback. Require
    // the script location, message, source excerpt and its own caret line.
    private static readonly Regex ParseReport = new(
        @"\A[ \t]*File[ \t]+""[^""\r\n]+\.rpym?c?""[ \t]*,[ \t]*line[ \t]+(?:[0-9]+|\{[0-9]+\}):[^\r\n]+\r?\n[^\r\n]+\r?\n[ \t]*\^+[ \t]*\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(250));

    internal static bool IsRenPyParseReport(string? text) =>
        text != null && text.Contains('^') && text.Contains('\n') && ParseReport.IsMatch(text.Trim());

    private static readonly Regex LintHeader = new(
        @"\ARen'Py[ \t]+[0-9]+(?:\.[0-9]+){2,}[ \t]+lint report,[ \t]+generated at:",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static bool IsRenPyLintHeader(string text) => LintHeader.IsMatch(text.TrimStart());

    internal static bool IsDiagnosticText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var traceback = text.Contains("Traceback (most recent call last):", StringComparison.OrdinalIgnoreCase)
            || text.Contains("-- Full Traceback", StringComparison.OrdinalIgnoreCase);
        var renpyReport = text.Contains("I'm sorry, but an uncaught exception occurred.", StringComparison.OrdinalIgnoreCase)
            && text.Contains("While running game code", StringComparison.OrdinalIgnoreCase);
        if (renpyReport || IsRenPyParseReport(text)) return true;

        // File/line syntax must be accompanied by another report marker. A
        // character discussing an error or quoting a filename remains text.
        var exception = ExceptionLine.IsMatch(text);
        if (traceback && exception) return true;
        return PythonFrame.IsMatch(text)
            && (traceback || exception || text.Contains(", in script", StringComparison.OrdinalIgnoreCase));
    }
}
