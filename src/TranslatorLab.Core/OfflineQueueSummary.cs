namespace TranslatorLab.App;

// In-memory view of one queue. The report retains the full attempt log.
// Keep only the newest result and its own counters for each registered ID.
internal sealed class OfflineQueueSummary<TResult> where TResult : class
{
    internal sealed record Row(string Id, string DisplayName, int Attempts = 0,
        TResult? Result = null, int Completed = 0, int Total = 0);

    private readonly Dictionary<string, Row> _rows = new(StringComparer.OrdinalIgnoreCase);
    private string? _active;

    internal TResult[] Results => _rows.Values.Select(row => row.Result).OfType<TResult>().ToArray();

    internal void Reset(IEnumerable<GameProject> projects)
    {
        _rows.Clear();
        _active = null;
        foreach (var project in projects)
            _rows.TryAdd(project.Id, new(project.Id, project.Title));
    }

    internal void Begin(GameProject project)
    {
        _active = project.Id;
        var attempts = _rows.GetValueOrDefault(project.Id)?.Attempts ?? 0;
        // An open failure on retry must not inherit the previous pass's counts.
        _rows[project.Id] = new(project.Id, project.Title, attempts + 1);
    }

    internal void Progress(OfflineTranslationSnapshot progress)
    {
        if (_active == null) return;
        var row = _rows[_active];
        var total = progress.IsScanning ? 0 : Math.Max(0, progress.TotalLines);
        var completed = Math.Clamp(progress.CompletedLines, 0, total);
        if (row.Total != total || row.Completed != completed)
            _rows[_active] = row with { Completed = completed, Total = total };
    }

    internal void End(string id, TResult result)
    {
        _rows[id] = _rows[id] with { Result = result };
        _active = null;
    }

    internal Row[] Snapshot(IEnumerable<GameProject> admitted)
    {
        // A user can prioritize an additional game that has not started yet.
        foreach (var project in admitted)
        {
            if (!_rows.TryGetValue(project.Id, out var current))
                _rows.Add(project.Id, new(project.Id, project.Title));
            else if (current.DisplayName != project.Title)
                _rows[project.Id] = current with { DisplayName = project.Title };
        }
        var rows = _rows.Values.ToArray();
        foreach (var group in rows.Select((row, index) => (row, index))
            .GroupBy(item => item.row.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() < 2) continue;
            // IDs are normally 32 hex digits. Extend colliding short prefixes.
            var length = 8;
            string ShortId(string id) => id[..Math.Min(length, id.Length)];
            while (length < 32 && group.Select(x => ShortId(x.row.Id))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() < group.Count()) length += 4;
            foreach (var (row, index) in group)
                rows[index] = row with { DisplayName = $"{row.DisplayName} [{ShortId(row.Id)}]" };
        }
        return rows;
    }
}
