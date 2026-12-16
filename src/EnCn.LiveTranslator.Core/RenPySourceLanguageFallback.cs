using System.Text;
using System.Text.RegularExpressions;

namespace EnCn.LiveTranslator.App;

/// <summary>Generates ordinary Ren'Py dialogue translations from the selected source layer.</summary>
internal static class RenPySourceLanguageFallback
{
    internal static string RelativePath(string languageName) => $"game/tl/{languageName}/zz_live_translator_source_fallback.rpy";

    internal static byte[] Render(string languageName, RenPySourceLanguageLayer? layer)
    {
        if (!Regex.IsMatch(languageName, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Invalid native language identifier.", nameof(languageName));
        var result = new StringBuilder("# EN-CN Live Translator selected source-language fallback v1.\n");
        result.Append("# Source dialogue is retained until a native string translation is available.\n");
        if (layer is not null)
        {
            result.Append("# Selected source language: ").Append(layer.LanguageName).Append('\n');
            foreach (var block in layer.DialogueBlocks)
            {
                if (!Regex.IsMatch(block.Identifier, @"\A[A-Za-z_][A-Za-z0-9_.]*\z", RegexOptions.CultureInvariant))
                    throw new InvalidDataException("The source-language layer contains an unsupported translation identifier.");
                result.Append("\ntranslate ").Append(languageName).Append(' ').Append(block.Identifier).Append(":\n");
                foreach (var line in block.Statements)
                {
                    if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith('#'))
                        throw new InvalidDataException("A source-language statement escapes its dialogue block.");
                    result.Append(line).Append('\n');
                }
            }
        }
        return new UTF8Encoding(false).GetBytes(result.ToString());
    }
}
