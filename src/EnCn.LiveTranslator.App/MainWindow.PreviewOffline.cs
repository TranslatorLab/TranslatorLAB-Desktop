using System.Text.Json;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Windows.Graphics;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private sealed record OfflinePreviewStep(string Name, RuntimeUiState State, bool OfflineOnly,
        bool Enabled, bool Scanning = false, bool Priority = false);

    private async Task CaptureOfflineCommandPreviewsAsync(string directory)
    {
        if (!_previewMode || _runtime is not null || _startupTask is not null || _liveAttachmentTask is not null)
            throw new InvalidOperationException("Offline command previews require an isolated window without a runtime.");
        OfflinePreviewStep[] steps =
        [
            new("IdleOffline", RuntimeUiState.Idle, false, false),
            new("ScanningOffline", RuntimeUiState.Starting, true, true, Scanning: true),
            new("RunningOffline", RuntimeUiState.Running, true, true),
            new("PausedOffline", RuntimeUiState.Running, true, false),
            new("LiveOffline", RuntimeUiState.Running, false, true),
            new("CurrentGamePriority", RuntimeUiState.Running, false, true, Priority: true),
        ];
        var oldState = _uiState;
        var captures = new List<object>();
        var sample = new TranslationProgressSnapshot(TotalKnownLines: 400, TranslatedLines: 132,
            SessionNewlyTranslatedLines: 32, SessionElapsedSeconds: 20, AverageLinesPerSecond: 1.6,
            IsCatalogInitialized: true);
        try
        {
            QuickLanguageFlyout.Hide();
            QuickSettingsFlyout.Hide();
            foreach (var language in new[] { "zh-Hans", "en", "zh-Hant" })
            foreach (var width in new[] { 1280, 960 })
            {
                InitializeLocalization(language);
                var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1;
                var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id,
                    Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
                AppWindow.Resize(new SizeInt32(Math.Min((int)Math.Ceiling(width * scale), area.Width),
                    Math.Min((int)Math.Ceiling(860 * scale), area.Height)));
                foreach (var step in steps)
                {
                    _uiState = step.State;
                    _offlinePreviewCommands = SessionCommandPresentation.Create(true,
                        step.State == RuntimeUiState.Idle, step.State == RuntimeUiState.Starting, false,
                        step.OfflineOnly && step.State == RuntimeUiState.Running, step.Enabled, false,
                        true, step.Scanning, false);
                    StopButton.IsEnabled = step.State != RuntimeUiState.Idle;
                    SourceLanguageComboBox.IsEnabled = TargetLanguageComboBox.IsEnabled = step.State == RuntimeUiState.Idle;
                    UpdateTranslationEngineUi();
                    UpdateShellSummary();
                    var offline = step.State == RuntimeUiState.Idle ? null
                        : new OfflineProgressPresentation(step.Enabled, step.Scanning, step.Priority, 268, step.OfflineOnly);
                    RenderTranslationProgress(step.Scanning ? null : sample, null, step.State, offline);
                    CurrentWorkTextBlock.Text = UiText(offline?.Hint ?? "开始后显示翻译进度与平均速度。", 268);
                    SessionStateTextBlock.Text = UiText(offline?.Phase ?? "准备就绪") + " · Aurora Tale";
                    await SettlePreviewLayoutAsync();
                    var prefix = $"offline-{language}-{width}-{step.Name}";
                    var offlineBounds = OfflinePreviewBounds(OfflineTranslationButton);
                    var serviceBounds = OfflinePreviewBounds(QuickServiceButton);
                    var languageBounds = OfflinePreviewBounds(QuickLanguageButton);
                    var addBounds = OfflinePreviewBounds(CommandBarAddButton);
                    AssertPreview(prefix + "-placement", addBounds.Right <= languageBounds.Left
                        && languageBounds.Right <= offlineBounds.Left && offlineBounds.Right <= serviceBounds.Left
                        && Math.Abs(offlineBounds.Y - serviceBounds.Y) < 1
                        && Math.Abs(offlineBounds.Height - 36) < 1,
                        "Offline translation is a 36px button directly before the model selector; footer controls do not overlap.");
                    var expectedLaunch = step.State == RuntimeUiState.Idle || step.OfflineOnly && step.State == RuntimeUiState.Running;
                    AssertPreview(prefix + "-commands", (LaunchButton.Visibility == Visibility.Visible) == expectedLaunch
                        && (StopButton.Visibility == Visibility.Visible) == (step.State != RuntimeUiState.Idle && !step.Scanning)
                        && OfflineTranslationLabel.Text == UiText(step.Scanning ? "取消离线启动" : step.Enabled ? "暂停离线" : "离线翻译"),
                        "Offline startup owns cancellation; an owned offline session retains game launch and whole-session stop.");
                    AssertPreview(prefix + "-settings", QuickDeviceComboBox.IsEnabled == (step.State == RuntimeUiState.Idle)
                        && QuickSourceLanguageComboBox.IsEnabled == (step.State == RuntimeUiState.Idle),
                        "An active offline or live session keeps its language and compute device fixed.");
                    if (step.Name == "PausedOffline")
                        AssertPreview(prefix + "-paused", !PrimaryProgressRing.IsActive && PrimaryProgressBar.ShowPaused,
                            "Paused offline work retains progress without showing active inference.");
                    if (step.Priority)
                        AssertPreview(prefix + "-priority", PrimaryProgressPhase.Text == UiText("当前游戏优先"),
                            "The original progress lane explicitly explains current-game priority.");
                    await SavePreviewBitmapAsync(directory, prefix + ".png", RootGrid, _ => { });
                    captures.Add(new { name = prefix, language, width, state = step.Name, offlineBounds, serviceBounds,
                        phase = PrimaryProgressPhase.Text, hint = SessionHintTextBlock.Text });
                }
            }
        }
        finally
        {
            _offlinePreviewCommands = null;
            _uiState = oldState;
            SourceLanguageComboBox.IsEnabled = TargetLanguageComboBox.IsEnabled = oldState == RuntimeUiState.Idle;
            UpdateTranslationEngineUi();
            UpdateShellSummary();
            await File.WriteAllTextAsync(Path.Combine(directory, "offline-preview-results.json"), JsonSerializer.Serialize(new
            {
                scope = "Synthetic UI state and progress only; no runtime, game, model, real settings or project file is used.",
                expectedSnapshots = 36, actualSnapshots = captures.Count, captures,
                assertions = _previewAssertions.Where(item => item.Name.StartsWith("offline-", StringComparison.Ordinal)),
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private Rect OfflinePreviewBounds(FrameworkElement element)
    {
        var position = element.TransformToVisual(CommandBarContainer).TransformPoint(new Point(0, 0));
        return new Rect(position.X, position.Y, element.ActualWidth, element.ActualHeight);
    }
}
