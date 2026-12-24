using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TranslatorLab.App;

public sealed record ComparisonRow(string Number, string Source, string Translation, string Status)
{
    internal TranslationLineDetail? Original { get; init; }
    public string EditLabel { get; init; } = "";
    public Visibility EditVisibility => Original?.CanCorrect == true ? Visibility.Visible : Visibility.Collapsed;
    public override string ToString() => Number + " " + Status;
}

public partial class MainWindow
{
    private const int PageSize = 50;
    private readonly ObservableCollection<ComparisonRow> _lines = [];
    private readonly ObservableCollection<TranslationGroupItem> _directory = [];
    private TranslationGroupDetails? _details;
    private GameProject? _detailsProject;
    private TranslationRuntime? _detailsRuntime;
    private string? _detailsKey;
    private ProgressGroup? _section;
    private int _page, _chapter, _directoryPage;
    private bool _returnToDirectory, _settingPage, _detailsPaused;
    private long _viewGeneration, _nextDetailRefresh;
    private Task? _detailRead;

    private void TrimDetailHistory(string keep)
    {
        const long maximum = 128L * 1024 * 1024;
        long bytes = 0;
        foreach (var pair in _progressHistory.Reverse().ToArray())
        {
            if (pair.Value.Details is not { } details) continue;
            bytes += details.EstimatedBytes;
            if (bytes > maximum && pair.Key != keep && pair.Key != _progressOwnerKey)
                _progressHistory[pair.Key] = pair.Value with { Details = null };
        }
    }

    private void BindDetails(string? key, GameProject? project, TranslationRuntime? runtime,
        TranslationGroupDetails? details, bool paused)
    {
        if (key != _detailsKey || !ReferenceEquals(details, _details))
        {
            bool keep = _section != null && key == _detailsKey && details != null && _details != null &&
                details.SameScope(_details) && (_chapter <= 0 ||
                _details.TryGetChapterIdentity(_chapter, out var id) && details.TryGetChapterIdentity(_chapter, out var next) && id == next);
            if (!keep) ClearDetails();
            else ResetPage();
        }
        _details = details;
        _detailsKey = key;
        _detailsProject = project;
        _detailsRuntime = runtime;
        _detailsPaused = paused;
        if (_section == null) return;
        RefreshDetails();
    }

    private void ClearDetails()
    {
        if (_section != null) ResetPage();
        _details = null;
        _detailsKey = null;
        _detailsRuntime = null;
        _detailsProject = null;
        _section = null;
        ComparisonPanel.Visibility = Visibility.Collapsed;
        SyncSummary();
    }

    private void ResetPage()
    {
        ++_viewGeneration;
        _detailRead = null;
        _nextDetailRefresh = 0;
        _lines.Clear();
        _directory.Clear();
        DetailPaging.Visibility = Visibility.Collapsed;
        DetailCount.Text = "";
        DetailEmpty.Text = "";
        DetailMessage.Text = "";
        FindScrollViewer(ComparisonList)?.ChangeView(null, 0, null, disableAnimation:true);
    }

