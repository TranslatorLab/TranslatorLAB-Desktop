using System.Globalization;

namespace TranslatorLab.App;

internal sealed record GameNameTerm(string Source, string Target);

/// <summary>
/// Resolves a bounded set of names actually present in this batch. Cache access
/// is exact-key lookup only; no cache enumeration, file reads or new translation.
/// </summary>
internal static class GameNameTerminology
{
    internal const int MaximumQueries = 512;
    internal const int MaximumTerms = 32;
    private const int MaximumNameCharacters = 80;
    private const int MaximumNameWords = 4;
    private const int MaximumScannedCharacters = 128 * 1024;

    // These can occur in a name box without being proper names. Reject them
    // inside compounds too, so a cached "The Doctor" cannot become a glossary.
    private static readonly HashSet<string> ExcludedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "I", "Me", "My", "Mine", "You", "Your", "Yours", "He", "Him", "His", "She", "Her", "Hers",
        "It", "Its", "We", "Us", "Our", "Ours", "They", "Them", "Their", "Theirs", "This", "That",
        "These", "Those", "The", "A", "An", "Someone", "Somebody", "Everyone", "Nobody",
        "Mom", "Mum", "Mother", "Dad", "Father", "Parent", "Parents", "Sister", "Brother", "Daughter",
        "Son", "Aunt", "Uncle", "Grandma", "Grandpa", "Grandmother", "Grandfather", "Cousin",
        "Doctor", "Dr", "Nurse", "Teacher", "Professor", "Officer", "Guard", "Boss", "Captain",
        "Sir", "Madam", "Mister", "Mr", "Mrs", "Ms", "Miss", "Man", "Woman", "Boy", "Girl",
        "Men", "Women", "Boys", "Girls", "Guy", "Guys", "Thought", "Thoughts",
        "Unknown", "Stranger", "Narrator", "Player", "Protagonist", "Hero", "Heroine", "Enemy",
        "Load", "Save", "Start", "Continue", "Return", "Back", "Next", "Previous", "Auto", "Skip",
        "Menu", "Main", "Game", "New", "Settings", "Options", "Preferences", "History", "Help",
        "About", "Quit", "Exit", "Cancel", "Confirm", "Yes", "No", "On", "Off", "Tab", "Enter",
        "Music", "Sound", "Voice", "Volume", "Window", "Windowed", "Fullscreen", "Default", "Reset",
        "Chapter", "Episode", "Scene", "Level", "Test", "True", "False", "None", "Null",
    };

    // A confirmed compound such as Will Smith is still eligible. A standalone
    // English common word must not be forced merely because it names a person
    // elsewhere in this game.
    private static readonly HashSet<string> AmbiguousSingleWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Will", "May", "Mark", "Hope", "Rose", "Grace", "Faith", "Joy", "Dawn", "Summer",
        "Chase", "Hunter", "April", "June", "August", "Bill", "Dean", "Grant", "Chance", "Pat",
        "Amber", "Crystal", "Lily", "Robin", "Sunny", "Happy", "Angel", "Destiny", "Harmony",
    };

    internal static IReadOnlyList<GameNameTerm> Resolve(
        TranslationCache cache,
        AppSettings settings,
        IReadOnlyList<TranslationRequestItem> items)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var scopes = items.Select(item => TranslationCache.IdentityContext("name", item.Context))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (scopes.Length != 1) return Array.Empty<GameNameTerm>();
        return ResolveWithLookup(settings, items, source =>
            cache.TryGetEntry(settings.SourceLanguage, settings.TargetLanguage, "name", scopes[0], source, out var entry)
                ? entry
                : null);
    }

    // Keeping the resolver dependent only on point lookup makes its work budget
    // testable, and prevents an accidental per-request scan of all cached text.
    internal static IReadOnlyList<GameNameTerm> ResolveWithLookup(
        AppSettings settings,
        IReadOnlyList<TranslationRequestItem> items,
        Func<string, CachedTranslation?> lookup)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(lookup);
        if (!Supports(settings.SourceLanguage, settings.TargetLanguage, settings.PrimaryTranslationEngine == "offline" && AppSettings.IsHyModel(settings.OfflineTranslationModel)) || items.Count == 0)
        {
            return Array.Empty<GameNameTerm>();
        }

        var candidates = new HashSet<string>(StringComparer.Ordinal);
        var prefixes = new HashSet<string>(StringComparer.Ordinal) { "__RPT", "__RPT_" };
        foreach (var item in items)
        {
            if (!string.IsNullOrEmpty(item.ProtectedPlaceholderPrefix))
            {
                prefixes.Add(item.ProtectedPlaceholderPrefix);
            }
        }

        var remainingCharacters = MaximumScannedCharacters;
        // A speaker may be absent from the sentence but is still useful batch
        // context; inspect it first without evaluating variables or character IDs.
        foreach (var item in items)
        {
            var speaker = item.SpeakerDisplay.Length > 0 ? item.SpeakerDisplay : item.GameContext?.Speaker;
            // A declared non-Latin speaker is an exact name candidate. Do not
            // guess arbitrary Russian/Japanese words from dialogue as names.
            if (speaker is { Length: <= MaximumNameCharacters } && speaker.Any(value => value > 127)
                && candidates.Count < MaximumQueries && IsSafeTarget(speaker, prefixes))
                candidates.Add(speaker);
            AddCandidates(speaker, candidates, prefixes, ref remainingCharacters);
            if (candidates.Count >= MaximumQueries || remainingCharacters <= 0) break;
        }
        foreach (var item in items)
        {
            AddCandidates(item.Text, candidates, prefixes, ref remainingCharacters);
            if (item.GameContext is { } context)
            {
                AddCandidates(context.Previous, candidates, prefixes, ref remainingCharacters);
                AddCandidates(context.Following, candidates, prefixes, ref remainingCharacters);
            }
            if (candidates.Count >= MaximumQueries || remainingCharacters <= 0) break;
        }

        var result = new List<GameNameTerm>(MaximumTerms);
        foreach (var source in candidates.OrderByDescending(static name => name.Length)
                     .ThenBy(static name => name, StringComparer.Ordinal))
        {
            var cached = lookup(source);
        var minimumQuality = settings.PrimaryTranslationEngine == "offline" && AppSettings.IsHyModel(settings.OfflineTranslationModel)
                ? TranslationResultQuality.MachineDraft : TranslationResultQuality.CodexFinal;
            if (cached is not { } entry || entry.Quality < minimumQuality
                || !IsSafeTarget(entry.Text, prefixes))
            {
                continue;
            }
            result.Add(new GameNameTerm(source, entry.Text));
            if (result.Count == MaximumTerms) break;
        }
        return result;
    }

    private static bool Supports(string? sourceLanguage, string? targetLanguage, bool allowAuto)
    {
        if (allowAuto)
        {
            var sourceCode = HyLanguageCatalog.Normalize(sourceLanguage, allowAuto: true);
            var targetCode = HyLanguageCatalog.Normalize(targetLanguage);
            return sourceCode is not null && HyLanguageCatalog.SupportsTarget(targetCode) && sourceCode != targetCode;
        }
        var source = sourceLanguage?.Trim().Replace('_', '-').ToLowerInvariant() ?? "";
        var target = targetLanguage?.Trim().Replace('_', '-').ToLowerInvariant() ?? "";
        return (IsEnglish(source) || allowAuto && source == "auto") && target.Length > 0 && target != "auto" && !IsEnglish(target);
    }

    private static bool IsEnglish(string language) =>
        language == "en" || language.StartsWith("en-", StringComparison.Ordinal);

    private static void AddCandidates(
        string? text,
        ISet<string> candidates,
        IReadOnlySet<string> prefixes,
        ref int remainingCharacters)
    {
        if (string.IsNullOrEmpty(text) || remainingCharacters <= 0 || candidates.Count >= MaximumQueries) return;
        var limit = Math.Min(text.Length, remainingCharacters);
        remainingCharacters -= limit;
        // A budget cut must not turn the beginning of Annabelle into Anna.
        if (limit < text.Length && IsWordCharacter(text[limit]))
        {
            while (limit > 0 && IsWordCharacter(text[limit - 1])) limit--;
        }
        text = MaskCompletePlaceholders(text, limit, prefixes);

        var ends = new int[MaximumNameWords];
        for (var position = 0; position < limit && candidates.Count < MaximumQueries;)
        {
            var current = text[position];
            if (current == '%' && position + 1 < limit && text[position + 1] == '(')
            {
                position = SkipDelimited(text, position + 1, limit);
                continue;
            }
            if (current is '[' or '{' or '<')
            {
                position = SkipDelimited(text, position, limit);
                continue;
            }
            if (!IsWordCharacter(current))
            {
                var prefix = prefixes.FirstOrDefault(value => text.AsSpan(position, limit - position)
                    .StartsWith(value, StringComparison.Ordinal));
                if (prefix is not null)
                {
                    position += prefix.Length;
                    while (position < limit && IsWordCharacter(text[position])) position++;
                    continue;
                }
                position++;
                continue;
            }

            var start = position;
            while (position < limit && IsWordCharacter(text[position])) position++;
            if (!IsNameWord(text.AsSpan(start, position - start))) continue;

            ends[0] = position;
            var count = 1;
            var end = position;
            while (count < MaximumNameWords)
            {
                var next = end;
                while (next < limit && text[next] is ' ' or '\t') next++;
                if (next == end || next >= limit || !IsWordCharacter(text[next])) break;
                var wordEnd = next;
                while (wordEnd < limit && IsWordCharacter(text[wordEnd])) wordEnd++;
                if (!IsNameWord(text.AsSpan(next, wordEnd - next))) break;
                if (wordEnd - start > MaximumNameCharacters) break;
                ends[count++] = wordEnd;
                end = wordEnd;
            }

            for (var words = count; words > 0 && candidates.Count < MaximumQueries; words--)
            {
                var source = TextIdentity.Canonicalize(text[start..ends[words - 1]]);
                if (source.Length > MaximumNameCharacters
                    || words == 1 && AmbiguousSingleWords.Contains(source)
                    || prefixes.Any(prefix => source.Contains(prefix, StringComparison.Ordinal))) continue;
                candidates.Add(source);
            }
        }
    }

    private static string MaskCompletePlaceholders(string text, int limit, IReadOnlySet<string> prefixes)
    {
        char[]? masked = null;
        for (var position = 0; position < limit; position++)
        {
            foreach (var prefix in prefixes)
            {
                // __RPT is a reserved namespace guard, not a complete token
                // prefix. Actual protector prefixes include the final underscore.
                if (prefix == "__RPT" || prefix.Length > limit - position
                    || !text.AsSpan(position, prefix.Length).SequenceEqual(prefix)) continue;
                var cursor = position + prefix.Length;
                var digitStart = cursor;
                while (cursor < limit && char.IsAsciiDigit(text[cursor])) cursor++;
                if (cursor == digitStart || cursor + 1 >= limit
                    || text[cursor] != '_' || text[cursor + 1] != '_') continue;

                var length = cursor + 2 - position;
                masked ??= text[..limit].ToCharArray();
                // A non-whitespace boundary discovers adjacent Alice without
                // joining Mary<placeholder>Jane into the compound Mary Jane.
                Array.Fill(masked, '\0', position, length);
                position += length - 1;
                break;
            }
        }
        return masked is null ? text : new string(masked);
    }

    private static bool IsWordCharacter(char value) =>
        char.IsLetterOrDigit(value) || value is '_' or '\'' or '\u2019' or '-';

    internal static bool IsUnambiguousLabel(string text)
    {
        if (text.Length>MaximumNameCharacters || AmbiguousSingleWords.Contains(text)
            || text.ToLowerInvariant() is "gallery" or "collection" or "collections" or "album"
                or "map" or "inventory" or "contacts" or "speaker" or "messages" or "home") return false;
        var words=text.Split(' ');
        return words.Length<=MaximumNameWords && words.All(word=>IsNameWord(word));
    }

    private static bool IsNameWord(ReadOnlySpan<char> word)
    {
        if (word.Length is < 2 or > MaximumNameCharacters || word[0] is < 'A' or > 'Z') return false;
        var letters = 0;
        for (var index = 0; index < word.Length; index++)
        {
            var value = word[index];
            if (value is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
            {
                letters++;
                continue;
            }
            if (value is not ('\'' or '\u2019' or '-') || index == 0 || index == word.Length - 1
                || !char.IsAsciiLetter(word[index - 1]) || !char.IsAsciiLetter(word[index + 1])) return false;
        }
        return letters >= 2 && !ExcludedWords.Contains(word.ToString());
    }

    private static int SkipDelimited(string text, int start, int limit)
    {
        var opening = text[start];
        var closing = opening == '[' ? ']' : opening == '{' ? '}' : opening == '(' ? ')' : '>';
        var depth = 1;
        var quote = '\0';
        for (var position = start + 1; position < limit; position++)
        {
            var value = text[position];
            if (quote != '\0')
            {
                if (value == '\\') position++;
                else if (value == quote) quote = '\0';
                continue;
            }
            if (value is '\'' or '"') quote = value;
            else if (opening != '<' && value == opening) depth++;
            else if (value == closing && --depth == 0) return position + 1;
        }
        // An unclosed token is not a reliable place to discover a visible name.
        return limit;
    }

    private static bool IsSafeTarget(string? target, IReadOnlySet<string> prefixes)
    {
        if (string.IsNullOrWhiteSpace(target) || target.Length > MaximumNameCharacters
            || !string.Equals(target, target.Trim(), StringComparison.Ordinal)
            || prefixes.Any(prefix => target.Contains(prefix, StringComparison.Ordinal))) return false;
        var hasLetter = false;
        foreach (var value in target)
        {
            if (char.IsLetter(value)) { hasLetter = true; continue; }
            if (char.GetUnicodeCategory(value) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                || value is ' ' or '\'' or '\u2019' or '-' or '\u00b7' or '\u30fb' or '.') continue;
            return false;
        }
        return hasLetter;
    }
}
