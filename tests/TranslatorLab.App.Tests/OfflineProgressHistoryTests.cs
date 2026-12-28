namespace TranslatorLab.App.Tests;

public sealed class OfflineProgressHistoryTests
{
    private sealed class Reader(long bytes) : TranslationGroupDetails
    {
        internal override long EstimatedBytes => bytes;
        internal override TranslationDetailPage<TranslationLineDetail> ReadLines(TranslationLineGroup group,
            int offset, int limit, int chapter) => throw new InvalidOperationException();
        internal override TranslationDetailPage<TranslationChapterDetail> ReadChapters(
            int offset, int limit, bool failedOnly) => throw new InvalidOperationException();
    }

    private static ProgressPanelMemory Snapshot(int completed, long bytes = 128) => new(
        new(2000, completed, IsCatalogInitialized:true),
        new(2000 - completed, 0, []), Retried:true,
        Groups:TranslationGroupsSnapshot.Empty with { Other = new(2000, completed, 0, 0) },
        Details:new Reader(bytes));

    [Fact]
    public void LargeQueueKeepsCountersAndFailuresButOnlySixteenRecentReaders()
    {
        var history = new ProgressPanelHistory();
        for (int i = 1; i <= 185; ++i) history.Remember($"{i}|auto|zh-CN", Snapshot(i));
        for (int i = 1; i <= 185; ++i)
        {
            Assert.True(history.TryGetValue($"{i}|auto|zh-CN", out var item));
            Assert.Equal(i, item.Progress.TranslatedLines);
            Assert.Equal(i, item.Groups!.Other.Completed);
            Assert.Equal(2000 - i, item.Failure!.RemainingLines);
            Assert.True(item.Retried);
            Assert.Equal(i > 185 - 16, item.Details != null);
        }
        Assert.False(history.TryGetValue("1|auto|ru", out _));
        history.Remember("1|auto|zh-CN", Snapshot(101));
        Assert.True(history.TryGetValue("1|auto|zh-CN", out var retry));
        Assert.NotNull(retry.Details);
        Assert.Equal(101, retry.Progress.TranslatedLines);
        history.Remove("1|auto|zh-CN");
        Assert.False(history.TryGetValue("1|auto|zh-CN", out _));
    }

    [Fact]
    public void OfflineCompletionWaitsForDurableSaveAndRetainsFaultsAfterReaderEviction()
    {
        var saving = new OfflineProgressPresentation(true, false, false, 0, true, IsFinished:false);
        Assert.False(saving.CanShowCompletion);
        Assert.True((saving with { IsFinished = true }).CanShowCompletion);
        Assert.True((saving with { OfflineOnly = false }).CanShowCompletion);
        Assert.False((saving with { Enabled = false, IsFinished = true }).CanShowCompletion);
        var history = new ProgressPanelHistory();
        history.Remember("failed", Snapshot(2000) with { Failure = null, FaultStage = OfflineFaultStage.Save });
        for (int i = 1; i <= 16; i++) history.Remember(i.ToString(), Snapshot(i));
        Assert.True(history.TryGetValue("failed", out var entry));
        Assert.Null(entry.Details);
        Assert.Equal("离线译文保存失败", OfflineProgressPresentation.FaultLabel(entry.FaultStage));
    }

    [Fact]
    public void DetailBudgetProtectsForegroundAndEvictsOnlyReaders()
    {
        var history = new ProgressPanelHistory();
        const long size = 64L * 1024 * 1024;
        history.Remember("live", Snapshot(1, size));
        history.Remember("earlier", Snapshot(2, size), "live");
        history.Remember("current", Snapshot(3, size), "live");
        Assert.True(history.TryGetValue("live", out var live));
        Assert.NotNull(live.Details);
        Assert.True(history.TryGetValue("earlier", out var earlier));
        Assert.Null(earlier.Details);
        Assert.Equal(2, earlier.Groups!.Other.Completed);
        Assert.True(history.TryGetValue("current", out var current));
        Assert.NotNull(current.Details);
        for (int i = 0; i < GameProjectStore.MaximumProjects; i++)
            history.Remember(i.ToString(), Snapshot(i), "live");
        Assert.Equal(GameProjectStore.MaximumProjects, history.Keys.Count());
        Assert.True(history.TryGetValue("live", out var retained));
        Assert.NotNull(retained.Details);
        Assert.False(history.TryGetValue("earlier", out _));
    }
}
