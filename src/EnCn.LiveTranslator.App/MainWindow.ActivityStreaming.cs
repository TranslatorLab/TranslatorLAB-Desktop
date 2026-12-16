using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace EnCn.LiveTranslator.App;

public partial class MainWindow
{
    private sealed record RevealingActivity(ActivityRow Row, AdaptiveTextReveal Reveal, long Started);
    private readonly List<RevealingActivity> _activityReveals = [];
    private DispatcherTimer? _activityPresentationTimer;
    private bool _activityRowsDirty;
    private readonly Queue<(long Timestamp, int Count)> _activityRateSamples = new();

    private void InitializeActivityStreaming()
    {
        _activityPresentationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
        _activityPresentationTimer.Tick += ActivityPresentationTick;
    }

    private bool CanAnimateActivity => FollowLogToggle.IsChecked == true && _progressUiSettings.AnimationsEnabled
        && _uiState is not (RuntimeUiState.Stopping or RuntimeUiState.Closing)
        && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    private void ScheduleActivityPresentation(int added)
    {
        while (_activityRateSamples.Count >= 32) _activityRateSamples.Dequeue();
        _activityRateSamples.Enqueue((Stopwatch.GetTimestamp(), added));
        _activityRowsDirty = true;
        _activityPresentationTimer?.Start();
    }

    private double RecentActivityRate()
    {
        while (_activityRateSamples.TryPeek(out var sample) && Stopwatch.GetElapsedTime(sample.Timestamp).TotalSeconds > 1)
            _activityRateSamples.Dequeue();
        return _activityRateSamples.Sum(sample => sample.Count);
    }

    private void ActivityPresentationTick(object? sender, object args)
    {
        if (!_activityReady || _windowClosed || _closingRequested)
        {
            StopActivityStreaming();
            return;
        }
        if (_activityRowsDirty) PresentActivityRows();
        var changed = false;
        foreach (var item in _activityReveals.ToArray())
        {
            changed |= CanAnimateActivity
                ? item.Reveal.Advance(Stopwatch.GetElapsedTime(item.Started), _activityRowsDirty ? 12 : _activityReveals.Count - 1, RecentActivityRate())
                : item.Reveal.Complete();
            item.Row.SetDisplayBody(item.Reveal.VisibleText);
            if (item.Reveal.IsComplete) _activityReveals.Remove(item);
        }
        if (changed) FollowLatestActivity();
        if (!_activityRowsDirty && _activityReveals.Count == 0)
            _activityPresentationTimer?.Stop();
    }

    private void PresentActivityRows()
    {
        if (_selectedProject is null || !_projectActivity.TryGetValue(_selectedProject.Id, out var buffer))
        {
            _activityRowsDirty = false;
            return;
        }
        var desired = buffer.Rows.Where(MatchesActivityFilter).ToArray();
        var desiredKeys = desired.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        var desiredOrder = desired.Select((row, index) => (row.Key, index)).ToDictionary(pair => pair.Key, pair => pair.index, StringComparer.Ordinal);
        var started = Stopwatch.GetTimestamp();
        var operations = 0;
        // Bound both operations and UI-thread time per frame. The timeline reader
        // and translator can continue independently of a large visual backlog.
        bool HasBudget() => operations < 16 && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 4;
        var existingKeys = _visibleActivity.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        // During a burst, show the newest result on this frame, then fill older
        // offscreen history around it. The playback head of this log view must
        // not wait several seconds for hundreds of preceding rows to be realized.
        if (FollowLogToggle.IsChecked == true && desired.Length > 0
            && !existingKeys.Contains(desired[^1].Key) && desired.Count(row => !existingKeys.Contains(row.Key)) >= 12)
        {
            if (_visibleActivity.Count >= MaximumActivityRows)
            {
                var expired = _visibleActivity.FirstOrDefault(row => !desiredKeys.Contains(row.Key));
                if (expired is not null)
                {
                    _visibleActivity.Remove(expired);
                    expired.SetDisplayBody(expired.Body);
                    _activityReveals.RemoveAll(item => ReferenceEquals(item.Row, expired));
                    operations++;
                }
            }
            if (_visibleActivity.Count < MaximumActivityRows)
            {
                desired[^1].SetDisplayBody(desired[^1].Body);
                _visibleActivity.Add(desired[^1]);
                operations++;
            }
        }
        for (var i = _visibleActivity.Count - 1; i >= 0 && HasBudget(); i--)
        {
            if (desiredKeys.Contains(_visibleActivity[i].Key)) continue;
            var old = _visibleActivity[i];
            _visibleActivity.RemoveAt(i);
            old.SetDisplayBody(old.Body);
            _activityReveals.RemoveAll(item => ReferenceEquals(item.Row, old));
            operations++;
        }
        // Remove expired rows first; adding before pruning would exceed the cap.
        var pruning = _visibleActivity.Any(row => !desiredKeys.Contains(row.Key));
        var visibleKeys = _visibleActivity.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        var pending = desired.Where(row => !visibleKeys.Contains(row.Key)).ToArray();
        var added = 0;
        if (!pruning)
        {
            foreach (var row in pending)
            {
                if (!HasBudget()) break;
                // Only reveal the tail, never replay old history or hundreds of
                // offscreen rows. Bursts are completed immediately to keep up.
                var recent = Array.IndexOf(desired, row) >= Math.Max(0, desired.Length - 3);
                if (recent && CanAnimateActivity && row.Body.Length > 0)
                {
                    while (_activityReveals.Count >= 3)
                    {
                        _activityReveals[0].Row.SetDisplayBody(_activityReveals[0].Row.Body);
                        _activityReveals.RemoveAt(0);
                    }
                    var reveal = new AdaptiveTextReveal(row.Body);
                    reveal.Advance(TimeSpan.Zero, pending.Length - added - 1, RecentActivityRate());
                    row.SetDisplayBody(reveal.VisibleText);
                    if (!reveal.IsComplete) _activityReveals.Add(new(row, reveal, Stopwatch.GetTimestamp()));
                }
                else row.SetDisplayBody(row.Body);
                // A burst can already have presented its newest row. Insert the
                // preceding history in timestamp order without clearing the list.
                var index = 0;
                while (index < _visibleActivity.Count && desiredOrder[_visibleActivity[index].Key] < desiredOrder[row.Key]) index++;
                _visibleActivity.Insert(index, row);
                operations++;
                added++;
            }
        }
        _activityRowsDirty = pruning || added < pending.Length;
        // The hidden service panel is not populated. An open panel is reconciled
        // once per completed batch, not for every log row or every reveal frame.
        if (!_activityRowsDirty) RefreshServiceActivities();
        if (operations == 0) return;
        UpdateActivityEmptyState();
        FollowLatestActivity();
    }

    private void CompleteActivityReveals()
    {
        foreach (var item in _activityReveals) item.Row.SetDisplayBody(item.Row.Body);
        _activityReveals.Clear();
    }

    private void StopActivityStreaming()
    {
        _activityPresentationTimer?.Stop();
        if (_activityPresentationTimer is not null) _activityPresentationTimer.Tick -= ActivityPresentationTick;
        CompleteActivityReveals();
        _activityRowsDirty = false;
    }
}
