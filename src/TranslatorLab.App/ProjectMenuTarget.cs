namespace TranslatorLab.App;

// A flyout may outlive its virtualized row. Use the original installation
// identity, but always read the latest saved options when a command runs.
internal sealed class ProjectMenuTarget(GameProject row, IReadOnlyList<GameProject> projects)
{
    internal GameProject? Current => projects.FirstOrDefault(project =>
        project.Id == row.Id && string.Equals(project.ExecutablePath, row.ExecutablePath,
            StringComparison.OrdinalIgnoreCase));

    internal string? Folder
    {
        get
        {
            var path = Current?.ExecutablePath;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
                || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
                return null;
            return Path.GetDirectoryName(path);
        }
    }

    internal Task RequestAsync(bool offline, Func<GameProject, bool, bool> canRequest,
        Func<GameProject, bool, Task> request) =>
        Current is { } project && canRequest(project, offline)
            ? request(project, offline) : Task.CompletedTask;

    internal bool TrySetDlss5(bool enabled, Func<GameProject, bool> canSet,
        Func<GameProject, bool, bool> save) =>
        Current is { } project && canSet(project) && save(project, enabled);
}