    private void ExpandGroupClicked(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: TranslationGroupItem item }) ExpandGroup(item.Row);
    }

    private void ExpandGroup(TranslationGroupRow row)
    {
        if (row.Group != ProgressGroup.Chapter && row.Group == ExpandedSummary)
        {
            CloseSection();
            return;
        }
        if (row.Group == ProgressGroup.Chapter && _section == row.Group && _chapter == row.ChapterNumber)
        {
            CloseSection();
            return;
        }
        _returnToDirectory = _section == ProgressGroup.Chapters && row.Group == ProgressGroup.Chapter;
        _directoryPage = _returnToDirectory ? _page : 0;
        if (!_returnToDirectory) OnlyFailed.IsChecked = false;
        ShowSection(row.Group, row.ChapterNumber, 0);
    }

    private void ShowSection(ProgressGroup section, int chapter, int page)
    {
        ResetPage();
        _section = section;
        _chapter = chapter;
        _page = page;
        bool directory = section == ProgressGroup.Chapters;
        SyncSummary();
        ResizeComparison();
        ComparisonPanel.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_windowClosed || _section != section || _chapter != chapter) return;
            ComparisonPanel.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 1 });
        });
        OnlyFailed.Visibility = directory ? Visibility.Visible : Visibility.Collapsed;
        LineHeadings.Visibility = directory ? Visibility.Collapsed : Visibility.Visible;
        ComparisonList.ItemsSource = null;
        ComparisonList.ItemTemplate = (DataTemplate)RootGrid.Resources[directory ? "GroupProgressTemplate" : "ComparisonTemplate"];
        ComparisonList.ItemsSource = directory ? _directory : _lines;
        RefreshDetails();
    }

    private void DetailBackClicked(object sender, RoutedEventArgs args)
    {
        if (!_returnToDirectory) { CollapseDetailsClicked(sender,args); return; }
        _returnToDirectory = false;
        ShowSection(ProgressGroup.Chapters, 0, _directoryPage);
    }

    private void CollapseDetailsClicked(object sender, RoutedEventArgs args) => CloseSection();

    private void CloseSection()
    {
        _section = null;
        ResetPage();
        ComparisonPanel.Visibility = Visibility.Collapsed;
        SyncSummary();
    }

    private ProgressGroup? ExpandedSummary => _section == ProgressGroup.Chapter ? ProgressGroup.Chapters : _section;
    private int _summarySplit = -1, _summaryCount = -1;

    private void SyncSummary()
    {
        // Put the single, paged detail view directly under its heading. Progress
        // ticks update the existing row objects without moving keyboard focus.
        var split = _groupRows.Count;
        for (int i = 0; i < _groupRows.Count; ++i)
        {
            bool open = _groupRows[i].Row.Group == ExpandedSummary;
            _groupRows[i].Expand(open);
            if (open) split = i + 1;
        }
        if (split == _summarySplit && _summaryCount == _groupRows.Count) return;
        _summarySplit = split;
        _summaryCount = _groupRows.Count;
        GroupSummaryRows.ItemsSource = _groupRows.Take(split).ToArray();
        GroupSummaryTail.ItemsSource = _groupRows.Skip(split).ToArray();
    }

    private void ResizeComparison()
    {
        if (_section == null) return;
        double available = Math.Clamp(GroupProgressList.ActualHeight - 68, 224, 520);
        int count = _section == ProgressGroup.Chapters ? _directory.Count : _lines.Count;
        // Fit short name lists without leaving a second, mostly empty page.
        // Keep a bounded scrolling viewport for wrapped text and long groups.
        ComparisonPanel.Height = count is > 0 and <= 6
            ? Math.Min(available, 88 + 55 * count + (DetailPaging.Visibility == Visibility.Visible ? 42 : 0))
            : available;
    }

    private void FailedFilterClicked(object sender, RoutedEventArgs args) => ShowSection(ProgressGroup.Chapters, 0, 0);

    private void DetailPageClicked(object sender, RoutedEventArgs args) =>
        DetailPage.Value += ReferenceEquals(sender, PrevDetailPage) ? -1 : 1;

    private void DetailPageChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_settingPage || _section == null) return;
        var page = double.IsFinite(args.NewValue) ? Math.Clamp(Math.Truncate(args.NewValue), 1, sender.Maximum) : _page + 1;
        if (args.NewValue != page) { sender.Value = page; return; }
        if ((int)page - 1 != _page) ShowSection(_section.Value, _chapter, (int)page - 1);
    }

    private void RefreshDetails()
    {
        if (_section is not { } section) return;
        DetailTitle.Text = section == ProgressGroup.Chapter ? UiText("第 {0:N0} 章", _chapter)
            : _groupRows.FirstOrDefault(row => row.Row.Group == section)?.Row.Label ?? UiText("其他文本");
        DetailBackIcon.Glyph = _returnToDirectory ? "\uE72B" : "\uE70E";
        AutomationProperties.SetName(ComparisonList, DetailTitle.Text);
        var retry = _chapter > 0 && _details != null && _details.TryGetChapterIdentity(_chapter, out var id)
            && _details.IsFailedChapter(id);
        RetryFromDetail.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        RetryFromDetail.IsEnabled = !_previewMode && _chapterRetryTask == null;
        DetailMessage.Text = _detailsKey == _retryMessageKey ? _retryMessage : "";
        if (_details == null)
        {
            DetailEmpty.Text = UiText("开始翻译后可查看原文与译文。");
            DetailEmpty.Visibility = Visibility.Visible;
            return;
        }
        if (_detailRead is { IsCompleted: false } || Environment.TickCount64 < _nextDetailRefresh) return;
        _nextDetailRefresh = Environment.TickCount64 + 900;
        _detailRead = ReadDetailsAsync(_details, section, _page, _chapter, OnlyFailed.IsChecked == true, _viewGeneration);
    }

    private async Task ReadDetailsAsync(TranslationGroupDetails details, ProgressGroup section, int page, int chapter,
        bool failedOnly, long generation)
    {
        bool Stale() => _closingRequested || _windowClosed || generation != _viewGeneration || !ReferenceEquals(details, _details);
        try
        {
            int total;
            if (section == ProgressGroup.Chapters)
            {
                var data = await Task.Run(() => details.ReadChapters(page * PageSize, PageSize, failedOnly));
                if (Stale()) return;
                total = data.Total;
                ApplyRows(_directory, data.Items.Select(c => TranslationGroupPresentation.DirectoryRow(c, _effectiveUiLanguage, _detailsPaused)));
            }
            else
            {
                var group = LineGroup(section);
                var data = await Task.Run(() => details.ReadLines(group, page * PageSize, PageSize, chapter));
                if (Stale()) return;
                total = data.Total;
                int index = 0;
                foreach (var line in data.Items)
                {
                    var status = line.IsCorrected ? UiText("已校对") : UiText(line.Status switch
                    {
                        TranslationDetailStatus.Active => "翻译中",
                        TranslationDetailStatus.Completed => "已完成",
                        TranslationDetailStatus.Cached => "已载入",
                        TranslationDetailStatus.Failed => "翻译失败",
                        TranslationDetailStatus.Native => "原文可用",
                        _ => "待翻译"
                    });
                    var row = new ComparisonRow(line.Position.ToString(), line.Source,
                        line.Status == TranslationDetailStatus.Native ? line.Source :
                        string.IsNullOrEmpty(line.Translation) ? "—" : line.Translation, status)
                    {
                        Original = line,
                        EditLabel = UiText("校对译文")
                    };
                    if (index == _lines.Count) _lines.Add(row);
                    else if (row != _lines[index]) _lines[index] = row;
                    index++;
                }
                while (_lines.Count > index) _lines.RemoveAt(_lines.Count - 1);
            }
            var pages = Math.Max(1, (total + PageSize - 1) / PageSize);
            if (page >= pages) { ShowSection(section, chapter, pages - 1); return; }
            DetailEmpty.Text = UiText(section == ProgressGroup.Chapters && failedOnly ? "没有失败的章节" : "无此类文本");
            DetailEmpty.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
            DetailCount.Text = total == 0 ? "" : UiText("{0:N0}–{1:N0} / {2:N0}", page * PageSize + 1, Math.Min(total,(page + 1)*PageSize),total);
            _settingPage = true;
            try
            {
                DetailPage.Maximum = pages;
                if (DetailPage.Value != page + 1) DetailPage.Value = page + 1;
            }
            finally { _settingPage = false; }
            PrevDetailPage.IsEnabled = page > 0;
            NextDetailPage.IsEnabled = page + 1 < pages;
            DetailPageTotal.Text = "/ " + pages.ToString();
            DetailPaging.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
            ResizeComparison();
        }
        catch (Exception) when (!Stale()) { DetailMessage.Text = UiText("无法读取当前页，请重新展开。"); }
        catch (Exception) when (Stale()) { }
    }
}
