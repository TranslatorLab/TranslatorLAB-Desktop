using System.Text.RegularExpressions;
using static TranslatorLab.App.CreatorRenPy;

namespace TranslatorLab.App;

internal static partial class RenPySourceReader
{
    // A pure [dayname] has no visible source words. Only project the fixed
    // calendar when the script proves both its values and the lookup. Never
    // inspect the store, execute Python, or enumerate arbitrary variables.
    private static readonly string[] Weekdays =
        ["Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday"];
    private static readonly Regex WeekdayAssignment = Pattern(
        @"(?:(?:define|default|\$) +)?(?:store\.)?(?<array>daynames|dayname) *= *(?<rhs>[^=].*)");
    private static readonly Regex WeekdayList = Pattern(@"\[ *""""(?: *, *""""){6} *,? *\]");
    private static readonly Regex WeekdayIndex = Pattern(
        @"(?:store\.)?daynames *\[ *\( *(?:store\.)?day *- *1 *\) *% *7 *\]");
    private static readonly Regex WeekdayText = Pattern(@"text +"""" *:?");

    private static void TrackWeekdayAssignment(LogicalLine line,CharacterDefinitions scope,bool python,bool topLevel)
    {
        if (line.Code.Length > 1024 || WeekdayAssignment.Match(line.Code) is not {Success:true} match) return;
        bool array = match.Groups["array"].Value == "daynames";
        var rhs = match.Groups["rhs"].Value;
        if (array && topLevel && WeekdayList.IsMatch(rhs) && line.Strings.Count == 7 &&
            line.Strings.All(x => !x.Raw && !x.Triple && x.Quote != '\x60') &&
            line.Strings.Select(x=>x.Body).SequenceEqual(Weekdays))
            scope.HasWeekdays = true;
        else if (!array && WeekdayIndex.IsMatch(rhs) && (!python || topLevel ||
                 line.Code.StartsWith("store.dayname",StringComparison.Ordinal)))
            scope.HasWeekdayIndex = true;
        else if (array || !topLevel || rhs != "\"\"" || line.Strings is not [var literal] ||
                 !Weekdays.Contains(literal.Body))
            scope.ConflictingWeekday = true;
    }

    private static void TrackWeekdayDisplay(LogicalLine line,CharacterDefinitions scope,string file,int offset)
    {
        if (line.Strings is not [var value] || value.Raw || value.Triple || value.Quote == '\x60' ||
            value.Body.Length > 512 || !value.Body.Contains("[dayname]",StringComparison.Ordinal) ||
            !WeekdayText.IsMatch(line.Code) || PlainDisplay(value.Body,preserveVariables:true) != "[dayname]") return;
        if (scope.WeekdayDisplays.Count < 256)
            scope.WeekdayDisplays.Add((value.Body,file,offset+value.Number));
    }

    internal sealed partial class CharacterDefinitions
    {
        internal bool HasWeekdays,HasWeekdayIndex,ConflictingWeekday;
        internal readonly List<(string Template,string File,int Line)> WeekdayDisplays = [];

        private void ResolveWeekdayDisplays(Action<string,string,int> emit,CancellationToken token)
        {
            if (!HasWeekdays || !HasWeekdayIndex || ConflictingWeekday) return;
            foreach (var (template,file,line) in WeekdayDisplays)
            {
                token.ThrowIfCancellationRequested();
                foreach (var day in Weekdays)
                    emit(template.Replace("[dayname]",day,StringComparison.Ordinal),file,line);
            }
        }
    }
}
