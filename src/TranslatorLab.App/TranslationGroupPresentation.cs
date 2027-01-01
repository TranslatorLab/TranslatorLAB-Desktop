using System.Globalization;

namespace TranslatorLab.App;

// Summary rows only count verified translations. A per-chapter row can also
// show a generation preview while the whole chapter is awaiting validation.
public enum ProgressGroup { Interface, Names, Choices, Other, Chapters, StoryLines, Chapter }

public sealed record TranslationGroupRow(string Glyph, string Label, string Detail, string Count,
    double Ratio, string Percent, bool Failed, string Description)
{
    public ProgressGroup Group { get; init; }
    public int ChapterNumber { get; init; }
    public string RetryLabel { get; init; } = "";
}

internal static class TranslationGroupPresentation
{
    // These are positions in the currently active chapters. They can include
    // repeated lines, so never add the preview to the project's unique total.
    internal static string? GenerationHint(TranslationGroupsSnapshot? snapshot, string language)
    {
        if (snapshot is not { IsCatalogInitialized: true, ActiveChapters.Count: > 0 }) return null;
        int count = 0, number = 0;
        long verified = 0, pending = 0, processed = 0;
        foreach (var chapter in snapshot.ActiveChapters)
        {
            if (chapter.TotalLines <= chapter.CompletedLines || chapter.CompletedLines < 0) continue;
            number = chapter.Chapter;
            count++;
            verified += chapter.CompletedLines;
            pending += chapter.TotalLines - chapter.CompletedLines;
            // The worker also counts prepared rows that reuse another line.
            processed += Math.Clamp(chapter.GeneratedLines, chapter.CompletedLines, chapter.TotalLines)
                - chapter.CompletedLines;
        }
        if (count == 0) return null;
        var scope = count == 1 ? Format(language, "第 {0:N0} 章", number)
            : Format(language, "正在翻译 {0:N0} 章", count);
        return scope + " · " + Format(language, "处理中 {0:N0} / {1:N0} 行（含复用） · 已有 {2:N0} 行 · 整章校验后保存",
            processed, pending, verified);
    }

    internal static IReadOnlyList<TranslationGroupRow> Summary(TranslationGroupsSnapshot snapshot, string language)
    {
        var result = new List<TranslationGroupRow>(6);
        void Add(ProgressGroup section, string glyph, string label, TranslationGroupCount group, string unit)
        {
            var known = snapshot.IsCatalogInitialized;
            var detail = group.Failed > 0 ? Format(language, "{0:N0} 项未完成", group.Failed) : "";
            var hint = known && group.Total > 0 ? Format(language, "已载入 {0:N0} · 本次新增 {1:N0}",
                group.Cached, Math.Max(0, group.Completed - group.Cached)) : "";
            result.Add(Row(language, glyph, Format(language, label), detail,
                unit, group.Completed, known ? group.Total : 0, group.Failed > 0, hint, empty: known) with { Group = section });
        }

        Add(ProgressGroup.Names, "\uE77B", "角色名", snapshot.Names, "{0:N0} / {1:N0} 个");
        Add(ProgressGroup.Interface, "\uE8FD", "菜单与界面", snapshot.Interface, "{0:N0} / {1:N0} 行");
        Add(ProgressGroup.Choices, "\uE8B3", "对话选项", snapshot.Choices, "{0:N0} / {1:N0} 个");
        if (snapshot.Other.Total > 0)
            Add(ProgressGroup.Other, "\uE8A5", "其他文本", snapshot.Other, "{0:N0} / {1:N0} 行");
        Add(ProgressGroup.Chapters, "\uE736", "剧情章节", snapshot.Chapters, "{0:N0} / {1:N0} 章");
        Add(ProgressGroup.StoryLines, "\uE8E4", snapshot.IsCatalogInitialized && snapshot.Chapters.Total == 0 ? "剧情对白" : "章内段落", snapshot.StoryLines, "{0:N0} / {1:N0} 行");
        return result;
    }

    internal static IEnumerable<TranslationGroupRow> Chapters(TranslationGroupsSnapshot snapshot,
        string language, bool history, bool paused)
    {
        if (!history)
            foreach (var chapter in snapshot.ActiveChapters.OrderByDescending(c => c.IsFocused).ThenBy(c => c.Chapter))
                yield return Chapter(chapter, language, active: true, paused);
        foreach (var chapter in snapshot.RecentChapters)
            yield return Chapter(chapter, language, active: false, paused: false);
    }

    internal static TranslationGroupRow DirectoryRow(TranslationChapterDetail entry, string language, bool paused)
    {
        var row = Chapter(new(entry.Chapter, entry.TotalLines, entry.CompletedLines, entry.GeneratedLines,
            entry.IsFocused), language, entry.Status == TranslationDetailStatus.Active, paused);
        if (entry.Status != TranslationDetailStatus.Pending) return row;
        var waiting = Format(language, "待翻译");
        return row with { Glyph = "\uE8A1", Failed = false, RetryLabel = "", Detail = waiting,
            Description = $"{row.Label} · {waiting} · {row.Count} · {row.Percent}" };
    }

    private static TranslationGroupRow Chapter(TranslationChapterActivity entry, string language,
        bool active, bool paused)
    {
        var focused = active && entry.IsFocused;
        var complete = entry.TotalLines > 0 && entry.CompletedLines >= entry.TotalLines;
        var failed = !active && !complete;
        var preview = active && !complete && entry.GeneratedLines > entry.CompletedLines;
        var count = preview ? entry.GeneratedLines : entry.CompletedLines;
        var state = complete ? "已完成" : failed ? "未完成" : paused ? "离线已暂停"
            : count >= entry.TotalLines ? "待校验" : preview ? "正在生成" : "翻译中";
        var detail = Format(language, state);
        if (focused) detail = Format(language, "当前游戏优先") + " · " + detail;
        if (preview) detail += " · " + Format(language, "已校验 {0:N0} 行", entry.CompletedLines);
        var label = Format(language, "第 {0:N0} 章", entry.Chapter);
        return Row(language, complete ? "\uE73E" : failed ? "\uE7BA" : focused ? "\uE768" : "\uE8A1",
            label, detail, "{0:N0} / {1:N0} 行", count, entry.TotalLines, failed,
            preview ? Format(language, "生成进度含已载入的译文，整章校验通过后才计入分组。") : "", preview)
            with { Group = ProgressGroup.Chapter, ChapterNumber = entry.Chapter,
                RetryLabel = failed ? Format(language, "重新翻译") : "" };
    }

    private static TranslationGroupRow Row(string language, string glyph, string label, string detail, string unit,
        int value, int total, bool failed, string hint, bool preview = false, bool empty = false)
    {
        var count = total > 0 ? Format(language, unit, value, total) : empty ? Format(language, "无此类文本") : "—";
        // A worker may finish streaming before alignment and marker checks pass.
        var ratio = total > 0 ? Math.Clamp(1000L * value / total, 0, 1000) / 10d : 0;
        var percent = total > 0 && !(preview && value >= total) ? ratio.ToString("0.#", CultureInfo.GetCultureInfo(UiPacks.Culture(language))) + "%" : "—";
        var description = string.Join(" · ", new[] { label, detail, count, percent, hint }.Where(s => s.Length != 0));
        return new(glyph, label, detail, count, ratio, percent, failed, description);
    }

    private static string Format(string language, string source, params object[] args)
    {
        var text = UiStrings.Translate(source, language);
        return args.Length == 0 ? text : string.Format(CultureInfo.GetCultureInfo(UiPacks.Culture(language)), text, args);
    }
}
