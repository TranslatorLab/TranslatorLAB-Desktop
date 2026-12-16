using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace EnCn.LiveTranslator.App;

/// <summary>
/// Follows a changing log by viewport coordinates. Never queues an item/container
/// anchor: a recycled item can disappear before WinUI executes ScrollIntoView.
/// </summary>
internal sealed class LogViewportFollower : IDisposable
{
    private readonly ListView _list;
    private readonly Func<bool> _shouldFollow;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private ScrollViewer? _viewer;
    private bool _queued;
    private bool _requested;
    private bool _disposed;
    private long _lastScroll;
    private long _generation;

    internal LogViewportFollower(ListView list, Func<bool> shouldFollow)
    {
        _list = list;
        _shouldFollow = shouldFollow;
        _list.Loaded += ListLoaded;
        _timer.Tick += TimerTick;
    }

    internal long ChangeViewCount { get; private set; }
    internal bool IsPending => _requested || _queued || _timer.IsEnabled;

    internal void RequestFollow()
    {
        if (_disposed) return;
        if (!_shouldFollow()) { _requested = false; _timer.Stop(); return; }
        _requested = true;
        if (_queued || _timer.IsEnabled) return;
        if (Stopwatch.GetElapsedTime(_lastScroll).TotalMilliseconds < 100) { _timer.Start(); return; }
        _queued = true;
        var generation = _generation;
        if (!_list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => Flush(generation)))
        {
            _queued = false;
            _requested = false;
        }
    }

    private void ListLoaded(object sender, RoutedEventArgs args) => RequestFollow();
    private void TimerTick(object? sender, object args) { _timer.Stop(); RequestFollow(); }

    private void Flush(long generation)
    {
        if (_disposed || generation != _generation) return;
        _queued = false;
        _requested = false;
        if (_disposed || !_shouldFollow() || !_list.IsLoaded) return;
        AttachViewer();
        if (_viewer is not { ViewportHeight: > 0 } viewer) return;
        var end = viewer.ScrollableHeight;
        if (!double.IsFinite(end) || end < 0 || Math.Abs(end - viewer.VerticalOffset) <= 1) return;
        _lastScroll = Stopwatch.GetTimestamp();
        if (viewer.ChangeView(null, end, null, disableAnimation: true)) ChangeViewCount++;
        // LayoutUpdated will request one more coalesced follow if a new extent
        // appears later. Do not force UpdateLayout or retain a log row here.
    }

    private void AttachViewer()
    {
        var viewer = FindViewer(_list);
        if (ReferenceEquals(viewer, _viewer)) return;
        if (_viewer is not null) _viewer.LayoutUpdated -= ViewportLayoutUpdated;
        _viewer = viewer;
        if (_viewer is not null) _viewer.LayoutUpdated += ViewportLayoutUpdated;
    }

    private void ViewportLayoutUpdated(object? sender, object args)
    {
        if (_disposed || !_shouldFollow() || _viewer is not { ViewportHeight: > 0 } viewer) return;
        if (double.IsFinite(viewer.ScrollableHeight) && viewer.ScrollableHeight - viewer.VerticalOffset > 1)
            RequestFollow();
    }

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

    internal void Reset()
    {
        if (_disposed) return;
        ++_generation;
        _requested = false;
        _queued = false;
        _timer.Stop();
        if (_viewer is not null) _viewer.LayoutUpdated -= ViewportLayoutUpdated;
        _viewer = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ++_generation;
        _requested = false;
        _queued = false;
        _timer.Stop();
        _timer.Tick -= TimerTick;
        _list.Loaded -= ListLoaded;
        if (_viewer is not null) _viewer.LayoutUpdated -= ViewportLayoutUpdated;
        _viewer = null;
    }
}
