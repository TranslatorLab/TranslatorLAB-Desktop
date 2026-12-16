using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using EnCn.LiveTranslator.App;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    public Task RunActivityStressPreviewAsync(string[] arguments) => ActivityStressHarness.RunWindowAsync(this, arguments);
}

[System.Runtime.Versioning.SupportedOSPlatform("windows10.0.17763.0")]
internal static class ActivityStressHarness
{
    private static readonly object MarkerGate = new();
    private static readonly Stopwatch Lifetime = Stopwatch.StartNew();
    private static string Output = string.Empty;
    private static string Phase = "bootstrap";
    private static long Heartbeat;
    private static long MaximumHeartbeatGapTicks;
    private static long DisplayChanges;
    private static long ProducedRows;
    private static long UiTicks;
    private static readonly List<object> Assertions = [];
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static Task RunWindowAsync(MainWindow window, string[] args)
    {
        if (!args.Contains("--ui-preview")) throw new InvalidOperationException("Preview flag is mandatory.");
        Output = Path.GetFullPath(Option(args, "--stress-output") ?? throw new ArgumentException("Missing --stress-output"));
        var ownedRoot = Path.GetFullPath(Option(args, "--owned-root") ?? throw new ArgumentException("Missing --owned-root"));
        if (!Output.StartsWith(ownedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Output must remain in the isolated run directory.");
        Directory.CreateDirectory(Output);
        var seconds = Math.Clamp(int.Parse(Option(args, "--duration-seconds") ?? "160"), 60, 1800);
        var scenario = Option(args, "--scenario") ?? "mixed";
        if (scenario is not ("mixed" or "save" or "single")) throw new ArgumentException("Unknown scenario.");
        var finalFollowingChecks = args.Contains("--stress-final-following");
        var logRetentionChecks = args.Contains("--stress-log-retention");
        Mark("activity-stress-start", new { pid = Environment.ProcessId, seconds, scenario, finalFollowingChecks, logRetentionChecks,
            scope = "Synthetic UI preview only; exact candidate hash identifies instrumented baseline or published candidate",
            appSha256 = Hash(Path.Combine(AppContext.BaseDirectory, "EnCn.LiveTranslator.App.dll")),
            coreSha256 = Hash(Path.Combine(AppContext.BaseDirectory, "EnCn.LiveTranslator.Core.dll")) });
        return RunAsync(window, seconds, scenario, finalFollowingChecks, logRetentionChecks);
    }

    private static async Task RunAsync(MainWindow window, int seconds, string scenario, bool finalFollowingChecks, bool logRetentionChecks)
    {
        Window? cover = null;
        var heartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        System.Threading.Timer? watchdog = null;
        string? error = null;
        long recycledRows = 0;
        long coverTransitions = 0;
        long minimizedTransitions = 0;
        long revealedRows = 0;
        long fullyRevealedRows = 0;
        long incompleteRows = 0;
        int maximumRows = 0;
        try
        {
            Require(window.DispatcherQueue.HasThreadAccess, "ui-thread");
            Require(Field<bool>(window, "_previewMode"), "preview-mode");
            Require(!Field<bool>(window, "_previewCaptureStarted"), "unused-preview");
            Set(window, "_previewCaptureStarted", true);
            await (Task)Call(window, "WaitForPreviewLoadedAsync")!;
            Call(window, "AssertPreviewIsolation", "activity-stress-before");
            await (Task)Call(window, "SelectPreviewProjectAsync", "11111111111111111111111111111111")!;
            var project = Field<object>(window, "_selectedProject");
            var projectId = (string)project.GetType().GetProperty("Id")!.GetValue(project)!;
            var visible = Field<IList>(window, "_visibleActivity");
            var buffers = Field<IDictionary>(window, "_projectActivity");
            Call(window, "CompleteActivityReveals");
            visible.Clear(); buffers.Clear();
            Field<FrameworkElement>(window, "SettingsOverlay").Visibility = Visibility.Collapsed;
            Call(window, "CloseServiceActivity");
            Field<ToggleButton>(window, "FollowLogToggle").IsChecked = true;
            var stateField = window.GetType().GetField("_uiState", PrivateInstance)!;
            stateField.SetValue(window, Enum.Parse(stateField.FieldType, "Running"));
            Set(window, "_runningProjectId", projectId);
            Set(window, "_runningProjectName", "Synthetic save-menu stress");
            var animations = Field<object>(window, "_progressUiSettings");
            Require((bool)animations.GetType().GetProperty("AnimationsEnabled")!.GetValue(animations)!, "animations-enabled");

            var text = "Synthetic translation result. 存档菜单测试：第一个安全文本段，第二个安全文本段；" +
                       "中文、English、e\u0301、👩‍💻，这些内容不来自游戏，也不会提交到网络。";
            ActivityRow Row(string category, string body, string kind)
            {
                var sequence = Interlocked.Increment(ref ProducedRows);
                var row = new ActivityRow { Key = "stress:" + sequence, Time = DateTime.Now.ToString("HH:mm:ss.fff"),
                    Title = "Synthetic " + kind + " " + sequence, Body = body,
                    Metadata = "synthetic only · no request sent", Category = category,
                    Provider = category == "Refinement" ? "Synthetic AI" : string.Empty, Event = kind };
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != "DisplayBody") return;
                    Interlocked.Increment(ref DisplayChanges);
                    if (row.DisplayBody.Length < row.Body.Length) revealedRows++;
                    else fullyRevealedRows++;
                };
                return row;
            }
            void Add(IEnumerable<ActivityRow> rows)
            {
                var array = rows.ToArray();
                recycledRows += Math.Max(0, visible.Count + array.Length - TranslationTimeline.DefaultMaximumEntries);
                Call(window, "AddProjectActivity", projectId, array);
            }
            Add(Enumerable.Range(0, TranslationTimeline.DefaultMaximumEntries).Select(i => Row("Capture", "Synthetic historical row " + i + ". " + text, "capture")));
            var settle = Stopwatch.StartNew();
            while (Field<bool>(window, "_activityRowsDirty") || visible.Count != TranslationTimeline.DefaultMaximumEntries)
            {
                if (settle.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("300 row seed did not converge.");
                await Task.Delay(32);
            }
            Require(visible.Count == TranslationTimeline.DefaultMaximumEntries, "seed-300");
            if (logRetentionChecks)
            {
                Require(TranslationTimeline.DefaultCleanupInterval == Timeout.InfiniteTimeSpan, "no-periodic-log-erasure");
            }
            var heartbeatStamp = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref Heartbeat, heartbeatStamp);
            heartbeatTimer.Tick += (_, _) =>
            {
                var now = Stopwatch.GetTimestamp();
                var previous = Interlocked.Exchange(ref Heartbeat, now);
                Interlocked.Increment(ref UiTicks);
                if (now - previous > MaximumHeartbeatGapTicks) Interlocked.Exchange(ref MaximumHeartbeatGapTicks, now - previous);
                maximumRows = Math.Max(maximumRows, visible.Count);
            };
            heartbeatTimer.Start();
            watchdog = new System.Threading.Timer(_ =>
            {
                using var process = Process.GetCurrentProcess();
                Mark("heartbeat", new { uiTicks = Interlocked.Read(ref UiTicks), produced = Interlocked.Read(ref ProducedRows),
                    changes = Interlocked.Read(ref DisplayChanges),
                    lastUiTickAgeMs = Stopwatch.GetElapsedTime(Interlocked.Read(ref Heartbeat)).TotalMilliseconds,
                    workingSet = process.WorkingSet64, privateBytes = process.PrivateMemorySize64 });
            }, null, 1000, 1000);

            var watch = Stopwatch.StartNew();
            var nextBatch = TimeSpan.Zero;
            var nextRefinement = TimeSpan.FromMilliseconds(220);
            var lastVisibility = -1;
            while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                if (Field<bool>(window, "_windowClosed")) throw new OperationCanceledException("Synthetic preview closed manually.");
                var fraction = watch.Elapsed.TotalSeconds / seconds;
                var lane = scenario == "save" ? "save" : scenario == "single" ? "single"
                    : fraction < .25 ? "single" : fraction < .5 ? "small-batch" : "save";
                var visibility = (int)(watch.Elapsed.TotalSeconds / 40) % 4;
                var phase = lane + ":" + new[] { "shown-without-activation", "own-cover-without-activation", "minimized", "restored-without-activation" }[visibility];
                if (Phase != phase) { Phase = phase; Mark("phase", new { lane, visibility }); }
                if (visibility != lastVisibility)
                {
                    cover?.Close(); cover = null;
                    if (window.AppWindow.Presenter is OverlappedPresenter restore) restore.Restore(false);
                    if (visibility == 1)
                    {
                        cover = new Window { Title = "Isolated activity stress cover", Content = new Grid
                        { Children = { new TextBlock { Text = "Synthetic background rendering test\nNo game or API is running", Margin = new Thickness(32) } } } };
                        cover.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(window.AppWindow.Position.X, window.AppWindow.Position.Y,
                            window.AppWindow.Size.Width, window.AppWindow.Size.Height));
                        cover.AppWindow.Show(false); coverTransitions++;
                    }
                    else if (visibility == 2 && window.AppWindow.Presenter is OverlappedPresenter minimize)
                    { minimize.Minimize(); minimizedTransitions++; }
                    else window.AppWindow.Show(false);
                    lastVisibility = visibility;
                }
                if (watch.Elapsed >= nextBatch)
                {
                    if (lane == "save")
                    {
                        // Evidence-derived neutral save labels: 16 slots, three timeline events
                        // per slot, every 500 ms. No real timeline text is loaded.
                        var rows = new List<ActivityRow>();
                        for (var slot = 1; slot <= 16; slot++)
                        foreach (var kind in new[] { "capture", "progress_observed", "progress_resolved" })
                            rows.Add(Row("Capture", "File " + slot, kind));
                        Add(rows);
                    }
                    else Add(Enumerable.Range(0, lane == "single" ? 1 : 3).Select(i => Row("Refinement", text, "provider_item_result")));
                    nextBatch = watch.Elapsed + TimeSpan.FromMilliseconds(lane == "single" ? 300 : 500);
                }
                if (lane == "save" && watch.Elapsed >= nextRefinement)
                {
                    Add([Row("Refinement", text, "provider_item_result")]);
                    nextRefinement = watch.Elapsed + TimeSpan.FromMilliseconds(730);
                }
                await Task.Delay(16);
            }
            Phase = "settle";
            cover?.Close(); cover = null;
            if (window.AppWindow.Presenter is OverlappedPresenter restored) restored.Restore(false);
            window.AppWindow.Show(false);
            await Task.Delay(2000);
            incompleteRows = visible.Cast<ActivityRow>().Count(row => row.Body != row.DisplayBody);
            Require(maximumRows <= TranslationTimeline.DefaultMaximumEntries && visible.Count == TranslationTimeline.DefaultMaximumEntries, "bounded-300-rows");
            if (logRetentionChecks)
            {
                Require(Field<long>(window, "_completedLogCleanups") == 0, "idle-observations-not-erased-by-time");
            }
            Require(incompleteRows == 0, "all-displayed-rows-completed");
            Require(Field<object?>(window, "_runtime") is null && Field<object?>(window, "_startupTask") is null, "no-runtime-created");
            Require(Field<string>(window, "_microsoftTranslatorApiKey").Length == 0 && Field<string>(window, "_googleApiKey").Length == 0
                && Field<string>(window, "_geminiApiKey").Length == 0, "no-credentials-loaded");
            if (finalFollowingChecks)
            {
                Phase = "final-following-checks";
                var mainFollower = Field<object>(window, "_activityViewportFollower");
                var serviceFollower = Field<object>(window, "_serviceViewportFollower");
                var mainList = Field<ListView>(window, "ActivityList");
                var serviceList = Field<ListView>(window, "ServiceActivityList");
                var mainToggle = Field<ToggleButton>(window, "FollowLogToggle");
                var serviceToggle = Field<ToggleButton>(window, "FollowServiceToggle");
                long ScrollCount(object follower) => Property<long>(follower, "ChangeViewCount");
                bool Pending(object follower) => Property<bool>(follower, "IsPending");
                async Task WaitFor(Func<bool> condition, string name, int limitMs = 10_000)
                {
                    var deadline = Stopwatch.StartNew();
                    while (!condition())
                    {
                        if (deadline.ElapsedMilliseconds > limitMs) throw new TimeoutException(name);
                        await Task.Delay(25);
                    }
                }
                async Task AtBottom(ListView list, object follower, string name)
                {
                    await WaitFor(() => FindViewer(list) is { ViewportHeight: > 0 } viewer
                        && Math.Abs(viewer.ScrollableHeight - viewer.VerticalOffset) <= 2
                        && !Pending(follower) && !Field<bool>(window, "_activityRowsDirty"), name);
                    await Task.Delay(200);
                    var viewer = FindViewer(list)!;
                    Require(Math.Abs(viewer.ScrollableHeight - viewer.VerticalOffset) <= 2, name);
                    Mark("viewport", new { name, offset = viewer.VerticalOffset, end = viewer.ScrollableHeight,
                        viewport = viewer.ViewportHeight, changeViewCount = ScrollCount(follower) });
                }

                await AtBottom(mainList, mainFollower, "main-reaches-end-after-pressure");
                mainToggle.IsChecked = false;
                var mainViewer = FindViewer(mainList)!;
                mainViewer.ChangeView(null, Math.Max(0, mainViewer.ScrollableHeight - mainViewer.ViewportHeight * 3), null, true);
                await Task.Delay(250);
                var pausedMainCalls = ScrollCount(mainFollower);
                Add(Enumerable.Range(0, 6).Select(i => Row("Refinement", text, "provider_item_result")));
                await WaitFor(() => !Field<bool>(window, "_activityRowsDirty"), "main-paused-rows-presented");
                await Task.Delay(250);
                Require(ScrollCount(mainFollower) == pausedMainCalls, "main-paused-does-not-follow");
                Require(mainViewer.ScrollableHeight - mainViewer.VerticalOffset > 2, "main-paused-remains-away-from-end");
                mainToggle.IsChecked = true;
                await AtBottom(mainList, mainFollower, "main-resume-reaches-end");

                Set(window, "_servicePanelOpen", true);
                Field<FrameworkElement>(window, "ServiceOverlay").Visibility = Visibility.Visible;
                serviceToggle.IsChecked = true;
                Call(window, "UpdateServicePanelLayout");
                Add(Enumerable.Range(0, 30).Select(i => Row("Refinement", text, "provider_item_result")));
                Call(window, "RefreshServiceActivities");
                await AtBottom(serviceList, serviceFollower, "service-reaches-end");
                serviceToggle.IsChecked = false;
                var serviceViewer = FindViewer(serviceList)!;
                serviceViewer.ChangeView(null, Math.Max(0, serviceViewer.ScrollableHeight - serviceViewer.ViewportHeight * 2), null, true);
                await Task.Delay(250);
                var pausedServiceCalls = ScrollCount(serviceFollower);
                Add([Row("Refinement", text, "provider_item_result")]);
                await WaitFor(() => !Field<bool>(window, "_activityRowsDirty"), "service-paused-row-presented");
                await Task.Delay(250);
                Require(ScrollCount(serviceFollower) == pausedServiceCalls, "service-paused-does-not-follow");
                Require(serviceViewer.ScrollableHeight - serviceViewer.VerticalOffset > 2, "service-paused-remains-away-from-end");
                serviceToggle.IsChecked = true;
                Call(window, "RefreshServiceActivities");
                Call(serviceFollower, "RequestFollow");
                await AtBottom(serviceList, serviceFollower, "service-resume-reaches-end");

                if (logRetentionChecks) await CheckLogRetentionAsync(window, projectId);

                // This invokes the real stop path with null runtime/startup identities.
                // No provider, game, storage lease or translation cache ever existed.
                await (Task)Call(window, "StopRuntimeAsync", "Synthetic preview stopped.")!;
                await WaitFor(() => !Field<bool>(window, "_activityRowsDirty")
                    && !Pending(mainFollower) && !Pending(serviceFollower), "stop-quiescent");
                await Task.Delay(200);
                Require(Field<object?>(window, "_runtime") is null && Field<object?>(window, "_startupTask") is null
                    && Field<object?>(window, "_stopTask") is null, "stop-no-runtime-or-pending-tasks");
                Require(!Field<DispatcherTimer>(window, "_activityPresentationTimer").IsEnabled, "stop-reveal-timer-quiescent");
                Call(window, "AssertPreviewIsolation", "activity-stress-after-stop");

                // Keep an unshown window owned by this harness alive briefly, so the
                // real Closed callback and queued follower callback can finish safely.
                cover = new Window { Title = "Isolated close verification keeper", Content = new Grid() };
                cover.AppWindow.Hide();
                Call(mainFollower, "RequestFollow");
                Call(serviceFollower, "RequestFollow");
                window.Close();
                await Task.Delay(250);
                Require(Field<bool>(window, "_windowClosed"), "main-window-closed");
                Require(!Pending(mainFollower) && !Pending(serviceFollower), "closed-no-pending-followers");
                Require(!Field<DispatcherTimer>(window, "_runtimeUiTimer").IsEnabled
                    && !Field<DispatcherTimer>(window, "_activityPresentationTimer").IsEnabled
                    && !Field<DispatcherTimer>(window, "_activityTimer").IsEnabled, "closed-ui-timers-stopped");
                var closedMainCalls = ScrollCount(mainFollower);
                var closedServiceCalls = ScrollCount(serviceFollower);
                Call(mainFollower, "RequestFollow");
                Call(serviceFollower, "RequestFollow");
                await Task.Delay(250);
                Require(ScrollCount(mainFollower) == closedMainCalls && ScrollCount(serviceFollower) == closedServiceCalls
                    && !Pending(mainFollower) && !Pending(serviceFollower), "closed-late-requests-ignored");
            }
        }
        catch (Exception exception)
        {
            var actual = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
            error = actual.GetType().FullName + ": " + actual.Message;
            Mark("stress-error", new { type = actual.GetType().FullName, message = actual.Message });
        }
        finally
        {
            watchdog?.Dispose(); heartbeatTimer.Stop();
            var result = new { status = error is null ? "passed" : "failed", error, elapsedSeconds = Lifetime.Elapsed.TotalSeconds,
                scenario, requestedSeconds = seconds, finalFollowingChecks, logRetentionChecks,
                completedLogCleanups = Field<long>(window, "_completedLogCleanups"), assertions = Assertions.ToArray(),
                crashOutcome = error is null ? "not_reproduced" : "test_failed", producedRows = ProducedRows, displayBodyChanges = DisplayChanges,
                partialChangeEvents = revealedRows, completedChangeEvents = fullyRevealedRows, incompleteRows,
                recyclingEstimate = recycledRows, maximumRows, coverTransitions, minimizedTransitions,
                uiTicks = UiTicks, maximumUiHeartbeatGapMs = MaximumHeartbeatGapTicks * 1000d / Stopwatch.Frequency,
                candidateAppSha256 = Hash(Path.Combine(AppContext.BaseDirectory, "EnCn.LiveTranslator.App.dll")),
                candidateCoreSha256 = Hash(Path.Combine(AppContext.BaseDirectory, "EnCn.LiveTranslator.Core.dll")),
                limitations = new[] { "Synthetic text and state only; not a real game save test", "Native crash may prevent final report; use marker/PID and WER evidence" } };
            File.WriteAllText(Path.Combine(Output, "activity-stress-result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Mark("complete", new { passed = error is null });
            cover?.Close();
            if (!Field<bool>(window, "_windowClosed")) window.Close();
            Application.Current.Exit();
        }
    }

    private static async Task CheckLogRetentionAsync(MainWindow window, string projectId)
    {
        Phase = "log-retention-checks";
        var generation = Field<long>(window, "_lifecycleGeneration");
        var selected = Field<object>(window, "_selectedProject");
        var progressText = Field<TextBlock>(window, "TotalLinesValue").Text;
        var state = Field<object>(window, "_uiState");
        var visible = Field<IList>(window, "_visibleActivity");
        var service = Field<IList>(window, "_visibleServiceActivity");
        var buffers = Field<IDictionary>(window, "_projectActivity");
        await (Task)Call(window, "ClearObservationLogsAsync")!;
        var timestamp = DateTimeOffset.UtcNow;
        ActivityRow Entry(long sequence, string eventName, string? outcome = null, string? context = "scene") => ActivityRow.FromEntry(new(
            timestamp, "synthetic-retention", sequence, eventName,
            outcome == "failed" ? TranslationActivityCategory.Failure : eventName == "capture" ? TranslationActivityCategory.Capture : TranslationActivityCategory.Refinement,
            "Synthetic retention", Text: "Same synthetic source", Translation: eventName == "capture" ? null : "新的合成译文",
            Outcome: outcome, Kind: "dialogue", Context: context));
        var oldRow = Entry(1, "capture");
        Call(window, "AddProjectActivity", projectId, new[] { oldRow, Entry(2, "capture"), Entry(3, "capture", context: "other scene"),
            Entry(4, "provider_item_result"), Entry(5, "provider_item_result"), Entry(6, "provider_progress", "failed"), Entry(7, "progress_observed") });
        var mainRows = Property<IList>(buffers[projectId]!, "Rows").Cast<ActivityRow>().ToArray();
        Require(mainRows.Count(row => row.Event == "capture") == 2, "repeat-capture-coalesced-distinct-context-retained");
        Require(mainRows.Count(row => row.Event == "provider_item_result") == 2
            && mainRows.Any(row => row.Event == "provider_progress" && row.Category == "Failure")
            && mainRows.All(row => row.Event != "progress_observed"), "results-errors-retained-observation-noise-omitted");
        Call(window, "AddProjectActivity", "synthetic-other-project", new[] { Entry(8, "capture") });
        Call(window, "RebuildVisibleActivity");
        Require(visible.Count > 0 && service.Count > 0 && buffers.Count == 2, "multi-project-and-service-logs-seeded");
        Call(window, "QueueRuntimeUiMessage", null, generation, "Synthetic repeated diagnostic", true);
        Call(window, "QueueRuntimeUiMessage", null, generation, "Synthetic repeated diagnostic", true);
        Require(Property<int>(Field<object>(window, "_pendingDebugMessages"), "Count") == 1, "duplicate-debug-message-coalesced");
        Call(window, "QueueRuntimeUiMessage", null, generation, "Synthetic current work retained", false);
        var pendingStatus = Field<object>(window, "_pendingRuntimeStatus");
        Field<TextBox>(window, "DebugTextBox").Text = "Old hidden diagnostic text";
        Field<TextBox>(window, "StatusHistoryTextBox").Text = "Old hidden status history";
        Call(Field<object>(window, "_activityViewportFollower"), "RequestFollow");
        Call(Field<object>(window, "_serviceViewportFollower"), "RequestFollow");
        await (Task)Call(window, "ClearObservationLogsAsync")!;
        Require(visible.Count == 0 && service.Count == 0 && buffers.Count == 0, "all-project-service-and-visible-logs-cleared");
        Require(Property<int>(Field<object>(window, "_pendingDebugMessages"), "Count") == 0
            && Field<TextBox>(window, "DebugTextBox").Text.Length == 0 && Field<TextBox>(window, "StatusHistoryTextBox").Text.Length == 0,
            "queued-and-hidden-diagnostics-cleared");
        Require(Field<IList>(window, "_activityReveals").Count == 0 && !Field<bool>(window, "_activityRowsDirty")
            && !Property<bool>(Field<object>(window, "_activityViewportFollower"), "IsPending")
            && !Property<bool>(Field<object>(window, "_serviceViewportFollower"), "IsPending"), "reveal-and-follow-work-released");
        Require(Field<long>(window, "_lifecycleGeneration") == generation && Equals(Field<object>(window, "_uiState"), state)
            && ReferenceEquals(Field<object>(window, "_selectedProject"), selected)
            && Field<string>(window, "_runningProjectId") == projectId
            && Field<TextBlock>(window, "TotalLinesValue").Text == progressText
            && ReferenceEquals(Field<object>(window, "_pendingRuntimeStatus"), pendingStatus), "current-session-status-and-progress-preserved");
        Call(window, "AddProjectActivity", projectId, new[] { oldRow });
        Call(window, "AddProjectActivity", "synthetic-other-project", new[] { oldRow });
        Call(window, "RebuildVisibleActivity");
        Require(visible.Count == 0 && service.Count == 0
            && buffers.Values.Cast<object>().All(buffer => Property<IList>(buffer, "Rows").Count == 0), "cleared-history-cannot-reload-in-any-project");
        timestamp = DateTimeOffset.UtcNow;
        Call(window, "AddProjectActivity", projectId, new[] { Entry(9, "provider_item_result") });
        var wait = Stopwatch.StartNew();
        while (Field<bool>(window, "_activityRowsDirty") || visible.Count != 1)
        {
            if (wait.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Post-cleanup result was not displayed.");
            await Task.Delay(25);
        }
        Require(visible.Count == 1 && service.Count == 1, "new-results-resume-after-clearing");
    }

    private static T Field<T>(object owner, string name) => (T)(owner.GetType().GetField(name, PrivateInstance)
        ?? throw new MissingFieldException(owner.GetType().Name, name)).GetValue(owner)!;
    private static void Set(object owner, string name, object? value) => (owner.GetType().GetField(name, PrivateInstance)
        ?? throw new MissingFieldException(owner.GetType().Name, name)).SetValue(owner, value);
    private static T Property<T>(object owner, string name) => (T)(owner.GetType().GetProperty(name, PrivateInstance | BindingFlags.Public)
        ?? throw new MissingMemberException(owner.GetType().Name, name)).GetValue(owner)!;
    private static object? Call(object owner, string name, params object?[] args) => (owner.GetType().GetMethod(name, PrivateInstance)
        ?? throw new MissingMethodException(owner.GetType().Name, name)).Invoke(owner, args);
    private static string? Option(string[] args, string name) { var index = Array.IndexOf(args, name); return index < 0 ? null : args[index + 1]; }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static void Require(bool result, string name) { Assertions.Add(new { name, passed = result }); Mark("assert", new { name, passed = result }); if (!result) throw new InvalidOperationException(name); }
    private static ScrollViewer? FindViewer(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ScrollViewer viewer) return viewer;
            if (FindViewer(child) is { } nested) return nested;
        }
        return null;
    }
    private static void Mark(string name, object? data = null)
    {
        lock (MarkerGate) File.AppendAllText(Path.Combine(Output, "activity-stress-markers.jsonl"),
            JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, elapsedMs = Lifetime.Elapsed.TotalMilliseconds, pid = Environment.ProcessId, name, phase = Phase, data }) + Environment.NewLine);
    }
}
