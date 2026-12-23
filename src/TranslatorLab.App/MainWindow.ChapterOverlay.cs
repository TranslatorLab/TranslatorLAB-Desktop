using Microsoft.UI.Dispatching;

namespace TranslatorLab.App;

public partial class MainWindow
{
    private Action? _stopChapterTimer;
    private ChapterProgressOverlay? _chapterOverlay;
    private long _chapterCornerUntil;

    private void ReserveChapterCorner(bool error) =>
        _chapterCornerUntil = Environment.TickCount64 + (error ? 6800 : 3600);

    private void AttachChapterOverlay(TranslationRuntime runtime)
    {
        DetachChapterOverlay();
        if (_previewMode || _closingRequested || _windowClosed) return;
        try
        {
            var timer = _uiDispatcherQueue.CreateTimer();
            var generation = _lifecycleGeneration;
            var idle = TimeSpan.FromMilliseconds(180);
            var animating = TimeSpan.FromMilliseconds(33);
            timer.Interval = idle;
            timer.IsRepeating = true;
            long refreshAt = 0;
            nint game = 0;
            void Tick(DispatcherQueueTimer sender, object args)
            {
                if (generation != _lifecycleGeneration || !ReferenceEquals(runtime, _runtime)) return;
                if (_windowClosed || _closingRequested
                    || _uiState != RuntimeUiState.Running)
                {
                    DetachChapterOverlay();
                    return;
                }
                try
                {
                    var now = Environment.TickCount64;
                    var visible = false;
                    if (ChapterProgress.Read(runtime.ChapterProgressDirectory, now) is { } frame)
                    {
                        // Resolve only the window owned by this runtime. Never
                        // fall back to an unrelated foreground process.
                        if (now >= refreshAt)
                        {
                            game = runtime.TryGetDlss5GameWindowHandle();
                            refreshAt = now + 400;
                        }
                        _chapterOverlay ??= new ChapterProgressOverlay();
                        visible = _chapterOverlay.Present(game, frame, now, now < _chapterCornerUntil);
                    }
                    else
                    {
                        _chapterOverlay?.Hide();
                        refreshAt = 0;
                    }
                    var interval = visible ? animating : idle;
                    if (timer.Interval != interval) timer.Interval = interval;
                }
                catch (Exception error)
                {
                    // Rendering errors cannot interrupt translation or input.
                    DetachChapterOverlay();
                    RuntimeDebugMessage(runtime, generation, "翻译进度提示未能显示：" + error.GetType().Name);
                }
            }
            _stopChapterTimer = () =>
            {
                timer.Stop();
                timer.Tick -= Tick;
            };
            timer.Tick += Tick;
            timer.Start();
        }
        catch (Exception error)
        {
            DetachChapterOverlay();
            RuntimeDebugMessage(runtime, _lifecycleGeneration, "翻译进度提示未能启动：" + error.GetType().Name);
        }
    }

    private void DetachChapterOverlay()
    {
        _stopChapterTimer?.Invoke();
        _stopChapterTimer = null;
        _chapterOverlay?.Dispose();
        _chapterOverlay = null;
        _chapterCornerUntil = 0;
    }
}
