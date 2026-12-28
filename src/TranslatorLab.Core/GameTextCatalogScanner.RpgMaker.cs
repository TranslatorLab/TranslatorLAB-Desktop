using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed partial class GameTextCatalogScanner
{
    private static bool IsRpgMakerReadme(string root, string webRoot, string path)
    {
        var parent = Path.GetDirectoryName(path);
        return (string.Equals(parent, root, StringComparison.OrdinalIgnoreCase)
                || string.Equals(parent, webRoot, StringComparison.OrdinalIgnoreCase))
            && Regex.IsMatch(Path.GetFileName(path), @"^(?:[a-z0-9]+[-_])?read[-_ ]?me(?:[-_.][a-z0-9-]+)?\.txt$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string RpgMakerFieldKind(string database, string field) => field.ToLowerInvariant() switch
    {
        "name" or "nickname" when database.Equals("Actors", StringComparison.OrdinalIgnoreCase) => "name",
        "profile" or "description" or "desc" or "help" or "tooltip" => "description",
        _ => "ui"
    };

    private static readonly Regex RpgMakerNameEdges = new(
        @"^(?:\\C\[\d+\]\s*)+|(?:\s*\\C\[\d+\])+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static void AddRpgMakerName(string text, string context, string source,
        string node, ICollection<CatalogEntry> entries)
    {
        // Match the bridge's presentation key. The visual frame (colors
        // and spacing) stays at the display site, never in the name key.
        var body = RpgMakerNameEdges.Replace(text.Trim(), "").Trim();
        if (body.IndexOfAny(['\\', '[', ']', '{', '}', '<', '>', '\r', '\n']) < 0
            && !Regex.IsMatch(body, @"%\d") && RpgMakerTextSyntax.HasVisibleName(body))
            AddCandidate(entries, "name", body, context, source, node, rpgMakerEvent: true);
    }

    private static void AddRpgMakerLine(string text, string context, string source, string node,
        ICollection<CatalogEntry> entries)
    {
        // In MV a YEP name box is often an entire 401 continuation. Collect
        // the literal name, never a variable, face asset or the control itself.
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i > 0 && text[i - 1] == '\\'
                || !RpgMakerTextSyntax.TryReadNameBox(text, i, out var box)) continue;
            AddRpgMakerName(text.Substring(i + box.PrefixLength, box.BodyLength),
                "event:show-text", source, node, entries);
            i += box.Length - 1;
        }
        // Keep the exact original for mixed name + dialogue. The visibility
        // check excludes name-only lines from story chapters.
        AddCandidate(entries, "dialogue", text, context, source, node, rpgMakerEvent: true);
    }

    private static void ScanRpgMakerMvCommand(string value, string source, string node, ICollection<CatalogEntry> entries)
    {
        // command356 uses a literal space. U+00A0 inside one argument is text.
        var args = value.Split(' ');
        string? text = args switch
        {
            ["ShowInfo" or "インフォ表示", var label, ..] => label,
            ["LL_InfoPopupWIndowMV", "showWindow", var label, ..] => label,
            _ => null
        };
        if (args.Length > 1 && args[0].Equals("D_TEXT", StringComparison.OrdinalIgnoreCase))
        {
            int count = args.Length - 1;
            if (count > 1 && double.TryParse(args[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out _)) count--;
            text = string.Join(' ', args, 1, count);
        }
        if (text != null)
            AddCandidate(entries, "ui", text, "event:plugin-command", source, node, rpgMakerEvent: true);
    }

    private enum RpgMakerDisplayPlugin { None, EventInformation, SkillTree }

    // EventInformation only reads the contiguous comment block at the
    // beginning of a map event page. ASCII/ideographic spaces split commands,
    // but NBSP belongs to the label. The bridge looks up ordinary spaces.
    private static void ScanRpgMakerEventInformation(JsonElement list, string path, string source,
        ICollection<CatalogEntry> entries, CancellationToken token)
    {
        int index = 0;
        foreach (var command in list.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("code", out var code)
                || code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out var id) || id is not (108 or 408))
                break;
            var position = index++;
            if (!command.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Array
                || !TryGetJsonArrayElement(parameters, 0, out var value) || value.ValueKind != JsonValueKind.String)
                continue;
            var comment = value.GetString()!;
            if (comment.Length > MaximumCatalogTextChars || !comment.Contains("info", StringComparison.OrdinalIgnoreCase))
                continue;
            int info = 0;
            foreach (var part in comment.Split([' ', '\u3000'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Length < 5 || part[4] is not (':' or '：' or ',')
                    || !part.StartsWith("info", StringComparison.OrdinalIgnoreCase)) continue;
                var label = part.AsSpan(5);
                var end = label.IndexOfAny(':', '：', ',');
                if (end >= 0) label = label[..end];
                AddRpgMakerDisplayLabel(label.ToString().Replace('\u00a0', ' '), "plugin:EventInformation",
                    source, $"{path}[{position}].parameters[0]:info[{info++}]", entries);
            }
        }
    }

    // FTKR uses drawText or drawTextEx once per line. Also keep the whole
    // description for standard help windows and other consumers.
    private static void ScanRpgMakerSkillLines(string text, string path, string source,
        ICollection<CatalogEntry> entries, CancellationToken token)
    {
        if (!text.Contains('\n') || text.Length > MaximumCatalogTextChars) return;
        int index = 0;
        foreach (var line in text.Split('\n'))
        {
            token.ThrowIfCancellationRequested();
            AddRpgMakerDisplayLabel(line, "plugin:FTKR_SkillTreeSystem", source, $"{path}:line[{index++}]", entries);
        }
    }

    // Exclude scripts and bare RPG Maker formulas even when they contain
    // whitespace. Captions that describe an effect may include a formula.
    private static readonly Regex RpgMakerNonDisplayValue = new(
        @"\A(?:(?:a|b|v|Math|this)\.|(?:return|function|var|let|const)\s|\w*_\w*\z|[A-Za-z_$][\w$.]*(?:\(|\s*=))",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static void AddRpgMakerDisplayLabel(string text, string context, string source,
        string node, ICollection<CatalogEntry> entries)
    {
        text = text.Trim();
        if (text.Length is 0 or > MaximumCatalogTextChars || bool.TryParse(text, out _)
            || text is "null" or "undefined" || text.StartsWith('$') || text.StartsWith('#')
            || text.StartsWith('{') || text.StartsWith("//", StringComparison.Ordinal)
            || RpgMakerNonDisplayValue.IsMatch(text)) return;
        AddCandidate(entries, "ui", text, context, source, node, rpgMakerEvent: true);
    }

    // Of the structs used by TMSoloMenu only battle parameters and free
    // texts actually draw .name. Rate structs store IDs there instead.
    private static bool RpgMakerSoloMenuLabel(string field, JsonElement value) =>
        field is "menuMhp" or "menuMmp" or "menuAtk" or "menuDef" or "menuMat" or "menuMdf"
            or "menuAgi" or "menuLuc" or "menuHit" or "menuEva" or "menuCri" or "menuCev" or "menuMev"
            or "menuMrf" or "menuCnt" or "menuHrg" or "menuMrg" or "menuTrg" or "menuTgr" or "menuGrd"
            or "menuRec" or "menuPha" or "menuMcr" or "menuTcr" or "menuPdr" or "menuMdr" or "menuFdr"
            or "menuExr" or "freeText1" or "freeText2" or "freeText3" or "freeText4" or "freeText5"
            or "freeText6" or "freeText7" or "freeText8" or "freeText9" or "freeText10"
        && value.TryGetProperty("width", out var width) && width.ValueKind is JsonValueKind.String or JsonValueKind.Number
        && double.TryParse(width.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var pixels)
        && double.IsFinite(pixels) && pixels > 0;

    // Plugin parameters often contain nested, stringified JSON, including
    // arrays of stringified structs. Only a leaf with a display role can pass.
    private static void ScanRpgMakerPluginFields(JsonElement value, string path, string field,
        string context, string source, ICollection<CatalogEntry> entries, int depth = 0)
    {
        if (depth > 24) return;
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                var key = property.Name;
                if (key == "name" && property.Value.ValueKind == JsonValueKind.String
                    && context.Equals("plugin:TMSoloMenu", StringComparison.OrdinalIgnoreCase)
                    && (depth == 1 || depth == 2 && path.EndsWith(":json", StringComparison.Ordinal))
                    && RpgMakerSoloMenuLabel(field, value))
                {
                    AddRpgMakerDisplayLabel(property.Value.GetString()!, context, source, path + ".name", entries);
                    continue;
                }
                if ((field.EndsWith("HelpTexts", StringComparison.OrdinalIgnoreCase) || field == "helpCalcTexts")
                    && key is "end" or "timeup" or "prestart") key = "helpText";
                ScanRpgMakerPluginFields(property.Value, JsonPropertyPath(path, property.Name), key,
                    context, source, entries, depth + 1);
            }
            return;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
                ScanRpgMakerPluginFields(item, $"{path}[{index++}]", field, context, source, entries, depth + 1);
            return;
        }
        if (value.ValueKind != JsonValueKind.String) return;
        var text = value.GetString()!.Trim();
        if (text.Length == 0) return;
        if (depth < 12 && TryParseNestedJson(text, out var nested))
        {
            using (nested)
                ScanRpgMakerPluginFields(nested.RootElement, path + ":json", field, context, source, entries, depth + 1);
            return;
        }
        if (text.Length > MaximumCatalogTextChars || text[0] == '{' || text.StartsWith("[{\"", StringComparison.Ordinal)
            || text.StartsWith("[\"", StringComparison.Ordinal)) return;
        var kind = RpgMakerParameterKind(field, context, path);
        if (kind == null) return;
        if (text.Length > 1 && text[0] == '"' && text[^1] == '"')
        {
            try { text = JsonSerializer.Deserialize<string>(text)?.Trim() ?? ""; }
            catch (JsonException) { /* a quoted line of dialogue */ }
        }
        if (text.Length == 0 || bool.TryParse(text, out _) || text is "null" or "undefined"
            || text.StartsWith("$game", StringComparison.Ordinal) || text.StartsWith("$data", StringComparison.Ordinal)
            || text.StartsWith("this.", StringComparison.Ordinal) || text.StartsWith("function(", StringComparison.Ordinal)
            || text.StartsWith("return ", StringComparison.Ordinal)
            || Regex.IsMatch(text, @"^(?:#[a-f0-9]{3,8}|rgba?\(.*\))$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase))
            return;
        AddCandidate(entries, kind, text, context, source, path, rpgMakerEvent: true);
    }

    private static string? RpgMakerParameterKind(string field, string context, string path)
    {
        if (field.Length > 200) return null;
        // A status template's "text" is a layout selector such as name or hp.
        if (context.StartsWith("plugin:FTKR_CSS_", StringComparison.OrdinalIgnoreCase)
            && path.Contains(".statusList", StringComparison.OrdinalIgnoreCase)) return null;
        var key = Regex.Replace(field.ToLowerInvariant(), @":(?:str|struct|string|note|array)$", "");
        key = Regex.Replace(key, @"[ _\-:]+", "");
        if (key is "speaker" or "speakername") return "name";
        if (key is "displayname" or "commandname" or "optionname" or "spotname" or "travelname"
            or "recipename" or "erostaname" or "endname" or "battlevoicenameatoption"
            or "greedcommand" or "goldoverlap" or "displaygetsp" or "オプション名称"
            || key.EndsWith("displayname", StringComparison.Ordinal)
            || context.StartsWith("plugin:CBR_", StringComparison.Ordinal) && Regex.IsMatch(key, @"^txtsubject\d+$")
            || context == "plugin:NYA_InfoMenuWindow2" && key is "titlemapname" or "titleplaytime"
            || context == "plugin:Vitsuno_Difficulty" && Regex.IsMatch(key, @"^\d+name$")
            || context == "plugin:ItemDescription" && key is "enchant" or "resist" or "weak" or "hit"
                or "eva" or "cri" or "cev" or "mev" or "mrf" or "cnt" or "hrg" or "mrg" or "trg") return "ui";
        if (key.StartsWith("script", StringComparison.Ordinal) || key.EndsWith("script", StringComparison.Ordinal)
            || ContainsAny(key, "filename", "filepath", "picture", "image", "audio", "sound", "condition",
            "formula", "eval", "color", "width", "height", "offset", "keycode", "variableid",
            "fontface", "fontsize", "alignment", "actorstatus", "windowskin", "internal")) return null;
        if (key is "titleforlist" or "task" or "tasks" or "info" or "objective" or "objectives"
            || Regex.IsMatch(key, @"(?:texts?|messages?|label|title|description[s]?|tooltip|help|caption|header|prompt|format|テキスト|説明文|メッセージ)(?:num|\d+)?$"))
            return "ui";
        return null;
    }

    // Walk only quoted literal arguments. Do not evaluate JavaScript or
    // translate the constant prefix of a concatenation or template.
    private static readonly Regex RpgMakerJsCall = new(
        @"\G(?<![\w$])(?<call>\$gameMessage\s*\.\s*(?:addText|add|setSpeakerName|setChoices)|TickerManager\s*\.\s*show|addText|drawText(?:Ex)?|showText|setText|setMessage|setTitle|setHelp|setTooltip|addCommand)\s*\(\s*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static void AddObviousJavaScriptText(string line, string context, string source,
        string node, ICollection<CatalogEntry> entries)
    {
        bool blockComment = false;
        AddObviousJavaScriptText(line, context, source, node, entries, ref blockComment);
    }

    private static void AddObviousJavaScriptText(string line, string context, string source,
        string node, ICollection<CatalogEntry> entries, ref bool blockComment)
    {
        int cursor = 0;
        while (cursor < line.Length)
        {
            if (blockComment)
            {
                int end = line.IndexOf("*/", cursor, StringComparison.Ordinal);
                if (end < 0) return;
                cursor = end + 2;
                blockComment = false;
                continue;
            }
            if (line[cursor] == '/' && cursor + 1 < line.Length)
            {
                if (line[cursor + 1] == '/') return;
                if (line[cursor + 1] == '*') { blockComment = true; cursor += 2; continue; }
            }
            if (line[cursor] is '\'' or '"' or '`')
            {
                ReadRpgMakerLiteral(line, ref cursor, out _);
                continue;
            }
            if (line[cursor] is not ('$' or 'T' or 'a' or 'd' or 's')) { cursor++; continue; }
            var match = RpgMakerJsCall.Match(line, cursor);
            if (!match.Success || match.Index != cursor) { cursor++; continue; }
            cursor += match.Length;
            var call = match.Groups["call"].Value;
            if (call.EndsWith("setChoices", StringComparison.Ordinal))
            {
                int i = cursor;
                if (i == line.Length || line[i++] != '[') continue;
                var choices = new List<string>();
                while (true)
                {
                    if (!ReadRpgMakerLiteral(line, ref i, out var choice))
                    {
                        choices.Clear();
                        break;
                    }
                    choices.Add(choice);
                    if (i >= line.Length || line[i] != ',') break;
                    i++;
                }
                if (choices.Count == 0 || i >= line.Length || line[i++] != ']') continue;
                while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
                if (i == line.Length || line[i] is not (',' or ')')) continue;
                for (int j = 0; j < choices.Count; j++)
                    AddCandidate(entries, "menu", choices[j], "event:script-choices", source, $"{node}:choice[{j}]", rpgMakerEvent: true);
                cursor = i;
                continue;
            }
            if (!ReadRpgMakerLiteral(line, ref cursor, out var text)
                || cursor >= line.Length || line[cursor] is not (',' or ')')) continue;
            if (call.EndsWith("setSpeakerName", StringComparison.Ordinal))
                AddRpgMakerName(text, "event:show-text", source, node, entries);
            else if (call.StartsWith("$gameMessage", StringComparison.Ordinal) || call == "showText")
                AddRpgMakerLine(text, context, source, node, entries);
            else
                AddCandidate(entries, "ui", text, context, source, node, rpgMakerEvent: true);
        }
    }

    private static bool ReadRpgMakerLiteral(string line, ref int cursor, out string text)
    {
        text = "";
        while (cursor < line.Length && char.IsWhiteSpace(line[cursor])) cursor++;
        if (cursor == line.Length || line[cursor] is not ('\'' or '"' or '`')) return false;
        var quote = line[cursor++];
        int start = cursor;
        while (cursor < line.Length)
        {
            char ch = line[cursor++];
            if (ch == '\\' && cursor < line.Length) { cursor++; continue; }
            if (ch != quote) continue;
            text = UnescapeQuotedText(line[start..(cursor - 1)]);
            while (cursor < line.Length && char.IsWhiteSpace(line[cursor])) cursor++;
            return quote != '`' || !text.Contains("${", StringComparison.Ordinal);
        }
        return false;
    }
}
