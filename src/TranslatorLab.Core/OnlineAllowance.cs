namespace TranslatorLab.Adapters;

// Only providers reporting a measured quota window can supply a progress bar.
// Currency balances have no known upper bound and use an empty list.
internal sealed record OnlineAllowance(string Text, IReadOnlyList<AllowanceWindow> Windows);
internal sealed record AllowanceWindow(string Label, double RemainingPercent);
