using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class OfflineQueueReportTests
{
    [Fact]
    public void OnlyCountersAndIdsAreKeptAcrossRetries()
    {
        var folder = Directory.CreateTempSubdirectory("queue-status-");
        try
        {
            var path = Path.Combine(folder.FullName, "offline-queue.json");
            var queue = new OfflineQueueReport(folder.FullName, 1);
            var game = new GameProject { Id = "id1", DisplayName = "hidden", ExecutablePath = "hidden.exe" };
            queue.Start(game, false);
            queue.Progress(new(true, false, 10, 5, 5, false) { FailedLines = 2 });
            queue.End(new(game, false, OfflineProjectOutcome.Incomplete, "hidden error"));
            queue.Start(game, true);
            queue.Progress(new(false, false, 10, 10, 0, false) { IsFinished = true });
            queue.End(new(game, true, OfflineProjectOutcome.Completed));
            queue.Finish(false);
            var contents = File.ReadAllText(path);
            Assert.DoesNotContain("hidden", contents);
            using var report = JsonDocument.Parse(contents);
            Assert.Equal("Ended", report.RootElement.GetProperty("state").GetString());
            var results = report.RootElement.GetProperty("attempts");
            Assert.Equal(2, results.GetArrayLength());
            Assert.Equal(2, results[0].GetProperty("progress").GetProperty("FailedLines").GetInt32());
            Assert.Equal("Completed", results[1].GetProperty("outcome").GetString());
            Assert.True(results[1].GetProperty("retry").GetBoolean());
            Assert.Single(folder.GetFiles());
            new OfflineQueueReport(path, 1).Start(game, false);
            Assert.Equal(contents, File.ReadAllText(path));
        }
        finally { folder.Delete(true); }
    }
}
