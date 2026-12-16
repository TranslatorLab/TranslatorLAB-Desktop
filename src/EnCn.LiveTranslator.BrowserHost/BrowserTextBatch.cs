using EnCn.LiveTranslator.App;

namespace EnCn.LiveTranslator.BrowserHost;

internal sealed record BrowserTextFailure(string Id, string Code, string Message);
internal sealed record BrowserBatchResult(IReadOnlyDictionary<string, string> Items,
    IReadOnlyList<BrowserTextFailure> Failures);

/// <summary>Validate each DOM fragment independently while draining one worker response.</summary>
internal sealed class BrowserTextBatch
{
    private sealed class Item(BrowserText source, OfflineTextPlan plan)
    {
        internal readonly BrowserText Source = source;
        internal readonly OfflineTextPlan Plan = plan;
        internal readonly OfflineTextPlan.ResultStream Stream = plan.CreateStream();
        internal readonly string[] Values = new string[plan.Texts.Count];
        internal bool Failed;
    }
    private readonly List<Item> _items = [];
    private readonly List<(Item Item, int Index)> _indices = [];
    private readonly List<string> _texts = [];
    private readonly List<BrowserTranslationContext> _contexts = [];
    private readonly Dictionary<string, string> _results = new(StringComparer.Ordinal);
    private readonly List<BrowserTextFailure> _failures = [];
    private readonly Action<BrowserText> _completed;
    internal IReadOnlyList<string> Texts => _texts;
    internal IReadOnlyList<BrowserTranslationContext> Contexts => _contexts;

    internal BrowserTextBatch(IReadOnlyList<BrowserText> items, BrowserOptions options, Action<BrowserText> completed)
    {
        options.Validate();
        _completed = completed;
        var contextual = items.Any(item => item.Context is not null);
        foreach (var source in items)
        {
                source.Context?.Validate();
                var context = contextual ? source.Context ?? BrowserTranslationContext.SourceOnly(source.Text) : null;
                var plan = OfflineTextPlan.Create([new(source.Id, "browser", source.Text)], multilingual: true,
                    useGamePrompt: false, sourceLanguage: HyLanguageCatalog.Normalize(options.SourceLanguage, allowAuto: true)!,
                    targetLanguage: HyLanguageCatalog.Normalize(options.TargetLanguage)!, browserContext: context);
                var item = new Item(source, plan);
                _items.Add(item);
                for (var i = 0; i < plan.Texts.Count; i++)
                {
                    _texts.Add(plan.Texts[i]); _indices.Add((item, i));
                    if (contextual) _contexts.Add(plan.BrowserContexts[i]);
                }
                if (plan.Texts.Count == 0) Publish(plan.Restore([]));
        }
    }
    private void Publish(IReadOnlyDictionary<string, string> values)
    {
        foreach (var pair in values)
            if (_results.TryAdd(pair.Key, pair.Value)) _completed(new(pair.Key, pair.Value));
    }
    internal void Accept(int index, string text)
    {
        var (item, part) = _indices[index];
        item.Values[part] = text;
        if (item.Failed) return;
        try { Publish(item.Stream.Accept(part, text)); }
        catch (TranslationProviderException ex) when (ex.ErrorCode is "OFFLINE_TARGET_LANGUAGE" or "OFFLINE_INVALID_RESPONSE")
        { Fail(item, ex.ErrorCode); }
    }
    private void Fail(Item item, string code)
    {
        if (item.Failed || _results.ContainsKey(item.Source.Id)) return;
        item.Failed = true;
        _failures.Add(new(item.Source.Id, code, "该片段未得到完整有效的译文，已保留原文；其余内容继续翻译。"));
    }
    internal BrowserBatchResult Finish(IReadOnlyList<string> values)
    {
        if (values.Count != _indices.Count) throw new InvalidDataException("本地模型返回的片段数量不一致。");
        for (var i = 0; i < values.Count; i++)
        {
            var (item, part) = _indices[i];
            item.Values[part] = values[i];
        }
        foreach (var item in _items.Where(i => !i.Failed))
        {
            try { Publish(item.Stream.Finish(item.Values)); }
            catch (TranslationProviderException ex) when (ex.ErrorCode is "OFFLINE_TARGET_LANGUAGE" or "OFFLINE_INVALID_RESPONSE")
            { Fail(item, ex.ErrorCode); }
        }
        return new(_results, _failures);
    }
    internal BrowserBatchResult OutputLimited()
    {
        foreach (var item in _items) Fail(item, "OFFLINE_OUTPUT_LIMIT");
        return new(_results, _failures);
    }
}
