using System.Text.Json.Serialization;

namespace EnCn.LiveTranslator.App;

/// <summary>Visible original DOM references only; never instructions or executable page content.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record BrowserTranslationContext(
    [property: JsonPropertyName("title")] [property: JsonRequired] string Title,
    [property: JsonPropertyName("scope")] [property: JsonRequired] string Scope,
    [property: JsonPropertyName("kind")] [property: JsonRequired] string Kind,
    [property: JsonPropertyName("page")] [property: JsonRequired] string Page,
    [property: JsonPropertyName("block")] [property: JsonRequired] string Block,
    [property: JsonPropertyName("before")] [property: JsonRequired] string Before,
    [property: JsonPropertyName("after")] [property: JsonRequired] string After)
{
    internal const string PromptProfile = "browser-context-v1";

    internal void Validate()
    {
        static bool Valid(string? value, int maximum) => value is not null && value.Length <= maximum
            && !value.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t'));
        if (!Valid(Title, 256) || Scope is not ("game" or "article" or "comment" or "page")
            || Kind is not ("prose" or "dialogue" or "choice" or "ui" or "name")
            || !Valid(Page, 12000) || !Valid(Block, 4000) || !Valid(Before, 2000) || !Valid(After, 2000))
            throw new InvalidDataException("网页上下文无效或过长。");
    }

    // A legacy item in a mixed batch gets only its own visible source, not another item's page.
    internal static BrowserTranslationContext SourceOnly(string text) => new("", "page", "prose", "", text, "", "");

    /// <summary>A split target must not also be supplied as a complete sentence in its references.</summary>
    internal BrowserTranslationContext ForSplitPart(string source, string previousPart, string followingPart)
    {
        var block = Block.Trim();
        // The DOM caller may include ordinal/speaker labels around the block. Remove only
        // the exact supplied complete block; never guess page boundaries with a regex.
        // An absent/abridged block cannot prove which page range belongs to the target.
        var exactBlock = block.Length is > 0 and < 4000 && !block.Contains("[上下文已节选]", StringComparison.Ordinal);
        // In the browser-context-v1 DOM contract an explicitly empty Block means
        // the frontend already excluded the complete current row by DOM identity.
        // Check the whole original item only; matching a common short piece would
        // unnecessarily erase unrelated, valid page context.
        var page = Block.Length == 0
            ? source.Trim().Length > 0 && Page.Contains(source.Trim(), StringComparison.Ordinal) ? "" : Page
            : exactBlock && Page.Contains(block, StringComparison.Ordinal)
                ? Page.Replace(block, "", StringComparison.Ordinal) : "";
        var before = exactBlock ? Before.Replace(block, "", StringComparison.Ordinal) : Before;
        var after = exactBlock ? After.Replace(block, "", StringComparison.Ordinal) : After;
        return this with { Page = page, Block = "",
            Before = Edge(Join(before, previousPart), 2000, keepEnd: true),
            After = Edge(Join(followingPart, after), 2000, keepEnd: false) };
    }

    private static string Join(string first, string second) => first.Length == 0 ? second
        : second.Length == 0 ? first : first + "\n" + second;
    private static string Edge(string text, int maximum, bool keepEnd)
    {
        if (text.Length <= maximum) return text;
        if (keepEnd)
        {
            var start = text.Length - maximum;
            if (char.IsLowSurrogate(text[start])) start++;
            return text[start..];
        }
        if (char.IsHighSurrogate(text[maximum - 1])) maximum--;
        return text[..maximum];
    }
}
