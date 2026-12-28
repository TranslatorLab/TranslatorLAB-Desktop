namespace TranslatorLab.App;

// The same predicate and ordering drive the list and the offline snapshot.
// No project metadata, disk access or title heuristics are needed here.
internal readonly record struct ProjectListFilter(ProjectEngine? Engine, string Search)
{
    internal bool Scoped => Engine.HasValue || !string.IsNullOrWhiteSpace(Search);
    internal bool LabelOnly => Engine is ProjectEngine.Unreal or ProjectEngine.Html;

    internal bool MatchesText(GameProject project)
    {
        var query = Search.Trim();
        return query.Length == 0 || project.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || project.ExecutablePath.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    internal GameProject[] Select(IEnumerable<GameProject> projects,
        IReadOnlyDictionary<string, ProjectEngine> engines)
    {
        var filter = this;
        return projects.Where(p => filter.MatchesText(p)
                && (filter.Engine == null || engines.TryGetValue(p.Id, out var engine) && engine == filter.Engine))
            .OrderByDescending(p => p.LastOpened)
            .ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
