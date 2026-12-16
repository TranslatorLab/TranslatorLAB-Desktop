#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;

namespace EnCn.LiveTranslator.UnityPlugin
{
    // Pure routing rules; runtime font support is supplied by Unity HasCharacter.
    internal static class UnityFontRouting
    {
        internal const int MaximumFonts = 32;
        internal static int[] RequiredCodePoints(string text)
        {
            var result = new HashSet<int>();
            for (var index = 0; !string.IsNullOrEmpty(text) && index < text.Length; index++)
            {
                var character = text[index];
                if (char.IsSurrogate(character) && (!char.IsHighSurrogate(character)
                    || index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1]))) continue;
                var category = CharUnicodeInfo.GetUnicodeCategory(text, index);
                var point = char.ConvertToUtf32(text, index);
                if (point > 0xffff) index++;
                // Variation selectors choose a glyph of the preceding scalar;
                // they are not standalone characters needing a cmap entry.
                if (point <= 0x7f || IsPrivateUse(point) || (point >= 0xfe00 && point <= 0xfe0f)
                    || (point >= 0xe0100 && point <= 0xe01ef) || category == UnicodeCategory.Control
                    || category == UnicodeCategory.Format || category == UnicodeCategory.SpaceSeparator
                    || category == UnicodeCategory.LineSeparator || category == UnicodeCategory.ParagraphSeparator) continue;
                result.Add(point);
            }
            var points = new int[result.Count]; result.CopyTo(points); Array.Sort(points); return points;
        }

        internal static bool IsPrivateUse(int point) => (point >= 0xe000 && point <= 0xf8ff)
            || (point >= 0xf0000 && point <= 0xffffd) || (point >= 0x100000 && point <= 0x10fffd);

        internal static bool HasPrivateUse(string text)
        {
            for (var index = 0; !string.IsNullOrEmpty(text) && index < text.Length; index++)
            {
                if (char.IsSurrogate(text[index]) && (!char.IsHighSurrogate(text[index])
                    || index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1]))) continue;
                var point = char.ConvertToUtf32(text, index); if (point > 0xffff) index++;
                if (IsPrivateUse(point)) return true;
            }
            return false;
        }

        internal static string[] CandidateFamilies(string json, string legacy, IEnumerable<string> installed)
        {
            var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in installed ?? Array.Empty<string>())
                if (!string.IsNullOrWhiteSpace(name) && name.Length <= 128 && actual.Count < 4096) actual[name] = name;
            var requested = new List<string>();
            if (!string.IsNullOrWhiteSpace(json) && json.Length <= 16384)
                try
                {
                    using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    {
                        var names = new DataContractJsonSerializer(typeof(string[])).ReadObject(stream) as string[];
                        if (names != null) foreach (var name in names) if (requested.Count < 64) requested.Add(name);
                    }
                }
                catch { }
            requested.Add(legacy);
            requested.AddRange(new[] { "Segoe UI", "Arial", "Tahoma", "Microsoft YaHei", "Microsoft JhengHei",
                "Yu Gothic", "Meiryo", "Malgun Gothic", "SimSun", "Noto Sans", "Noto Sans SC", "Noto Sans CJK SC",
                "Segoe UI Symbol", "Segoe UI Emoji" });
            requested.AddRange(actual.Values);
            var selected = new List<string>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in requested)
                if (!string.IsNullOrWhiteSpace(name) && actual.TryGetValue(name.Trim(), out var resolved)
                    && seen.Add(resolved)) selected.Add(resolved);
            return selected.ToArray();
        }

        internal static string[] SelectFamilies(int[] points, IEnumerable<string> candidates,
            Func<string, int, bool> hasGlyph, out int[] missing)
        {
            var remaining = new HashSet<int>(points ?? Array.Empty<int>());
            var result = new List<string>();
            foreach (var family in candidates)
            {
                if (remaining.Count == 0 || result.Count == MaximumFonts) break;
                var covered = new List<int>();
                foreach (var point in remaining) if (hasGlyph(family, point)) covered.Add(point);
                if (covered.Count == 0) continue;
                result.Add(family); foreach (var point in covered) remaining.Remove(point);
            }
            missing = new int[remaining.Count]; remaining.CopyTo(missing); Array.Sort(missing); return result.ToArray();
        }
    }
}
