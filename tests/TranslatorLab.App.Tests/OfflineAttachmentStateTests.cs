using System.Reflection;
using TranslatorLab.App;

namespace TranslatorLab.App.Tests;

public sealed class OfflineAttachmentStateTests
{
    [Fact]
    public async Task NewPreferenceReusesStartupObserversAndInvalidatesThePreviousAttachment()
    {
        var startup = new Dlss5StartupStateStore(false);
        var states = new List<Dlss5StartupState>();
        startup.Changed += state => states.Add(state.State);
        startup.PrepareForAttach(false);
        startup.PrepareForAttach(true);
        startup.PrepareForAttach(true);
        startup.SetGameProcessId(42);
        startup.Succeed(gameNotificationsAvailable: true);
        var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldFailure = startup.FailAfterExitGraceAsync("helper_exited", grace.Task, () => false);
        startup.Stop();
        startup.PrepareForAttach(false);
        startup.Fail("helper_exited");
        Assert.Null(startup.Snapshot.GameProcessId);
        Assert.False(startup.Snapshot.GameNotificationsAvailable);
        startup.PrepareForAttach(true);
        grace.SetResult();
        await oldFailure;
        Assert.Equal([Dlss5StartupState.WaitingForPresentation, Dlss5StartupState.Succeeded,
            Dlss5StartupState.Stopped, Dlss5StartupState.Disabled, Dlss5StartupState.WaitingForPresentation], states);
    }

    [Fact]
    public void DisplayReattachesSilentlyAndRejectsOldRendererAndTimerResponses()
    {
        var display = new Dlss5DisplayStateStore(false);
        var changes = new List<Dlss5DisplaySnapshot>();
        display.Changed += changes.Add;
        display.PrepareForAttach(true);
        display.PrepareForAttach(true);
        Assert.Single(changes);
        Assert.True(display.Toggle((paused, revision) => paused && revision == 1));
        display.Stop();
        display.PrepareForAttach(false);
        Assert.True(display.Snapshot.IsStopped);
        Assert.False(display.Toggle((_, _) => throw new InvalidOperationException()));
        display.PrepareForAttach(true);
        Assert.Equal(0, display.Snapshot.ControlRevision);
        Assert.False(display.Snapshot.IsPaused);
        Assert.True(display.Toggle((paused, revision) => paused && revision == 2));
        var current = display.Snapshot;
        display.Acknowledge(new(1, true, true, "image", ""));
        display.ExpirePending(1);
        Assert.Same(current, display.Snapshot);
        display.Acknowledge(new(2, true, true, "image", ""));
        Assert.True(display.Snapshot.IsPaused);
        display.Stop();
    }

    [Theory]
    [InlineData("cpu", true)]
    [InlineData("CPU", true)]
    [InlineData("auto", false)]
    [InlineData("cuda", false)]
    public async Task AlreadyAttachedRuntimeIgnoresPreferenceChanges(string device, bool cpuOnly)
    {
        var folder = Directory.CreateTempSubdirectory("offline-attachment-");
        try
        {
            var settings = new AppSettings { OfflineTranslationDevice = device, EnableDlss5 = false };
            var cache = new TranslationCache(Path.Combine(folder.FullName, "translations.json"));
            var timeline = new TranslationTimeline(Path.Combine(folder.FullName, "timeline.jsonl"));
            var coordinator = new TranslationCoordinator(cache, new NativeLanguageOnlyProvider("test"), settings,
                timeline: timeline);
            var server = new BridgeServer(coordinator, timeline: timeline);
            var game = new GameInfo(GameEngineKind.UnityMono, Path.Combine(folder.FullName, "never-launched.exe"),
                folder.FullName, folder.FullName, "test");
            var ctor = typeof(TranslationRuntime).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            await using var runtime = (TranslationRuntime)ctor.Invoke([coordinator, server, timeline, TextWriter.Null,
                Path.Combine(folder.FullName, "debug.log"), folder.FullName, game, cache, settings]);
            Assert.Equal(cpuOnly, runtime.CpuOnly);
            Assert.Equal(TranslationSessionMode.LiveAttached, runtime.SessionMode);
            var startup = runtime.Dlss5StartupSnapshot;
            var display = runtime.Dlss5DisplaySnapshot;
            await runtime.AttachLiveGameAsync(enableDlss5: true);
            Assert.Same(startup, runtime.Dlss5StartupSnapshot);
            Assert.Same(display, runtime.Dlss5DisplaySnapshot);
            Assert.False(settings.EnableDlss5);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void ReadingPreviousInstallationDoesNotBlockAtomicCacheReplacement()
    {
        var folder = Directory.CreateTempSubdirectory("linked-snapshot-");
        try
        {
            var path = Path.Combine(folder.FullName, "translations.json");
            var next = Path.Combine(folder.FullName, "next.json");
            const string original = """{"version":5,"revision":10,"entries":{}}""";
            File.WriteAllText(path, original);
            File.WriteAllText(next, """{"version":5,"revision":11,"entries":{}}""");
            using var reader = new StreamReader(TranslationCache.OpenSnapshotForRead(path));
            File.Replace(next, path, null);
            Assert.Equal(original, reader.ReadToEnd());
            Assert.Equal(11, new TranslationCache(path).Revision);
        }
        finally { folder.Delete(recursive: true); }
    }
}
