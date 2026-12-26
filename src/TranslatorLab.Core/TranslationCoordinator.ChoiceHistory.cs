namespace TranslatorLab.App;

internal sealed partial class TranslationCoordinator
{
    // Resolve references from the full localized script, before the pending
    // list drops cached, duplicate or out-of-order lines. Do not place any
    // reference in the numbered translation targets or in the bridge key.
    private readonly Dictionary<(string Source,int Chapter,int Menu),string> _choiceHistory = new();

    private void IndexChoiceHistory(CancellationToken token)
    {
        _choiceHistory.Clear();
        foreach (var chapter in _chapters)
        {
            token.ThrowIfCancellationRequested();
            if (!chapter.Any(row=>row.ChoiceMenu>0)) continue;
            // StoryChapterIndex has already sorted by numeric source position
            // and original sequence, including translated multi-line blocks.
            var recent = new Queue<CatalogEntry>(4);
            int previousMenu=0, flow=0;
            foreach (var row in chapter)
            {
                token.ThrowIfCancellationRequested();
                if (flow!=row.ChoiceFlow)
                {
                    recent.Clear();
                    flow=row.ChoiceFlow;
                }
                if (row.Kind=="menu")
                {
                    if (row.ChoiceMenu>0 && previousMenu!=row.ChoiceMenu && recent.Count>0)
                    {
                        var lines=GameTranslationContext.PreviousLines(recent.Select(e=>e.Text));
                        if (lines.Length>0)
                            _choiceHistory.TryAdd((row.Source,row.StoryChapter,row.ChoiceMenu),lines);
                    }
                    previousMenu=row.ChoiceMenu;
                    recent.Clear();
                    continue;
                }
                if (row.Kind!="dialogue" || !row.Text.Any(char.IsLetterOrDigit)) continue;
                if (recent.Count==4) recent.Dequeue();
                recent.Enqueue(row);
            }
        }
    }

    internal string ChoiceHistory(CatalogEntry row) => row.Kind=="menu" && row.ChoiceMenu>0
        ? _choiceHistory.GetValueOrDefault((row.Source,row.StoryChapter,row.ChoiceMenu),"") : "";

    internal bool NeedsChoiceReview(CatalogEntry row,string layer)
    {
        if (!CanGroupLocalWork || !_settings.SequentialTranslation || row.Kind!="menu"
            || ConfiguredResultQuality!=TranslationResultQuality.MachineDraft) return false;
        var previous=ChoiceHistory(row);
        return previous.Length!=0 && _cache.NeedsChoiceReview(_settings.SourceLanguage,
            _settings.TargetLanguage,layer,row.Text,previous);
    }
}
