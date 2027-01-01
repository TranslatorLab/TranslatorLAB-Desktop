using TranslatorLab.App;

namespace TranslatorLab.Adapters;

// An explicit connection lasts for the selected project in this app session.
// Bind both the catalog id and executable. Reuse the same request counter for
// retries, pauses, starting the game, and later pretranslation of that project.
internal sealed class ProjectConnection(GameProject project, string id, string name,
    string model, int limit, ITextAdapter adapter, string? effort=null, bool fast=false,
    string? sample=null, OnlineAllowance? balance=null)
{
    internal string Id { get; } = id;
    internal string Name { get; } = name;
    internal string Model { get; } = model;
    internal int Limit { get; } = limit;
    internal string? Effort { get; } = effort;
    internal bool Fast { get; } = fast;
    internal string? Sample { get; } = sample;
    internal string? Balance => Usage.Value?.Text;
    internal AllowanceStatus Usage {get;}=new(balance,RequestsLeft(adapter,limit));
    internal bool SupportsUsage => Id is "deepseek" or "codex";
    internal Task<OnlineAllowance?> ReadUsageAsync(CancellationToken token) => adapter switch
    {
        LocalAgentAdapter agent when Id=="codex" => agent.ReadAllowanceAsync(token),
        ChatAdapter chat when Id=="deepseek" => chat.ReadAllowanceAsync(token),
        _ => Task.FromResult<OnlineAllowance?>(null)
    };
    internal int Remaining => RequestsLeft(adapter,Limit);
    private static int RequestsLeft(ITextAdapter adapter,int limit) => adapter switch
    {
        LocalAgentAdapter agent => agent.RemainingRequests,
        ChatAdapter chat => chat.RemainingRequests,
        _ => limit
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
