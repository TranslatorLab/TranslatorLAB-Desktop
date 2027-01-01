using TranslatorLab.App;

namespace TranslatorLab.Adapters;

// An explicit connection lasts for the selected project in this app session.
// Bind both the catalog id and executable. Reuse the same request counter for
// retries, pauses, starting the game, and later pretranslation of that project.
internal sealed class ProjectConnection(GameProject project, string id, string name,
    string model, int limit, ITextAdapter adapter, string? effort=null, bool fast=false,
    string? sample=null, string? balance=null)
{
    internal string Id { get; } = id;
    internal string Name { get; } = name;
    internal string Model { get; } = model;
    internal int Limit { get; } = limit;
    internal string? Effort { get; } = effort;
    internal bool Fast { get; } = fast;
    internal string? Sample { get; } = sample;
    internal string? Balance { get; } = balance;
    internal int Remaining => adapter switch
    {
        LocalAgentAdapter agent => agent.RemainingRequests,
        ChatAdapter chat => chat.RemainingRequests,
        _ => Limit
    };
    internal ServiceFailure? Error => ServiceFailureInfo.For(adapter);
    internal string Label => string.IsNullOrEmpty(Model) ? Name : Name + " · " + Model;
    internal bool Matches(GameProject? other) => other != null && project.Id.Length > 0 &&
        project.Id == other.Id && project.ExecutablePath.Length > 0 &&
        string.Equals(project.ExecutablePath, other.ExecutablePath, StringComparison.OrdinalIgnoreCase);
    internal ITextAdapter AdapterFor(GameProject other) => Matches(other) ? adapter :
        throw new InvalidOperationException("API project selection changed.");

    internal static ProjectConnection? ForQueue(ProjectConnection? active, bool manual, GameProject[] projects) =>
        manual && projects.Length == 1 && active?.Matches(projects[0]) == true ? active : null;
}
