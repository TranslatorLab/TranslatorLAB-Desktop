using System.Text.Json;

namespace TranslatorLab.App.Tests;

public sealed class OfflineQueueReportTests
{
    [Fact]
    public void ExplicitPauseResumeAndFaultArePublishedWithoutWaitingForNextPeriodicWrite()
    {
        var folder = Directory.CreateTempSubdirectory("queue-status-");
        try
        {
            var path = Path.Combine(folder.FullName, "offline-queue.json");
            JsonElement Read() => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
            var queue = new OfflineQueueReport(folder.FullName, 1);
            var game = new GameProject { Id = "id1", DisplayName = "hidden", ExecutablePath = "hidden.exe" };
            var progress = new OfflineTranslationSnapshot(true, false, 10, 4, 6, false);
            queue.Start(game, false);
            queue.Progress(progress with { Enabled = false, WasCancelled = true }, pausedByUser:true);
            Assert.Equal("Paused", Read().GetProperty("state").GetString());
            Assert.Equal(4, Read().GetProperty("progress").GetProperty("CompletedLines").GetInt32());
            queue.Progress(progress);
            Assert.Equal("Running", Read().GetProperty("state").GetString());
            Assert.True(Read().GetProperty("progress").GetProperty("Enabled").GetBoolean());
            queue.Progress(progress with { IsFinished = true, HasError = true, FaultStage = OfflineFaultStage.Save });
            queue.End(new(game, false, OfflineProjectOutcome.Failed, "hidden error") { FaultStage = OfflineFaultStage.Save });
            queue.Start(game, true);
            var attempt = Read().GetProperty("attempts")[0];
            Assert.Equal("Save", attempt.GetProperty("failureStage").GetString());
            Assert.Equal("Save", attempt.GetProperty("progress").GetProperty("FaultStage").GetString());
            Assert.Equal(JsonValueKind.Null, Read().GetProperty("progress").ValueKind);
            Assert.DoesNotContain("hidden", File.ReadAllText(path));
            queue.Progress(progress, pausedByUser:true);
            queue.End(new(game, true, OfflineProjectOutcome.Stopped));
            queue.Finish(true);
            Assert.Equal("Stopped", Read().GetProperty("state").GetString());
            Assert.Single(folder.GetFiles());
        }
        finally { folder.Delete(true); }
    }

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
