using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

// Read only packaged display text. This parser never loads a browser, executes
// JavaScript, follows a URL, or treats a save/config directory as game content.
internal sealed record WebGameCatalog(IReadOnlyList<string> Texts, IReadOnlyDictionary<string, string> Chinese, bool Tavern)
{
    internal static WebGameCatalog Read(string file, CancellationToken token) => new Reader(token).Read(file, true);
    internal static WebGameCatalog ReadSource(string file, CancellationToken token) => new Reader(token).Read(file, false);

    private static Regex Pattern(string expression) => new(expression,
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
    private static readonly Regex Tags = Pattern(@"<(?:!--[\s\S]*?--|/?[a-z][a-z0-9:\-]*(?:[^>'""]|'[^']*'|""[^""]*"")*)>");
    private static readonly Regex Attributes = Pattern(@"(?:^|\s)(?<key>title|aria-label|alt|placeholder|src)\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')");
    private static readonly Regex TableStart = Pattern(@"\A\s*window\.TavernWords\s*=\s*");
    private static readonly Regex Slot = Pattern(@"\{(?:#\d+|[a-z_][a-z_0-9.]*)\}|</?you>");
    private static readonly Regex Private = Pattern(
        @"(?:https?|file|wss?)://|(?:data|javascript|blob):|[a-z]:[\\/]|[a-z0-9._+-]+@[a-z0-9.-]+\.[a-z]{2,}" +
        @"|\b(?:password|passwd|api[-_ ]?key|secret|access[-_ ]?token|authorization|auth[-_ ]?token|cookie)\s*[:=]" +
        @"|\b(?:bearer\s+\S+|sk-[A-Za-z0-9_\-]{12,})|[a-z0-9+/]{75}|\\[\\/]|(?<!\s)\.(?:png|webp|jpe?g|gif|svg|mp[34]|webm|wav|ogg|exe|js|json|css|safetensors)(?:$|[?#])");
    private static readonly Regex Code = Pattern(
        @"(?:^|[\s:])(?:bg|text|grid|flex|rounded|border|ring|shadow|hover|px|py|font|leading|items|justify|animate|opacity|transition|stroke)-[a-z0-9\[]" +
        @"|(?:var|rgb|rgba|url|calc|querySelector)\(|\b(?:position|font-size|font-family|z-index|max-width|min-width|max-height|min-height|display|flex-direction|margin|padding|background|border-radius):" +
        @"|=>|</?(?:script|style|body|iframe|div|span|input|button)\b|\b(?:const|var|let|function) [\w$]+\s*[=(]|(?:window|document|localStorage|console)\.[a-z]" +
        @"|\b(?:void main|attribute vec\d|class_type|stack trace|node_modules|unexpected token|referenceerror|typeerror)\b|\$\{");
    private static readonly Regex Visual = Pattern(
        @"\b(?:masterpiece|score_[0-9]|jpeg artifacts|lowres|highly detailed|depth of field|photorealistic|looking_at_viewer|zoomed out|everyone fully in frame)\b" +
        @"|(?:side|rear|front|three-quarter|wide|medium|close-up|low angle|full body|overhead) (?:view|shot),|(?:^|, )\d+(?:girl|boy|woman|man)s?,");
    // An element can sit inside a wardrobe or stat definition without
    // making every nested label a rendering parameter. Restrict propagation
    // to known non-display subtrees, separately from direct field names.
    private static readonly Regex NotDisplay = Pattern(
        @"(?:imageTags|prompt|sampler|negative|credential|apiKey|password|secret|texture|videoIn|imageBase|firstFrame|lastFrame|accessToken)" +
        @"|\A(?:inputs|headers|config|picActions|sketches|images?|videos?|camera|pose|url|style|pov|voyeur|ComfyUI|authorization|auth|cookies?)\z");
    private static readonly Regex LabelsOnly = Pattern(@"\A(?:workflows?|links|models)\z");
    private static readonly Regex Fragments = Pattern(
        @"\A(?:[.#][A-Za-z_][\w-]+(?: [.#\w:.-]+)*|</?svg>|[a-z0-9]+(?:-[a-z0-9]+){2,}|\{#\d+\}\.[a-z0-9_.\-]+|[\w.]*_[\w.{}#]+|(?:\{#\d+\})?px)\z" +
        @"|\bapi\.\w+\b|non-minified dev environment|\b(?:className|scrollHeight|querySelector|node_modules|__proto__)\b|[\w]+_[a-zA-Z]+_[\w]+|\A[A-Za-z]+Error\z|\A[a-z_]+=.*\{#\d+\}|\{(?:patron2?|name|short)\.look\}");
    private static readonly Regex VisualWeight = Pattern(@"\([a-z0-9_ ]+:\d+\.\d+\)");
    private static readonly Regex Identifier = Pattern(@"\A(?:[a-z0-9_.-]*_[a-z0-9_.-]*|[a-z0-9_]+(?:\.[a-z0-9_]+)+|(?:[a-z0-9_]*\{#\d+\})+[a-z0-9_]*)\z");
    private static readonly Regex Space = Pattern(@"\s+");
    private static readonly Regex Fields = Pattern(
        @"\A(?:children|title|aria-label|alt|placeholder|innerText|textContent|innerHTML|label|choiceLabel|choiceDescription|sentence|dialogue|tooltip|" +
        @"line|words|spoken|said|text|logText|description|blurb|hint|message|name|caption|body|log|desc|summary|effect|note|heading|reason|taglines|backstories|lines|" +
        @"them|you|say|reply|stopLine|soldier|bard|rogue|tobias|dorian|sellsword|merchant|about|bio|alert|confirm|toast|notify|addLog|pushLog|showMessage|setText|setTitle|button)\z");
    private static readonly Regex Blocked = Pattern(
        @"(?:image|prompt|video|workflow|sampler|camera|firstFrame|lastFrame|checkpoint|negative|texture|sprite|angle|lighting|framing|outfit|safetensor|comfy|password|secret|token|credential|apikey|authorization|cookie)" +
        @"|^(?:api|config|headers|url|href|src|className|style|class|color|code|id|key|tags|source|type|as|kind|response|emotion|look|pose|hair|pic|pov|voyeur|prefix|path|debug|error|console|throw|links|css)$");
    private static readonly Regex NameRef = Pattern(@"\A[a-zA-Z_][a-zA-Z_0-9-]*\.js\z");

    private static readonly Regex ExcludedScript = Pattern(@"(?:\A|[-_])(?:backup|bak|old|copy|server|secret|config|comfyui|credentials|saves?)(?:[-_.]|\d)");

    private sealed class Reader(CancellationToken token)
    {
        private readonly List<string> _texts = [];
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _zh = new(StringComparer.Ordinal);
        private long _remaining = 64L << 20;
        private int _files;
        private bool _tavern;

        internal WebGameCatalog Read(string input, bool includeTable)
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(input);
            var root = Path.GetDirectoryName(path) ?? throw new InvalidDataException();
            var html = ReadUtf8(path, 24 << 20);
            var scripts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inline = Html(html, scripts);
            _tavern = scripts.Contains("game.js") && scripts.Contains("content.js")
                && (scripts.Contains("business.js") || scripts.Contains("zh-data.js"));
            if (_tavern)
            {
                foreach (var name in new[] { "content.js", "patrons.js", "business.js", "game.js" })
                {
                    var source = Path.Combine(root, name);
                    if (scripts.Contains(name) && File.Exists(source)) JavaScript(ReadUtf8(source, 8 << 20));
                }
                if (scripts.Contains("events.js"))
                {
                    foreach (var area in new[] { "", "characters", "jobs", "patrons" })
                    {
                        var folder = Path.Combine(root, "events", area);
                        if (!Directory.Exists(folder)) continue;
                        CheckPath(folder);
                        foreach (var source in Directory.EnumerateFiles(folder, "*.js").Take(257).Order(StringComparer.Ordinal))
                        {
                            var name = Path.GetFileName(source);
                            if (name.StartsWith('_') || !NameRef.IsMatch(name) || ExcludedScript.IsMatch(name)) continue;
                            JavaScript(ReadUtf8(source, 8 << 20), name.StartsWith("tl_", StringComparison.OrdinalIgnoreCase));
                        }
                    }
                }
                var dictionary = Path.Combine(root, "zh-data.js");
                if (includeTable && scripts.Contains("zh-data.js") && File.Exists(dictionary))
                    ReadTable(ReadUtf8(dictionary, 16 << 20));
            }
            else
            {
                foreach (var (start, length) in inline)
                {
                    var script = html.Substring(start, length);
                    if (script.Contains(".jsx(", StringComparison.Ordinal) || script.Contains(".jsxs(", StringComparison.Ordinal))
                        JavaScript(script);
                }
            }
            return new(_texts, _zh, _tavern);
        }

        private static void CheckPath(string file)
        {
            for (string? current = file; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Web game files must not use links.");
        }

        private string ReadUtf8(string path, int limit)
        {
            token.ThrowIfCancellationRequested();
            CheckPath(path);
            using var stream = File.OpenRead(path);
            if (++_files > 256 || stream.Length > limit || (_remaining -= stream.Length) < 0)
                throw new InvalidDataException("Web game text exceeds the local scan limit.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        }

        // Keep the source spelling and in-game slots. A translation with a
        // missing slot must not silently suppress a fresh translation request.
        private void ReadTable(string source)
        {
            var prefix = TableStart.Match(source);
            if (!prefix.Success) return;
            var body = source.AsMemory(prefix.Length).TrimEnd();
            if (!body.IsEmpty && body.Span[^1] == ';') body = body[..^1];
            try
            {
                using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 4 });
                if (json.RootElement.ValueKind != JsonValueKind.Object) return;
                foreach (var row in json.RootElement.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    if (row.Value.ValueKind != JsonValueKind.String) continue;
                    var original = row.Name.Trim();
                    var translated = row.Value.GetString()!.Trim();
                    if (!Visible(original)) continue;
                    Add(original);
                    if (Safe(translated) && translated != original && (Han(translated) || !Slot.Replace(translated, "").Any(char.IsAsciiLetter)) &&
                        Slot.Matches(original).Select(x => x.Value).Order(StringComparer.Ordinal)
                        .SequenceEqual(Slot.Matches(translated).Select(x => x.Value).Order(StringComparer.Ordinal)))
                        _zh.TryAdd(original, translated);
                }
            }
            catch (JsonException) { /* Optional data must not disable the English game. */ }
        }

        private static bool Han(string value) => value.Any(c => c is >= '\u3400' and <= '\u9fff');
        private static bool Safe(string s) => s.Length is > 0 and <= 6000 &&
            !s.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) &&
            !Private.IsMatch(s) && !Code.IsMatch(s) && !Visual.IsMatch(s);

        private static bool Visible(string s)
        {
            if (!Safe(s) || Han(s) || Identifier.IsMatch(s) || Fragments.IsMatch(s)) return false;
            // Weighted tags describe generated media. An explanatory help
            // sentence can quote one of them without being a prompt itself.
            if (VisualWeight.IsMatch(s) && !(char.IsAsciiLetterUpper(s[0]) && s.Contains(". "))) return false;
            var literal = s.Contains('{') ? Slot.Replace(s, "") : s;
            if (!literal.Any(char.IsAsciiLetter)) return false;
            if (!literal.Contains(' ') && literal.Length > 3 && char.IsAsciiLetterLower(literal[0]) && literal.All(char.IsAsciiLetterOrDigit)
                && literal.Skip(1).Any(char.IsAsciiLetterUpper) && literal.Any(char.IsAsciiLetterLower)) return false;
            return true;
        }

        private void Add(string value)
        {
            if (_texts.Count >= 100000) throw new InvalidDataException("Too many web game strings.");
            if (_seen.Add(value)) _texts.Add(value);
        }

        private void Display(string value, bool explicitField, string field = "")
        {
            value = value.Trim();
            if (value.Length == 0 || value.Length > 6000) return;
            if (!explicitField && (value.Length < 12 || !value.Contains(' ') ||
                !value.Any(c => c is '.' or '!' or '?' or '…' or '—' or '"' or '“' or '”'))) return;
            if (!Visible(value) || field == "reason" && !value.Contains(' ')) return;
            if (field == "name" && value.Contains('-') && value.All(c => char.IsAsciiLetterLower(c) || c == '-')) return;
            // Calls such as log(message, severity) and event branches carry
            // machine state in adjacent arguments. Do not translate those IDs.
            if (_tavern && field is "log" or "note" or "say" or "them" or "you" or "text" or "reply" &&
                value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))) return;
            if (field is not ("hint" or "label" or "children") && value.Count(c => c == ',') >= 2 && !value.Any(c => c is '.' or '!' or '?' or '…' or '"' or '“' or '”')
                && (char.IsAsciiLetterLower(value[0]) || value.Contains('_'))) return;
            Add(value);
        }

        private List<(int Start, int Length)> Html(string html, HashSet<string> scripts)
        {
            var inline = new List<(int, int)>();
            int start = 0;
            bool visible = false, title = false;
            for (int cursor = 0; cursor < html.Length;)
            {
                token.ThrowIfCancellationRequested();
                var tag = Tags.Match(html, cursor);
                if (!tag.Success) break;
                if (visible || title)
                    Display(Space.Replace(WebUtility.HtmlDecode(html[start..tag.Index]), " "), true);
                var text = tag.Value;
                cursor = start = tag.Index + tag.Length;
                if (text.StartsWith("<!--", StringComparison.Ordinal)) continue;
                var name = text[1..].Split([' ', '\t', '\r', '\n', '>', '/'], 2)[0].ToLowerInvariant();
                if (text.StartsWith("</", StringComparison.Ordinal))
                {
                    if (text.StartsWith("</title", StringComparison.OrdinalIgnoreCase)) title = false;
                    if (text.StartsWith("</body", StringComparison.OrdinalIgnoreCase)) visible = false;
                    continue;
                }
                if (name == "body") visible = true;
                if (name == "title") title = true;
                bool external = false;
                foreach (Match m in Attributes.Matches(text))
                {
                    var value = WebUtility.HtmlDecode(m.Groups["v"].Value);
                    if (m.Groups["key"].Value.Equals("src", StringComparison.OrdinalIgnoreCase))
                    {
                        if (name == "script") { external = true; scripts.Add(value.StartsWith("./", StringComparison.Ordinal) ? value[2..] : value); }
                    }
                    else if (visible && name is not ("script" or "style")) Display(value, true);
                }
                if (name is not ("script" or "style" or "svg" or "noscript" or "textarea" or "code" or "pre")) continue;
                var end = html.IndexOf("</" + name, cursor, StringComparison.OrdinalIgnoreCase);
                if (end < 0) break;
                if (!external && name == "script") inline.Add((cursor, end - cursor));
                var close = html.IndexOf('>', end);
                if (close < 0) break;
                cursor = start = close + 1;
            }
            return inline;
        }

        private readonly record struct Scope(char Bracket, string Field, bool Blocked, bool LabelsOnly = false);
        private static bool CanStartRegex(string previous) =>
            previous is "" or "=" or ":" or "," or "(" or "{" or "[" or "!" or "|" or "&" or "?" or ";" or "return" or "case" or "=>";

        private void JavaScript(string script, bool localizedEvent = false)
        {
            var stack = new Stack<Scope>();
            var scope = new Scope('{', "", false);
            string previous = "", before = "", qualifier = "";
            int rounds = 0;
            for (int i = 0; i < script.Length;)
            {
                if ((++rounds & 2047) == 0) token.ThrowIfCancellationRequested();
                char c = script[i++];
                if (char.IsWhiteSpace(c)) continue;
                if (c == '/' && SkipSlash(script, ref i, CanStartRegex(previous))) continue;
                string current;
                if (c is '"' or '\'' or '\u0060')
                {
                    var value = Literal(script, ref i, c, 0);
                    var look = i;
                    while (look < script.Length && char.IsWhiteSpace(script[look])) look++;
                    var key = previous is "{" or "," && look < script.Length && script[look] == ':';
                    current = key ? value : "<literal>";
                    if (!key && !scope.Blocked && !Blocked.IsMatch(scope.Field) &&
                        (!scope.LabelsOnly || scope.Field == "label") &&
                        !(previous == "+" && Blocked.IsMatch(before)) &&
                        (!localizedEvent || scope.Field is "text" or "log" or "title" or "label" or "hint") &&
                        previous is not ("." or "import" or "from" or "===" or "!=="))
                        Display(value, Fields.IsMatch(scope.Field), scope.Field);
                }
                else if (char.IsAsciiLetterOrDigit(c) || c is '_' or '$')
                {
                    int start = i - 1;
                    while (i < script.Length && (char.IsAsciiLetterOrDigit(script[i]) || script[i] is '_' or '$')) i++;
                    current = i - start < 80 ? script[start..i] : "<identifier>";
                }
                else
                {
                    current = c.ToString();
                    if (c == '=' && i < script.Length && script[i] == '>') { i++; current = "=>"; }
                    else if (c is '=' or '!' && i < script.Length && script[i] == '=')
                    {
                        i++;
                        if (i < script.Length && script[i] == '=') i++;
                        current = c == '=' ? "===" : "!==";
                    }
                    else if (c == ':' && before is "{" or "," || c == '=')
                        scope = scope with { Field = previous };
                    else if (c is '{' or '[' or '(')
                    {
                        if (stack.Count >= 256) throw new InvalidDataException("Web game script nesting exceeds the scan limit.");
                        stack.Push(scope);
                        bool call = c == '(' && previous.Length != 0 && char.IsAsciiLetter(previous[0]);
                        var field = c == '{' ? "" : call ? previous : scope.Field;
                        var blocked = scope.Blocked || NotDisplay.IsMatch(scope.Field) ||
                            call && (previous is "fetch" or "require" or "eval" or "import" or "Error" or "RegExp" or "setItem" ||
                                before == "." && qualifier is "console" or "localStorage" or "sessionStorage");
                        scope = new(c, field, blocked, scope.LabelsOnly || LabelsOnly.IsMatch(scope.Field));
                    }
                    else if (c is '}' or ']' or ')')
                    {
                        if (stack.Count != 0) scope = stack.Pop();
                    }
                    else if (c == ';' || c == ',' && scope.Bracket == '{')
                        scope = scope with { Field = "" };
                }
                qualifier = before;
                before = previous;
                previous = current;
            }
        }

        // Skip comments and regular expressions, including escaped slashes
        // inside character classes. Neither is a source of interface strings.
        private static bool SkipSlash(string s, ref int i, bool allowRegex)
        {
            if (i == s.Length) return false;
            if (s[i] == '/')
            {
                var end = s.IndexOf('\n', i + 1);
                i = end < 0 ? s.Length : end + 1;
                return true;
            }
            if (s[i] == '*')
            {
                var end = s.IndexOf("*/", i + 1, StringComparison.Ordinal);
                i = end < 0 ? s.Length : end + 2;
                return true;
            }
            if (!allowRegex) return false;
            bool set = false;
            for (int k = i; k < s.Length && k - i < 16384; k++)
            {
                if (s[k] is '\n' or '\r') break;
                if (s[k] == '\\') { k++; continue; }
                if (s[k] == '[') set = true;
                else if (s[k] == ']') set = false;
                else if (s[k] == '/' && !set)
                {
                    i = k + 1;
                    while (i < s.Length && char.IsAsciiLetter(s[i])) i++;
                    return true;
                }
            }
            return false;
        }

        private static string Literal(string s, ref int i, char quote, int depth)
        {
            if (depth > 32) throw new InvalidDataException("Web game template nesting exceeds the scan limit.");
            var text = new StringBuilder();
            int slots = 0;
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == quote) return text.Length <= 6000 ? text.ToString() : "";
                if (c is '\n' or '\r' && quote != '\u0060') return "";
                if (quote == '\u0060' && c == '$' && i < s.Length && s[i] == '{')
                {
                    i++;
                    if (!Expression(s, ref i, depth + 1)) return "";
                    if (text.Length <= 6000) text.Append("{#").Append(slots++).Append('}');
                    continue;
                }
                if (c == '\\' && i < s.Length)
                {
                    c = s[i++];
                    if (c is '\r' or '\n')
                    {
                        if (c == '\r' && i < s.Length && s[i] == '\n') i++;
                        continue;
                    }
                    if (c is 'u' or 'x')
                    {
                        int length = c == 'u' ? 4 : 2;
                        bool braces = c == 'u' && i < s.Length && s[i] == '{';
                        if (braces)
                        {
                            i++;
                            length = s.IndexOf('}', i, Math.Min(7, s.Length - i)) - i;
                        }
                        if (length < 1 || i + length > s.Length ||
                            !int.TryParse(s.AsSpan(i, length), System.Globalization.NumberStyles.AllowHexSpecifier,
                                System.Globalization.CultureInfo.InvariantCulture, out var code) || code > 0x10ffff) return "";
                        i += length + (braces ? 1 : 0);
                        if (text.Length <= 6000)
                        {
                            if (code <= 0xffff) text.Append((char)code);
                            else text.Append(char.ConvertFromUtf32(code));
                        }
                        continue;
                    }
                    c = c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0', 'b' => '\b', 'f' => '\f', _ => c };
                }
                if (text.Length <= 6000) text.Append(c);
            }
            return "";
        }

        private static bool Expression(string source, ref int i, int depth)
        {
            int braces = 1;
            bool allowRegex = true;
            while (i < source.Length)
            {
                char c = source[i++];
                if (char.IsWhiteSpace(c)) continue;
                if (c == '/' && SkipSlash(source, ref i, allowRegex)) continue;
                if (c is '\'' or '"' or '\u0060') _ = Literal(source, ref i, c, depth);
                else if (c == '{') braces++;
                else if (c == '}' && --braces == 0) return true;
                allowRegex = c is '=' or ':' or ',' or '(' or '[' or '!' or '?' or ';';
            }
            return false;
        }
    }
}
