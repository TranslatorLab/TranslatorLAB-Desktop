using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal sealed record OfflineChapterInput(IReadOnlyList<string> Texts, string Terms,
    IReadOnlyList<GameTranslationContext>? Contexts = null, IReadOnlyList<int>? Known = null);

internal sealed record OfflineUiPlan(OfflineChapterInput Input,
    Func<IReadOnlyList<string>, IReadOnlyDictionary<string,string>> Restore);

/// <summary>Dedicated local MT. Uses the same coordinator, cancellation and cache as online MT.</summary>
internal sealed class OfflineTranslationProvider : IStreamingTranslationProvider, ILocalRenPySentenceProvider,
    ITranslationProviderCapacity, ITranslationProviderResultQuality, IAsyncDisposable
{
    private readonly OfflineWorkerClient _worker;
    private readonly bool _gameSession;
    public OfflineTranslationProvider(string? runtimeRoot = null, string? workerScript = null, HyChoice? trial = null,
        bool testing = false, bool standalone = false)
    {
        _gameSession = !testing && !standalone;
        _worker = new(runtimeRoot, workerScript, usage:_gameSession ? "game" : "standalone", trial:trial, testing:testing);
    }

    public string DisplayName => "HY-MT3";
    public string DeviceDescription => _worker.DeviceDescription;
    internal long GenerationVersion => _worker.GenerationVersion;
    internal Task<IReadOnlyList<string>> TranslateChapterAsync(IReadOnlyList<string> texts, string terms,
        AppSettings settings, Action<int> progress, CancellationToken token) =>
        TranslateChapterAsync(texts, terms, settings, progress, token, null);

    internal Task<IReadOnlyList<string>> TranslateChapterAsync(IReadOnlyList<string> texts, string terms,
        AppSettings settings, Action<int> progress, CancellationToken token, IReadOnlyList<int>? known)
    {
        token.ThrowIfCancellationRequested();
        ValidateChapter(texts, terms, known);
        return _worker.TranslateAsync(texts, settings, () => { }, token, chapterProgress:progress,
            chapterTerms:terms, chapterKnown:known);
    }

    internal Task TranslateChaptersAsync(IReadOnlyList<OfflineChapterInput> chapters, AppSettings settings,
        Action<int,IReadOnlyList<string>?,string?> completed, CancellationToken token,
        bool live = false, Action<int,int>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        if (!_gameSession) throw Failure("离线翻译使用类型无效。", "INPUT_INVALID");
        ValidateSettings(settings, checkFiles: false);
        return _worker.TranslateChaptersAsync(chapters, settings, completed, token, live, progress);
    }

    internal Task TranslateRollingAsync(IReadOnlyList<OfflineChapterInput> chapters, AppSettings settings,
        Action<int,IReadOnlyList<string>?,string?> completed, CancellationToken token,
        bool live, Action<int,int>? progress, Func<int,OfflineChapterInput?> refill)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(refill);
        if (!_gameSession) throw Failure("离线翻译使用类型无效。", "INPUT_INVALID");
        ValidateSettings(settings, checkFiles: false);
        return _worker.TranslateChaptersAsync(chapters, settings, completed, token, live, progress, refill);
    }

    internal static bool BadControl(string value) => value.Any(c=>char.IsControl(c) || c is '\u2028' or '\u2029');

    internal static void ValidateChapter(IReadOnlyList<string> texts, string terms, IReadOnlyList<int>? known = null)
    {
        if (texts.Count is 0 or >99_999 || terms.Length>2048 ||
            texts.Sum(t=>(long)(t?.Length ?? 0)+3)+terms.Length>256*1024)
            throw Failure("整章超出本地翻译容量，已保留原文。","CHAPTER_LIMIT");
        if (BadControl(terms) || texts.Any(t=>string.IsNullOrWhiteSpace(t) || BadControl(t)))
            throw Failure("章节原文的控制符未通过检查，未提交。","CHAPTER_MARKERS");
        if (known is null) return;
        int previous = -1;
        foreach (int row in known)
        {
            if (row <= previous || row >= texts.Count || known.Count >= texts.Count)
                throw Failure("章节缓存位置无效，未回填。", "INPUT_INVALID");
            previous = row;
        }
    }

    private const int UiBatchLimit = 30;
    public int MaximumBatchItems => UiBatchLimit;
    public long MaximumBatchUtf8Bytes => 12_000;
    public TranslationResultQuality DefaultResultQuality => TranslationResultQuality.MachineDraft;
    public TimeSpan MinimumRequestInterval(AppSettings settings) => TimeSpan.Zero;

    internal static void ValidateSettings(AppSettings settings, bool checkFiles = true, string? runtimeRoot = null, HyChoice? trial = null, bool testing = false)
    {
        if (settings.PrimaryTranslationEngine != AppSettings.OfflineTranslationEngine
            || !AppSettings.IsHyModel(settings.OfflineTranslationModel))
            throw Failure("本软件仅支持本地 HY-MT3 翻译。请重新保存设置后开始翻译。", "MODEL_INVALID", true);
        if (settings.OfflineTranslationDevice is not ("auto" or "cuda" or "cpu"))
            throw Failure("请选择离线翻译的运算设备。", "DEVICE_INVALID", true);
        var source = HyLanguageCatalog.Normalize(settings.SourceLanguage, allowAuto: true);
        var target = HyLanguageCatalog.Normalize(settings.TargetLanguage);
        if (source is null || !HyLanguageCatalog.SupportsTarget(target))
            throw Failure("请选择支持的原文语言和译文语言。", "LANGUAGE", true);
        if (source == target)
            throw Failure("原文语言和译文语言相同，请选择不同的语言。", "LANGUAGE", true);
        if (!checkFiles) return;
        string root;
        try { root = runtimeRoot ?? PackagePaths.ResolveResourceDirectory("offline/runtime"); }
        catch (Exception e) when (e is IOException) { throw Failure("离线翻译组件缺失，请使用包含模型的完整软件包。", "MISSING_FILES", true); }
        var choice=testing?trial:HyModels.Read(root);
        var model=choice==null ? UpdateProtocol.Safe(root,HyModelDownload.Relative) : HyModels.FileFor(root,choice.Name);
        if (!File.Exists(Path.Combine(root,"python/python.exe")) || !File.Exists(Path.Combine(root,"llama/llama-server.exe"))
            || !File.Exists(model) && (choice!=null || !File.Exists(HyModels.FileFor(root,HyModelDownload.FileName))))
            throw Failure("离线翻译组件缺失，请使用包含模型的完整软件包。", "MISSING_FILES", true);
    }

    public Task<IReadOnlyDictionary<string, string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings, Action<TranslationRequestProgress>? progress, CancellationToken cancellationToken)
        => TranslateStreamingAsync(items, settings, progress, null, cancellationToken);

    private static (OfflineTextPlan Plan, string[] Input, LocationCodes?[] Labels,
        Dictionary<string,OfflineVariableSentence> Sentences) PrepareInput(
        IReadOnlyList<TranslationRequestItem> items, AppSettings settings)
    {
        ValidateSettings(settings, checkFiles: false);
        if (items.Count > UiBatchLimit || items.Sum(i => (long)i.Text.Length) > 32_000)
            throw Failure("本次离线翻译文本超出容量，已保留原文。", "INPUT_LIMIT");
        var prepared = items.Select(item => item.WholeSentence is { } whole
            ? item with { Text = whole.Text, ProtectedPlaceholderPrefix = "",
                GameContext = (item.GameContext ?? new()) with { Utterance = "" } }
            : item).ToArray();
        var plan = OfflineTextPlan.Create(prepared, multilingual: true, useGamePrompt: true,
            sourceLanguage: settings.SourceLanguage, targetLanguage: settings.TargetLanguage);
        var sentences = items.Where(item => item.WholeSentence != null)
            .ToDictionary(item => item.Id, item => item.WholeSentence!, StringComparer.Ordinal);
        var labels=plan.Texts.Select(t=>LocationCodes.Create(t,settings.SourceLanguage)).ToArray();
        var input=plan.Texts.Select((text,i)=>labels[i]?.Masked??text).ToArray();
        return (plan, input, labels, sentences);
    }

    internal static OfflineUiPlan PrepareOfflineUi(IReadOnlyList<TranslationRequestItem> items, AppSettings settings,
        bool isolateRejected = false)
    {
        var (plan, input, labels, sentences) = PrepareInput(items, settings);
        return new(new(input, "", plan.GameContexts), output => RestoreGameBatch(plan, output, labels, sentences, isolateRejected));
    }

    public async Task<IReadOnlyDictionary<string, string>> TranslateStreamingAsync(IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings, Action<TranslationRequestProgress>? progress,
        Action<TranslationProviderItem>? itemCompleted, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (items.Count == 0) return new Dictionary<string, string>();
        void Report(TranslationRequestStage stage, string description, int parsed = 0) => progress?.Invoke(new(
            stage, description, DateTimeOffset.UtcNow, items.Count, ParsedItems: parsed, Provider: DisplayName));
        Report(TranslationRequestStage.PreparingRequest, "正在准备离线翻译");
        void Ready() => Report(TranslationRequestStage.ServerInitialized, _worker.DeviceDescription switch
        {
            "NVIDIA GPU" => "离线模型已加载（NVIDIA GPU）",
            "CPU" => "离线模型已加载（CPU）",
            _ => "离线模型已加载（GPU 不可用，已回退 CPU）",
        });
        if (_gameSession)
        {
            if (items.Count > UiBatchLimit || items.Sum(i => (long)i.Text.Length) > 32_000)
                throw Failure("本次离线翻译文本超出容量，已保留原文。", "INPUT_LIMIT");
            if (items.Select(i => i.Id).Distinct(StringComparer.Ordinal).Count() != items.Count)
                throw Failure("离线翻译请求的文本标识无效。", "INPUT_INVALID");
            var complete = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var batch in CatalogSchedule.Requests(items))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var request = PrepareInput(batch.ToArray(), settings);
                var role = CatalogSchedule.Role(batch.Key);
                var contexts = request.Plan.GameContexts.Select(c => c.Kind == role ? c : c with { Kind = role }).ToArray();
                IReadOnlyList<string> output = request.Input.Length == 0 ? [] :
                    await _worker.TranslateAsync(request.Input, settings, Ready, cancellationToken,
                        gameContexts:contexts).ConfigureAwait(false);
                foreach (var (key, value) in RestoreGameBatch(request.Plan, output, request.Labels, request.Sentences))
                    complete.Add(key, value);
            }
            cancellationToken.ThrowIfCancellationRequested();
            Report(TranslationRequestStage.Completed, "离线翻译完成", complete.Count);
            return complete;
        }
        // Independent creator export, OCR and model checks do not represent
        // a running game. Preserve their original item and repair semantics.
        var (plan, input, labels, sentences) = PrepareInput(items, settings);
        var stream = plan.CreateStream();
        void Publish(IReadOnlyDictionary<string, string> ready)
        {
            foreach (var result in ready)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var value = sentences.TryGetValue(result.Key, out var whole)
                    ? whole.Restore(result.Value) : result.Value;
                if (value != null) itemCompleted?.Invoke(new(result.Key, value, TranslationResultQuality.MachineDraft));
            }
        }
        // Delay only masked items until their final marker counts are known.
        var held=new Dictionary<int,string>();
        void Receive(int index,string text)
        {
            if((uint)index>=(uint)labels.Length)throw Failure("离线模型返回的译文不完整，本批结果未回填。","INVALID_RESPONSE");
            if(labels[index]==null)Publish(stream.Accept(index,text));
            else if(!held.TryAdd(index,text))throw Failure("离线模型返回的译文不完整，本批结果未回填。","INVALID_RESPONSE");
        }
        IReadOnlyList<string> raw = input.Length == 0 ? [] : await _worker.TranslateAsync(input, settings, Ready,
            cancellationToken, Receive, items.All(item => item.RetryWithoutReference) ? null : plan.GameContexts).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if(raw.Count!=labels.Length)throw Failure("离线模型返回的译文不完整，本批结果未回填。","INVALID_RESPONSE");
        var translated=raw.ToArray();
        for(int i=0;i<labels.Length;i++)
        {
            if(labels[i] is not {} label)continue;
            if(held.TryGetValue(i,out var partial) && partial!=raw[i])
                throw Failure("离线模型返回的译文不完整，本批结果未回填。","INVALID_RESPONSE");
            if(label.Restore(raw[i]) is {} complete){translated[i]=complete;continue;}
            // If the model changed a marker, translate just the surrounding
            // prose. The regular placeholder path keeps every label literal.
            cancellationToken.ThrowIfCancellationRequested();
            var retry=OfflineTextPlan.Create([label.Fallback],useGamePrompt:true,
                sourceLanguage:settings.SourceLanguage,targetLanguage:settings.TargetLanguage);
            var parts=await _worker.TranslateAsync(retry.Texts,settings,()=>{},cancellationToken,
                gameContexts:retry.GameContexts).ConfigureAwait(false);
            translated[i]=label.RestoreFallback(retry.Restore(parts)[label.Fallback.Id]);
        }
        cancellationToken.ThrowIfCancellationRequested();
        Publish(stream.Finish(translated));
        var results = new Dictionary<string, string>(plan.Restore(translated), StringComparer.Ordinal);
        if (sentences.Count != 0)
        {
            var fallback = new List<TranslationRequestItem>();
            foreach (var item in items)
            {
                if (item.WholeSentence is not { } whole) continue;
                if (whole.Restore(results[item.Id]) is { } value) results[item.Id] = value;
                else fallback.Add(item with { WholeSentence = null });
            }
            // Never publish a partial marker. Retry only damaged items through
            // the existing literal-preserving plan, at most once per pass.
            if (fallback.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var repaired = await TranslateStreamingAsync(fallback, settings, null, itemCompleted,
                    cancellationToken).ConfigureAwait(false);
                foreach (var item in repaired) results[item.Key] = item.Value;
            }
        }
        Report(TranslationRequestStage.Completed, "离线翻译完成", results.Count);
        return results;
    }

    internal static IReadOnlyDictionary<string,string> RestoreGameBatch(OfflineTextPlan plan,
        IReadOnlyList<string> output, IReadOnlyList<LocationCodes?> labels,
        IReadOnlyDictionary<string,OfflineVariableSentence> sentences, bool isolateRejected = false)
    {
        static TranslationProviderException Invalid() =>
            Failure("离线模型返回的译文不完整，本批结果未回填。","INVALID_RESPONSE");
        if(output.Count!=labels.Count || output.Count!=plan.Texts.Count) throw Invalid();
        var fragments=output.ToArray();
        for(int i=0;i<fragments.Length;i++)
        {
            if (isolateRejected && fragments[i] == "") continue;
            if(string.IsNullOrWhiteSpace(fragments[i]) || fragments[i].AsSpan().IndexOfAny('\r','\n')>=0) throw Invalid();
            if(labels[i] is {} label) fragments[i]=label.Restore(fragments[i]) ?? (isolateRejected ? "" : throw Invalid());
        }
        var result=new Dictionary<string,string>(plan.Restore(fragments, isolateRejected),StringComparer.Ordinal);
        foreach(var (id,whole) in sentences)
        {
            if(result.TryGetValue(id,out var value) && whole.Restore(value) is {} restored) result[id]=restored;
            else if (isolateRejected) result.Remove(id);
            else throw Invalid();
        }
        return result;
    }

    internal static TranslationProviderException Failure(string message, string code, bool configuration = false)
    {
        var kind = code switch
        {
            "TIMEOUT" => TranslationProviderFailureKind.Timeout,
            "PROCESS_FAILED" or "INFERENCE_FAILED" => TranslationProviderFailureKind.ServiceUnavailable,
            _ => TranslationProviderFailureKind.RequestRejected,
        };
        var retryable = !configuration && kind is (TranslationProviderFailureKind.Timeout
            or TranslationProviderFailureKind.ServiceUnavailable);
        return new(message, retryable, "OFFLINE_" + code, isConfigurationError: configuration,
            failureKind: kind, providerIdentity: "HY-MT3");
    }
    public ValueTask DisposeAsync() => _worker.DisposeAsync();
}

/// <summary>Only visible text is inferred; protected tokens and line boundaries are assembled locally.</summary>
internal sealed class OfflineTextPlan
{
    private sealed record Part(string Literal, int Index = -1);
    private readonly Dictionary<string, List<Part>> _parts = new(StringComparer.Ordinal);
    private readonly List<string> _texts = [];
    private string _targetLanguage = "zh-CN";
    private readonly List<GameTranslationContext> _gameContexts = [];
    private readonly List<BrowserTranslationContext> _browserContexts = [];
    public IReadOnlyList<string> Texts => _texts;
    public IReadOnlyList<GameTranslationContext> GameContexts => _gameContexts;
    public IReadOnlyList<BrowserTranslationContext> BrowserContexts => _browserContexts;

    internal static OfflineTextPlan Create(IReadOnlyList<TranslationRequestItem> items, bool multilingual = true,
        bool useGamePrompt = false, string sourceLanguage = "auto", string targetLanguage = "zh-CN",
        BrowserTranslationContext? browserContext = null)
    {
        browserContext?.Validate();
        if (useGamePrompt && browserContext is not null)
            throw OfflineTranslationProvider.Failure("离线翻译上下文类型不能混用。", "INPUT_INVALID");
        var result = new OfflineTextPlan { _targetLanguage = targetLanguage };
        var unique = new Dictionary<(string Text, GameTranslationContext? Context, BrowserTranslationContext? Browser), int>();
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Text) || result._parts.ContainsKey(item.Id))
                throw OfflineTranslationProvider.Failure("离线翻译请求的文本标识无效。", "INPUT_INVALID");
            var parts = new List<Part>();
            var prefix = item.ProtectedPlaceholderPrefix ?? "";
            var tokenPattern = prefix.Length == 0 ? "(?!)" : Regex.Escape(prefix) + "[0-9]+__";
            if (prefix.Length > 0 && Regex.Replace(item.Text, tokenPattern, "").Contains(prefix, StringComparison.Ordinal))
                throw OfflineTranslationProvider.Failure("离线翻译请求包含损坏的占位符。", "PLACEHOLDER_INPUT");
            var placeholders = Regex.Matches(item.Text, tokenPattern).Select(m => m.Value).ToArray();
            if (placeholders.Distinct(StringComparer.Ordinal).Count() != placeholders.Length)
                throw OfflineTranslationProvider.Failure("离线翻译请求包含损坏的占位符。", "PLACEHOLDER_INPUT");
            var spans = Regex.Split(item.Text, "(" + tokenPattern + "|\\r\\n|\\r|\\n)");
            var visibleSpans = spans.Where(span => !string.IsNullOrWhiteSpace(span)
                && !(prefix.Length > 0 && span.StartsWith(prefix, StringComparison.Ordinal))).ToArray();
            // Protected variables/tags and long chunks, like hard line breaks, can split one current sentence.
            // Giving every piece the whole current sentence can make the model repeat it at each boundary.
            // An outer formatting wrapper around one unsplit visible piece still permits an explicit caller reference.
            var splitsCurrentUtterance = item.Text.IndexOfAny(['\r', '\n']) >= 0
                || visibleSpans.Length > 1 || visibleSpans.Any(span => span.Length > 400);
            var context = useGamePrompt ? (item.GameContext ?? new()) with
            {
                Speaker = GameTranslationContext.Visible(item.SpeakerDisplay.Length > 0
                    ? item.SpeakerDisplay : item.GameContext?.Speaker, 64),
                // Catalog/importer kinds have broader names than the model's four
                // display roles. Keep the cache identity, normalize only prompt metadata.
                Kind = item.Kind is "dialogue" or "menu" or "ui" or "name" ? item.Kind : "ui",
                Utterance = splitsCurrentUtterance ? ""
                    : item.GameContext?.Utterance is { Length: > 0 } utterance ? utterance
                    : GameTranslationContext.Visible(string.IsNullOrEmpty(item.ProtectedPlaceholderPrefix) ? item.Text
                        : Regex.Replace(item.Text, Regex.Escape(item.ProtectedPlaceholderPrefix) + "[0-9]+__", " "),
                        GameTranslationContext.UtteranceCharacters),
            } : null;
            if (context is not null && item.Kind == "name")
                context = new GameTranslationContext(Kind: "name");
            result._parts.Add(item.Id, parts);
            foreach (var span in spans)
            {
                if (span.Length == 0) continue;
                if (span is "\r" or "\n" or "\r\n" || prefix.Length > 0 && span.StartsWith(prefix, StringComparison.Ordinal))
                { parts.Add(new(span)); continue; }
                var remaining = span;
                while (remaining.Length > 0)
                {
                    // The browser has its own 4096-token slots and output budget. Longer visible
                    // chunks reduce broken clauses; game and legacy neutral requests keep 400.
                    var count = Math.Min(browserContext is null ? 400 : 800, remaining.Length);
                    if (count < remaining.Length)
                    {
                        var space = remaining.LastIndexOf(' ', count - 1, count);
                        if (space > 100) count = space + 1;
                        if (char.IsHighSurrogate(remaining[count-1])) count--;
                    }
                    var chunk = remaining[..count];
                    remaining = remaining[count..];
                    var text = chunk.Trim();
                    if (!text.Any(char.IsLetter) || NativeTextPolicy.IsAlreadyChinese(text, targetLanguage, sourceLanguage, item.NativeSourceLanguageHint))
                    {
                        parts.Add(new(chunk));
                        continue;
                    }
                    var leading = chunk.Length - chunk.TrimStart().Length;
                    parts.Add(new(chunk[..leading]));
                    var fragmentContext = context is not null && context.Utterance == text
                        ? context with { Utterance = "" } : context;
                    if (fragmentContext is not null && fragmentContext.Kind!="name")
                        fragmentContext=fragmentContext with { Terms=GameGlossary.Hint(sourceLanguage,targetLanguage,text,fragmentContext.Terms) };
                    var identity = (text, fragmentContext, browserContext);
                    // A repeated browser piece can have different immediate neighbours even
                    // inside one original DOM node. Keep those references and positions distinct.
                    if (browserContext is not null || !unique.TryGetValue(identity, out var index))
                    {
                        index = result._texts.Count;
                        if (browserContext is null) unique.Add(identity, index);
                        result._texts.Add(text);
                        if (fragmentContext is not null) result._gameContexts.Add(fragmentContext);
                        if (browserContext is not null) result._browserContexts.Add(browserContext);
                    }
                    parts.Add(new("", index));
                    parts.Add(new(chunk[(leading + text.Length)..]));
                }
            }
            if (browserContext is not null)
            {
                var indices = parts.Where(part => part.Index >= 0).Select(part => part.Index).ToArray();
                if (indices.Length > 1)
                    for (var position = 0; position < indices.Length; position++)
                        result._browserContexts[indices[position]] = browserContext.ForSplitPart(
                            item.Text,
                            position == 0 ? "" : result._texts[indices[position - 1]],
                            position + 1 == indices.Length ? "" : result._texts[indices[position + 1]]);
            }
        }
        if (result._texts.Count > 256)
            throw OfflineTranslationProvider.Failure("本次离线翻译文本超出容量，已保留原文。", "INPUT_LIMIT");
        return result;
    }

    internal IReadOnlyDictionary<string, string> Restore(IReadOnlyList<string> translated, bool isolateRejected = false)
    {
        if (translated.Count != Texts.Count)
            throw OfflineTranslationProvider.Failure("离线模型返回的译文不完整，本批结果未回填。", "INVALID_RESPONSE");
        // The complete numbered response has arrived. A rejected fragment
        // invalidates every item that depends on it, including duplicates.
        HashSet<int>? rejected = null;
        for (var index = 0; index < translated.Count; index++)
        {
            try { ValidatePart(index, translated[index]); }
            catch (TranslationProviderException) when (isolateRejected) { (rejected ??= []).Add(index); }
        }
        return _parts.Where(p => rejected is null || !p.Value.Any(part => rejected.Contains(part.Index)))
            .ToDictionary(p => p.Key, p => string.Concat(p.Value.Select(part => part.Index < 0 ? part.Literal : translated[part.Index].Trim())), StringComparer.Ordinal);
    }

    private void ValidatePart(int index, string text)
    {
        if (index < 0 || index >= Texts.Count || string.IsNullOrWhiteSpace(text) || text.Length > 8000 || text.Contains('\0'))
            throw OfflineTranslationProvider.Failure("离线模型返回的译文不完整，本批结果未回填。", "INVALID_RESPONSE");
        if (!TranslationTargetScript.IsPlausible(text, _targetLanguage,
            index < _gameContexts.Count && _gameContexts[index].Kind == "name"
            || index < _browserContexts.Count && _browserContexts[index].Kind == "name"))
            throw OfflineTranslationProvider.Failure("离线模型返回的文字不符合目标语言，本批结果未回填。", "TARGET_LANGUAGE");
        if (_targetLanguage.Replace('_', '-').StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            && Texts[index].Any(value => value is >= '\u0400' and <= '\u052f')
            && text.Any(value => value is >= '\u0400' and <= '\u052f')
            && !text.Any(value => value is >= '\u3400' and <= '\u9fff'))
            throw OfflineTranslationProvider.Failure("离线模型返回的内容仍为俄文，本批结果未回填，请重试。", "TARGET_LANGUAGE");
    }

    internal ResultStream CreateStream() => new(this);

    /// <summary>Publish a complete original item once, after all of its protected fragments are ready.</summary>
    internal sealed class ResultStream(OfflineTextPlan plan)
    {
        private readonly string?[] _parts = new string?[plan.Texts.Count];
        private readonly HashSet<string> _published = new(StringComparer.Ordinal);
        internal IReadOnlyDictionary<string, string> Accept(int index, string text)
        {
            plan.ValidatePart(index, text);
            if (_parts[index] is not null)
                throw OfflineTranslationProvider.Failure("离线模型返回的译文不完整，本批结果未回填。", "INVALID_RESPONSE");
            _parts[index] = text;
            return Ready();
        }
        internal IReadOnlyDictionary<string, string> Finish(IReadOnlyList<string> translated)
        {
            // Check the terminal response even when all items already streamed.
            plan.Restore(translated);
            for (var index = 0; index < translated.Count; index++)
                if (_parts[index] is { } streamed && streamed != translated[index])
                    throw OfflineTranslationProvider.Failure("离线模型返回的译文不完整，本批结果未回填。", "INVALID_RESPONSE");
            for (var index = 0; index < translated.Count; index++) _parts[index] = translated[index];
            return Ready();
        }
        private IReadOnlyDictionary<string, string> Ready()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in plan._parts)
                if (!_published.Contains(item.Key) && item.Value.All(part => part.Index < 0 || _parts[part.Index] is not null))
                {
                    result.Add(item.Key, string.Concat(item.Value.Select(part => part.Index < 0 ? part.Literal : _parts[part.Index]!.Trim())));
                    _published.Add(item.Key);
                }
            return result;
        }
    }
}

/// <summary>One persistent process per session; cancellation drains the exact response before reuse.</summary>
internal sealed class OfflineWorkerClient(string? runtimeRoot = null, string? workerScript = null, string usage = "game", HyChoice? trial = null, bool testing = false) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions WireOptions = new()
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const int WireLimit = 256 * 1024;
    private static readonly TimeSpan GameRequestTimeout = TimeSpan.FromMinutes(30);
    // The first envelope is sent before the model is loaded. Its wire cap
    // is independent of the number of GPUs that can claim later refills.
    internal const int InitialSlots = 32;
    internal const int MaxRollingSlots = 4096;
    private int _rollingCapacity = InitialSlots;
    private bool _chapterErrorsV2;
    private long _generationVersion;
    internal long GenerationVersion => Interlocked.Read(ref _generationVersion);
    private FrameReader? _frames;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private Process? _process;
    private string _selection = "";
    private int _disposed;
    public string DeviceDescription { get; private set; } = "";

    public Task<IReadOnlyList<string>> TranslateAsync(IReadOnlyList<string> texts, AppSettings settings,
        Action initialized, CancellationToken token, Action<int, string>? itemCompleted = null,
        IReadOnlyList<GameTranslationContext>? gameContexts = null,
        IReadOnlyList<BrowserTranslationContext>? browserContexts = null,
        Action<int>? chapterProgress = null, string chapterTerms = "", IReadOnlyList<int>? chapterKnown = null)
    {
        token.ThrowIfCancellationRequested();
        var id = Guid.NewGuid().ToString("N");
        if (gameContexts is not null && (!AppSettings.IsHyModel(settings.OfflineTranslationModel) || gameContexts.Count != texts.Count))
            throw OfflineTranslationProvider.Failure("离线翻译上下文与文本不匹配。", "INPUT_INVALID");
        if (browserContexts is not null && (usage != "browser" || !AppSettings.IsHyModel(settings.OfflineTranslationModel)
                || browserContexts.Count != texts.Count || gameContexts is not null))
            throw OfflineTranslationProvider.Failure("网页翻译上下文与文本不匹配。", "INPUT_INVALID");
        if (browserContexts is not null) foreach (var context in browserContexts) context.Validate();
        object request = chapterProgress != null ?
            CreateChapterRequest(id, texts, settings, chapterTerms, chapterKnown)
            : usage=="game" ? CreateGameBatchRequest(id, texts, settings, gameContexts)
            : CreateRequest(id, texts, settings, gameContexts, browserContexts);
        var count = texts.Count;
        return SendAsync(settings, initialized, token, id, Encode(request, chapterProgress != null),
            (read, _, reject, caller, renew) => ReadTranslationsAsync(id, count, read, itemCompleted, caller,
                chapterProgress, reject, usage == "game" && chapterProgress != null ? renew : null,
                usage == "game" && chapterProgress != null ? () => Interlocked.Increment(ref _generationVersion) : null));
    }

    internal Task TranslateChaptersAsync(IReadOnlyList<OfflineChapterInput> chapters, AppSettings settings,
        Action<int,IReadOnlyList<string>?,string?> completed, CancellationToken token, bool live, Action<int,int>? progress,
        Func<int,OfflineChapterInput?>? refill = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(completed);
        var id = Guid.NewGuid().ToString("N");
        bool rolling = refill is not null;
        var json = EncodeChapters(id, chapters, settings, live, rolling);
        var counts = chapters.Select(chapter => chapter.Texts.Count).ToArray();
        return SendAsync(settings, () => { }, token, id, json,
            (read, write, reject, caller, _) => ReadChaptersAsync(id, counts, read, completed, caller, live, progress,
                reject, refill, write, _rollingCapacity, reportActivity:rolling,
                generated:rolling ? () => Interlocked.Increment(ref _generationVersion) : null,
                uiSlots:chapters.Select(chapter => chapter.Contexts != null).ToArray()),
            grouped:true, rolling:rolling);
    }

    private delegate Task<T> Receiver<T>(Func<Task<JsonDocument>> read, Func<string,Task> write,
        Action reject, CancellationToken caller, Action<TimeSpan> renewChapter);

    private async Task<T> SendAsync<T>(AppSettings settings, Action initialized, CancellationToken token,
        string id, string json, Receiver<T> receive, bool grouped = false, bool rolling = false)
    {
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        await _gate.WaitAsync(admission.Token).ConfigureAwait(false);
        if (grouped)
        {
            // Group callbacks write to the coordinator's current queue. Join the
            // reader before it can replace that queue or dispose its token.
            try
            {
                return await RunGroupAsync(deadline =>
                    ExecuteAsync(settings, initialized, admission.Token, id, json, receive, deadline, rolling),
                    admission.Token, () => InterruptProcess(Volatile.Read(ref _process)), TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
        var task = ExecuteAsync(settings, initialized, token, id, json, receive);
        try { return await task.WaitAsync(admission.Token).ConfigureAwait(false); }
        finally
        {
            if (task.IsCompleted) _gate.Release();
            else _ = DrainAsync(task);
        }
    }

    internal static async Task<T> RunGroupAsync<T>(Func<CancellationToken, Task<T>> exchange,
        CancellationToken caller, Action interrupt, TimeSpan grace)
    {
        caller.ThrowIfCancellationRequested();
        // A pipe read may not observe cancellation until the writer closes.
        // Scope the watchdog to this gate owner, never the next worker.
        using var deadline = new CancellationTokenSource();
        using var watchdog = deadline.Token.Register(interrupt);
        using var cancellation = caller.Register(() => deadline.CancelAfter(grace));
        try
        {
            caller.ThrowIfCancellationRequested();
            var result = await exchange(deadline.Token).ConfigureAwait(false);
            caller.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception) when (caller.IsCancellationRequested)
        {
            // EOF, a timeout and a late terminal all mean the caller cancelled.
            throw new OperationCanceledException(caller);
        }
    }

    private async Task DrainAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { /* The caller already cancelled; stale results cannot reach its callbacks. */ }
        finally { _gate.Release(); }
    }

    private async Task<T> ExecuteAsync<T>(AppSettings settings, Action initialized, CancellationToken caller,
        string id, string json, Receiver<T> receive, CancellationToken drainDeadline = default, bool rolling = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, drainDeadline);
        var limit = usage=="game" ? GameRequestTimeout : TimeSpan.FromSeconds(120);
        timeout.CancelAfter(limit);
        // A rolling project can take hours. Give each new frame a fresh idle
        // interval, while cancellation always retains its separate short deadline.
        using var idleWatch = rolling
            ? timeout.Token.Register(() => InterruptProcess(Volatile.Read(ref _process))) : default;
        Task<JsonDocument> Read()
        {
            if (rolling) timeout.CancelAfter(limit);
            return ReadAsync(timeout.Token);
        }
        Task Write(string line)
        {
            if (rolling) timeout.CancelAfter(limit);
            return WriteAsync(line, timeout.Token, caller);
        }
        bool rejectedAtEnd=false;
        try
        {
            caller.ThrowIfCancellationRequested();
            await EnsureStartedAsync(settings, timeout.Token).ConfigureAwait(false);
            caller.ThrowIfCancellationRequested();
            initialized();
            // Chapter progress extends this deadline, even during a long
            // detached run. If the last response disappears, reclaim the worker.
            if (rolling) limit = TimeSpan.FromMinutes(4);
            await Write(NegotiateChapterErrors(json)).ConfigureAwait(false);
            Task? cancelWrite = null;
            // A pipe write must never hold up the cancelling thread or prevent
            // the deadline registration on the same token from running.
            var cancellation = caller.Register(() => cancelWrite = Task.Run(() => CancelRequestAsync(id, timeout.Token)));
            try
            {
                return await receive(Read, Write, () => rejectedAtEnd=usage=="game", caller, timeout.CancelAfter)
                    .ConfigureAwait(false);
            }
            finally
            {
                await cancellation.DisposeAsync().ConfigureAwait(false);
                if (cancelWrite is not null) await cancelWrite.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested && !timeout.IsCancellationRequested)
        { throw; }
        catch (OperationCanceledException)
        {
            StopProcess();
            _shutdown.Token.ThrowIfCancellationRequested();
            throw OfflineTranslationProvider.Failure("离线模型处理超时，请检查运算设备或换用较小模型。", "TIMEOUT");
        }
        catch (TranslationProviderException)
        {
            // A matching terminal rejection is already drained. Reuse the loaded
            // model and its current window, but restart on corrupt partials.
            if (!rejectedAtEnd) StopProcess();
            throw;
        }
        catch (Exception e) when (e is IOException or JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StopProcess();
            if (rolling && timeout.IsCancellationRequested)
                throw OfflineTranslationProvider.Failure("离线模型处理超时，请检查运算设备或换用较小模型。", "TIMEOUT");
            throw OfflineTranslationProvider.Failure("离线翻译进程异常退出，请重新检测模型。", "PROCESS_FAILED");
        }
        catch
        {
            // A consumer may throw while the worker still has pending replies.
            StopProcess();
            throw;
        }
    }

    internal static object CreateGameBatchRequest(string id, IReadOnlyList<string> texts, AppSettings settings,
        IReadOnlyList<GameTranslationContext>? contexts)
        => new
        {
            type="translate", id, texts, stream=false,
            source_language=HyLanguageCatalog.Normalize(settings.SourceLanguage,allowAuto:true),
            target_language=HyLanguageCatalog.Normalize(settings.TargetLanguage),
            prompt_profile="game-batch-v1", contexts=GameReferences(texts, contexts)
        };

    private static GameTranslationContext[] GameReferences(IReadOnlyList<string> texts,
        IReadOnlyList<GameTranslationContext>? contexts)
    {
        if (contexts is null || texts.Count!=contexts.Count || texts.Count is <1 or >256 || contexts.Any(c => c is null))
            throw OfflineTranslationProvider.Failure("离线翻译上下文与文本不匹配。","INPUT_INVALID");
        // Bound repeated references on the wire even when one formatted row
        // has many visible fragments. Never shorten a translation target.
        var budget=64_000/contexts.Count;
        return contexts.Select(c => c.Previous.Length+c.Following.Length+c.Related.Length+
            c.Terms.Length+c.Utterance.Length<=budget ? c : c with
        {
            Previous=GameTranslationContext.Visible(c.Previous.Split('\n').Last(),budget/3),
            Following=GameTranslationContext.Visible(c.Following,budget/6),
            Related=GameTranslationContext.Visible(c.Related,budget/6),
            Utterance="", Terms=GameTranslationContext.Visible(c.Terms,budget/3)
        }).ToArray();
    }

    internal static object CreateChapterRequest(string id, IReadOnlyList<string> texts, AppSettings settings,
        string terms, IReadOnlyList<int>? known)
    {
        var source_language = HyLanguageCatalog.Normalize(settings.SourceLanguage, allowAuto:true);
        var target_language = HyLanguageCatalog.Normalize(settings.TargetLanguage);
        const string prompt_profile = "game-chapter-v1";
        return known is { Count: > 0 }
            ? new { type="translate", id, texts, source_language, target_language, prompt_profile, terms, known, report_generation=true, report_chapter_errors=true }
            : new { type="translate", id, texts, source_language, target_language, prompt_profile, terms, report_generation=true, report_chapter_errors=true };
    }

    private static object ChapterPayload(OfflineChapterInput chapter)
    {
        if (chapter.Contexts is not null)
            return new { texts=chapter.Texts, terms=chapter.Terms, contexts=GameReferences(chapter.Texts, chapter.Contexts),
                isolate_ui=true };
        return chapter.Known is { Count: > 0 }
            ? new { texts=chapter.Texts, terms=chapter.Terms, known=chapter.Known }
            : new { texts=chapter.Texts, terms=chapter.Terms };
    }

    internal static int ChapterWireBytes(OfflineChapterInput chapter) =>
        JsonSerializer.SerializeToUtf8Bytes(ChapterPayload(chapter), WireOptions).Length;

    private static object ValidatedPayload(OfflineChapterInput chapter)
    {
        if (chapter?.Texts is null || chapter.Terms is null)
            throw OfflineTranslationProvider.Failure("离线翻译请求的文本标识无效。", "INPUT_INVALID");
        if (chapter.Contexts is null) OfflineTranslationProvider.ValidateChapter(chapter.Texts, chapter.Terms, chapter.Known);
        else if (chapter.Known is not null || chapter.Terms.Length != 0 || chapter.Texts.Any(t => string.IsNullOrWhiteSpace(t)
            || t.Length > 1000 || OfflineTranslationProvider.BadControl(t)))
            throw OfflineTranslationProvider.Failure("离线翻译上下文与文本不匹配。", "INPUT_INVALID");
        return ChapterPayload(chapter);
    }

    internal static string EncodeChapters(string id, IReadOnlyList<OfflineChapterInput> chapters,
        AppSettings settings, bool live, bool rolling = false)
    {
        if (chapters.Count is <1 or >InitialSlots)
            throw OfflineTranslationProvider.Failure("本次离线翻译文本超出容量，已保留原文。", "INPUT_LIMIT");
        return Encode(new
        {
            type="translate", id, prompt_profile=rolling ? "game-rolling-v1" : "game-offline-v1", live,
            source_language=HyLanguageCatalog.Normalize(settings.SourceLanguage,allowAuto:true),
            target_language=HyLanguageCatalog.Normalize(settings.TargetLanguage),
            report_activity=rolling, report_generation=rolling,
            chapters=chapters.Select(ValidatedPayload).ToArray(), report_chapter_errors=true
        }, chapter: true);
    }

    internal static object CreateRequest(string id, IReadOnlyList<string> texts, AppSettings settings,
        IReadOnlyList<GameTranslationContext>? gameContexts, IReadOnlyList<BrowserTranslationContext>? browserContexts = null) => new
    {
        type = "translate", id, texts, stream = true,
        source_language = HyLanguageCatalog.Normalize(settings.SourceLanguage, allowAuto: true),
        target_language = HyLanguageCatalog.Normalize(settings.TargetLanguage),
        prompt_profile = browserContexts is not null ? BrowserTranslationContext.PromptProfile : gameContexts is null ? null : "game-context-v2",
        contexts = (object?)browserContexts ?? gameContexts,
    };

    // A chapter is atomic, but completed siblings may arrive in any order.
    // Cancellation suppresses further callbacks without abandoning unread frames.
    internal static async Task<int> ReadChaptersAsync(string id, IReadOnlyList<int> counts,
        Func<Task<JsonDocument>> read, Action<int,IReadOnlyList<string>?,string?> completed, CancellationToken caller,
        bool live = false, Action<int,int>? progress = null, Action? terminalRejection = null,
        Func<int,OfflineChapterInput?>? refill = null, Func<string,Task>? write = null,
        int capacity = InitialSlots, bool reportActivity = false, Action? generated = null,
        IReadOnlyList<bool>? uiSlots = null)
    {
        static TranslationProviderException Invalid() =>
            OfflineTranslationProvider.Failure("离线模型返回的译文不完整，本批结果未回填。", "INVALID_RESPONSE");
        static int Number(JsonElement root, string key) =>
            root.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var value)
                ? value : throw Invalid();
        static string Error(JsonElement root)
        {
            if (!root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.String)
                throw Invalid();
            var code = error.GetString();
            return ContentRejection(code) || code is "INFERENCE_FAILED" or "LANGUAGE_INVALID" ? code! : throw Invalid();
        }

        if (counts.Count is <1 or >InitialSlots || counts.Any(count => count <= 0)
            || uiSlots is not null && uiSlots.Count != counts.Count
            || capacity is <1 or >MaxRollingSlots || refill is not null && write is null) throw Invalid();
        // Only live wire IDs are addressable. Reusing a coordinator slot never
        // makes a duplicate result from its previous occupant valid again.
        var pending = new Dictionary<int,(int Slot, int Count, int Done, int Generation, bool Ui)>(Math.Max(capacity,counts.Count));
        for (int i = 0; i < counts.Count; i++) pending.Add(i, (i, counts[i], 0, 0, uiSlots?[i] == true));
        int received = 0, next = counts.Count;
        bool closed = refill is null;
        async Task FillAsync(int slot)
        {
            if (closed || caller.IsCancellationRequested) return;
            try
            {
                var chapter = refill!(slot);
                if (caller.IsCancellationRequested) return;
                if (chapter is null)
                {
                    closed = true;
                    await write!(Encode(new { type="finish", id })).ConfigureAwait(false);
                    return;
                }
                if (next == int.MaxValue || pending.Count >= capacity) throw Invalid();
                var line = Encode(new { type="refill", id, index=next, chapter=ValidatedPayload(chapter) }, chapter:true);
                int count = chapter.Texts.Count;
                if (caller.IsCancellationRequested) return;
                await write!(line).ConfigureAwait(false);
                pending.Add(next++, (slot, count, 0, 0, chapter.Contexts != null));
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested)
            {
                // The cancel command has its own writer. Join the reader below.
            }
        }
        for (int slot = counts.Count; slot < capacity && !closed && !caller.IsCancellationRequested; slot++)
            await FillAsync(slot).ConfigureAwait(false);
        while (true)
        {
            using var response = await read().ConfigureAwait(false);
            var root = response.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var returned)
                || returned.ValueKind != JsonValueKind.String || returned.GetString() != id)
                throw Invalid();
            // Count plus the required keys excludes ambiguous/duplicate fields.
            int fields = root.EnumerateObject().Count();
            if (!root.TryGetProperty("type", out var type))
            {
                if (fields != 2 || received != 0 || pending.Values.Any(job => job.Done != 0 || job.Generation != 0)) throw Invalid();
                var code = Error(root);
                caller.ThrowIfCancellationRequested();
                if (ContentRejection(code)) terminalRejection?.Invoke();
                throw WorkerFailure(code, chapter: true);
            }
            if (type.ValueKind != JsonValueKind.String) throw Invalid();
            var kind = type.GetString();
            if (kind == "complete")
            {
                if (fields != 3 || !root.TryGetProperty("cancelled", out var cancelled)
                    || cancelled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    || (cancelled.GetBoolean() ? !caller.IsCancellationRequested : !closed || pending.Count != 0))
                    throw Invalid();
                caller.ThrowIfCancellationRequested();
                return received;
            }
            int index = Number(root, "index");
            if (fields != 4 || !pending.TryGetValue(index, out var job)) throw Invalid();
            if (kind == "generation")
            {
                // A whole-chapter retry can be producing real output below
                // its previous row high-water mark. Do not advance the HUD.
                int seq = Number(root, "seq");
                if (!reportActivity || refill is null || generated is null || seq <= 0 || seq != job.Generation + 1)
                    throw Invalid();
                pending[index] = (job.Slot, job.Count, job.Done, seq, job.Ui);
                if (!caller.IsCancellationRequested) generated();
                continue;
            }
            if (kind == "progress")
            {
                int done = Number(root, "done");
                if ((!live && !reportActivity) || done <= job.Done || done >= job.Count) throw Invalid();
                pending[index] = (job.Slot, job.Count, done, job.Generation, job.Ui);
                if (!caller.IsCancellationRequested)
                {
                    try { progress?.Invoke(job.Slot, done); }
                    catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
                }
                continue;
            }
            if (kind != "chapter") throw Invalid();
            string[]? texts = null;
            string? error = null;
            if (root.TryGetProperty("texts", out var values))
            {
                if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != job.Count)
                    throw Invalid();
                texts = new string[job.Count];
                int line = 0;
                foreach (var value in values.EnumerateArray())
                {
                    // Only explicitly opted-in UI jobs may reject one aligned
                    // fragment. No literal empty string is legal on the wire.
                    if (job.Ui && value.ValueKind == JsonValueKind.Null) { texts[line++] = ""; continue; }
                    var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    if (string.IsNullOrWhiteSpace(text) || OfflineTranslationProvider.BadControl(text)) throw Invalid();
                    texts[line++] = text;
                }
                if (job.Ui && texts.All(text => text.Length == 0)) throw Invalid();
            }
            else error = Error(root);
            pending.Remove(index);
            received++;
            if (!caller.IsCancellationRequested)
            {
                try { completed(job.Slot, texts, error); }
                catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
                // Let the initial envelope drain naturally on smaller devices.
                if (!closed && pending.Count < capacity) await FillAsync(job.Slot).ConfigureAwait(false);
            }
        }
    }

    private static bool ContentRejection(string? code) => code is "CHAPTER_LIMIT" or "CHAPTER_ALIGNMENT"
        or "CHAPTER_MARKERS" or "CHAPTER_OUTPUT_REJECTED" or "INPUT_LIMIT" or "OUTPUT_LIMIT" or "INVALID_OUTPUT" or "TARGET_LANGUAGE"
        || OfflineChapterFailure.WorkerReason(code) != null;

    private static TranslationProviderException WorkerFailure(string? code, bool chapter) => code switch
    {
        string detail when OfflineChapterFailure.WorkerReason(detail) is string reason =>
            OfflineTranslationProvider.Failure(reason + "整章未写入。",detail),
        "CHAPTER_LIMIT" => OfflineTranslationProvider.Failure("整章超出模型上下文上限，保留原文。","CHAPTER_LIMIT"),
        "CHAPTER_ALIGNMENT" => OfflineTranslationProvider.Failure("整章编号缺失或错位，未回填。","CHAPTER_ALIGNMENT"),
        "CHAPTER_MARKERS" => OfflineTranslationProvider.Failure("章节原文的控制符未通过检查，未提交。","CHAPTER_MARKERS"),
        "CHAPTER_OUTPUT_REJECTED" => OfflineTranslationProvider.Failure("整章重试后译文或控制符仍未通过检查，保留原文。","CHAPTER_OUTPUT_REJECTED"),
        "LANGUAGE_INVALID" => OfflineTranslationProvider.Failure("请选择支持的原文语言和译文语言。", "LANGUAGE", true),
        "INPUT_LIMIT" when chapter => OfflineTranslationProvider.Failure("整章超出本地翻译容量，已保留原文。","CHAPTER_LIMIT"),
        "INPUT_LIMIT" => OfflineTranslationProvider.Failure("本次离线翻译文本超出容量，已保留原文。", "INPUT_LIMIT"),
        "OUTPUT_LIMIT" => OfflineTranslationProvider.Failure("离线模型生成达到长度上限，本批结果未回填。", "OUTPUT_LIMIT"),
        "INVALID_OUTPUT" => OfflineTranslationProvider.Failure("离线模型返回的内容无效，本批结果未回填。", "INVALID_RESPONSE"),
        "TARGET_LANGUAGE" => OfflineTranslationProvider.Failure("离线模型返回的文字不符合目标语言，本批结果未回填。", "TARGET_LANGUAGE"),
        _ => OfflineTranslationProvider.Failure("离线模型推理失败，本批结果未回填。", "INFERENCE_FAILED"),
    };

    internal static async Task<IReadOnlyList<string>> ReadTranslationsAsync(string id, int count,
        Func<Task<JsonDocument>> read, Action<int, string>? itemCompleted, CancellationToken caller,
        Action<int>? chapterProgress = null, Action? terminalRejection = null, Action<TimeSpan>? renewChapter = null,
        Action? generated = null)
    {
        var received = new Dictionary<int, string>();
        var highWater = 0;
        int generation = 0;
        while (true)
        {
            using var response = await read().ConfigureAwait(false);
            var root = response.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var returned)
                || returned.ValueKind != JsonValueKind.String || returned.GetString() != id)
                throw OfflineTranslationProvider.Failure("离线模型返回的请求标识无效，本批结果未回填。", "INVALID_RESPONSE");
            // A retry can decode for longer than the inactivity interval
            // without overtaking its first pass. A generation frame does not
            // announce a new row, change the HUD or commit any translation.
            if (root.TryGetProperty("type", out var kind) && kind.ValueKind != JsonValueKind.String)
                throw OfflineTranslationProvider.Failure("离线模型响应类型无效。", "INVALID_RESPONSE");
            var frame = kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
            if (frame == "generation")
            {
                if (generated == null || renewChapter == null || chapterProgress == null || received.Count != 0
                    || count <= 0 || root.EnumerateObject().Count() != 3
                    || !root.TryGetProperty("seq", out var seq) || seq.ValueKind != JsonValueKind.Number
                    || !seq.TryGetInt32(out var next) || next <= 0 || next != generation + 1)
                    throw OfflineTranslationProvider.Failure("章节生成进度无效。", "INVALID_RESPONSE");
                generation = next;
                if (!caller.IsCancellationRequested)
                {
                    renewChapter(GameRequestTimeout);
                    generated();
                }
                continue;
            }
            if (frame == "progress" && chapterProgress != null)
            {
                if (!root.TryGetProperty("done",out var done) || done.ValueKind != JsonValueKind.Number
                    || !done.TryGetInt32(out var n) || n<0 || n>count)
                    throw OfflineTranslationProvider.Failure("章节进度无效。","INVALID_RESPONSE");
                if (!caller.IsCancellationRequested)
                {
                    // Row progress alone earns more time only at a new watermark.
                    if (renewChapter != null && n > highWater && received.Count == 0
                        && root.EnumerateObject().Count() == 3)
                    {
                        highWater = n;
                        if (n < count) renewChapter(GameRequestTimeout);
                    }
                    chapterProgress(n);
                }
                continue;
            }
            if (frame == "item")
            {
                if (!root.TryGetProperty("index", out var indexValue) || !indexValue.TryGetInt32(out var index)
                    || index < 0 || index >= count || !root.TryGetProperty("text", out var textValue)
                    || textValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(textValue.GetString())
                    || !received.TryAdd(index, textValue.GetString()!))
                    throw OfflineTranslationProvider.Failure("离线模型返回的译文不完整，本批结果未回填。", "INVALID_RESPONSE");
                // Cancellation releases the caller immediately, but the process
                // gate stays held until the exact terminal response is drained.
                if (!caller.IsCancellationRequested)
                {
                    try { itemCompleted?.Invoke(index, received[index]); }
                    catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
                }
                continue;
            }
            caller.ThrowIfCancellationRequested();
            if (root.TryGetProperty("error", out var error))
            {
                var code=error.GetString();
                if (received.Count==0 && !root.TryGetProperty("type",out _) && !root.TryGetProperty("texts",out _)
                    && ContentRejection(code))
                    terminalRejection?.Invoke();
                throw WorkerFailure(code, chapterProgress != null);
            }
            if (!root.TryGetProperty("texts", out var values) || values.ValueKind != JsonValueKind.Array)
                throw OfflineTranslationProvider.Failure("离线模型返回的译文不完整，本批结果未回填。", "INVALID_RESPONSE");
            var result = values.EnumerateArray().Select(v => v.GetString() ?? "").ToArray();
            if (result.Length != count || received.Any(part => result[part.Key] != part.Value))
                throw OfflineTranslationProvider.Failure("离线模型返回的译文不完整，本批结果未回填。", "INVALID_RESPONSE");
            return result;
        }
    }

    private async Task EnsureStartedAsync(AppSettings settings, CancellationToken token)
    {
        if (usage is not ("game" or "browser" or "standalone"))
            throw OfflineTranslationProvider.Failure("离线翻译使用类型无效。", "INPUT_INVALID");
        var root = runtimeRoot ?? PackagePaths.ResolveResourceDirectory("offline/runtime");
        var choice=testing?trial:HyModels.Read(root);
        var selection = (choice?.Hash ?? HyModelDownload.Sha) + ":" + settings.OfflineTranslationDevice + ":" + usage;
        if (_process is { HasExited: false } && _selection == selection) return;
        StopProcess();
        OfflineTranslationProvider.ValidateSettings(settings, runtimeRoot:root,trial:choice,testing:true);
        if(choice!=null) await HyModels.VerifyAsync(root,choice,token).ConfigureAwait(false);
        else
        {
            var verified=await HyModelDownload.VerifiedPathAsync(root,token).ConfigureAwait(false);
            if(verified==null) throw OfflineTranslationProvider.Failure("HY 模型校验失败，请重新下载。","MODEL_INVALID",true);
            if(verified!=UpdateProtocol.Safe(root,HyModelDownload.Relative))
                choice=new(HyModelDownload.FileName,HyModelDownload.Sha);
        }
        var script = workerScript ?? PackagePaths.ResolveResourceFile("offline/worker.py");
        var info = new ProcessStartInfo(Path.Combine(root, "python", "python.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in new[] { "-I", "-u", script, "--root", root, "--model", AppSettings.HyTranslationModel,
            "--device", settings.OfflineTranslationDevice, "--parent-pid", Environment.ProcessId.ToString() }) info.ArgumentList.Add(arg);
        if(choice!=null){info.ArgumentList.Add("--weights"); info.ArgumentList.Add(choice.Name);}
        info.ArgumentList.Add("--usage");
        info.ArgumentList.Add(usage);
        token.ThrowIfCancellationRequested();
        _process = Process.Start(info) ?? throw new IOException("Offline worker did not start.");
        // Drain diagnostics to avoid blocking the child; they may include local file paths.
        _process.ErrorDataReceived += (_, _) => { };
        _process.BeginErrorReadLine();
        _frames = new FrameReader(_process.StandardOutput);
        using var ready = await ReadAsync(token).ConfigureAwait(false);
        var r = ready.RootElement;
        if (!r.TryGetProperty("type", out var type) || type.GetString() != "ready"
            || !r.TryGetProperty("protocol", out var version) || version.GetInt32() != 1)
        {
            StopProcess();
            throw OfflineTranslationProvider.Failure("离线模型加载失败，请检测模型或选择 CPU 模式。", "LOAD_FAILED", true);
        }
        SetWorkerCapabilities(r);
        var cuda = r.GetProperty("device").GetString() == "cuda";
        DeviceDescription = cuda ? "NVIDIA GPU" : "CPU";
        if (cuda && r.TryGetProperty("gpu_count", out var devices) && devices.ValueKind == JsonValueKind.Number
            && devices.TryGetInt32(out var n) && n > 1)
            DeviceDescription += $" × {n}";
        if (r.TryGetProperty("fallback", out var fallback) && fallback.GetString() == "GPU_UNAVAILABLE")
            DeviceDescription += " · GPU 不可用，已回退 CPU";
        _selection = selection;
    }

    internal void SetWorkerCapabilities(JsonElement ready = default)
    {
        bool game = usage == "game" && ready.ValueKind == JsonValueKind.Object;
        _rollingCapacity = game ? RollingCapacity(ready) : InitialSlots;
        _chapterErrorsV2 = game && ready.TryGetProperty("chapter_errors", out var version)
            && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int n) && n == 2;
    }

    // Requests must pass the wire size check before loading a model. Only after
    // acquiring the gate and reading this worker's ready frame can we upgrade
    // the final property. Both values occupy four bytes. Keep this field last
    // in both chapter envelopes so no user text is searched or rewritten.
    internal string NegotiateChapterErrors(string json)
    {
        const string legacy = ",\"report_chapter_errors\":true}";
        const string detailed = ",\"report_chapter_errors\":\"v2\"}";
        return _chapterErrorsV2 && json.EndsWith(legacy, StringComparison.Ordinal)
            ? string.Concat(json.AsSpan(0, json.Length - legacy.Length), detailed)
            : json;
    }

    internal static int RollingCapacity(JsonElement ready)
    {
        if (!ready.TryGetProperty("chapter_slots", out var slots)) return InitialSlots;
        if (slots.ValueKind == JsonValueKind.Number && slots.TryGetInt32(out int capacity)
            && capacity is >=1 and <=MaxRollingSlots) return capacity;
        throw OfflineTranslationProvider.Failure("本地翻译并发容量无效。", "INVALID_RESPONSE");
    }

    // Read in blocks. Large replies from multiple GPUs can arrive together.
    // Preserve any following frames and bound the current frame even without LF.
    internal sealed class FrameReader(TextReader reader)
    {
        private readonly char[] _buffer = new char[8192];
        private int _start, _end;

        internal async Task<JsonDocument> NextAsync(CancellationToken token)
        {
            StringBuilder? partial = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_start == _end)
                {
                    _end = await reader.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false);
                    _start = 0;
                    if (_end == 0) throw new IOException("Worker exited.");
                }
                int lf = Array.IndexOf(_buffer, '\n', _start, _end - _start);
                int length = (lf < 0 ? _end : lf) - _start;
                if ((partial?.Length ?? 0) + length > WireLimit)
                    throw new IOException("Worker response exceeds limit.");
                int start = _start;
                _start = lf < 0 ? _end : lf + 1;
                if (lf >= 0 && partial == null)
                    return JsonDocument.Parse(_buffer.AsMemory(start, length));
                (partial ??= new StringBuilder()).Append(_buffer, start, length);
                if (lf >= 0) return JsonDocument.Parse(partial.ToString());
            }
        }
    }

    private Task<JsonDocument> ReadAsync(CancellationToken token) =>
        (_frames ?? throw new IOException("Worker is not running.")).NextAsync(token);

    private static string Encode(object message, bool chapter = false)
    {
        var json = JsonSerializer.Serialize(message, WireOptions);
        // The worker bounds a physical UTF-8 line, including the terminating newline.
        if (Encoding.UTF8.GetByteCount(json) + Environment.NewLine.Length > WireLimit)
            throw chapter ? OfflineTranslationProvider.Failure("整章超出本地翻译容量，已保留原文。","CHAPTER_LIMIT")
                : OfflineTranslationProvider.Failure("本次离线翻译文本超出容量，已保留原文。", "INPUT_LIMIT");
        return json;
    }

    private async Task WriteAsync(string json, CancellationToken token, CancellationToken caller = default)
    {
        await _writes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var writer = _process?.StandardInput ?? throw new IOException("Worker is not running.");
            // Skip an unsent request, but never splice a cancel into a partially
            // written JSON line. The drain deadline covers stalled writes too.
            caller.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(json.AsMemory(), token).ConfigureAwait(false);
            await writer.FlushAsync(token).ConfigureAwait(false);
        }
        finally { _writes.Release(); }
    }
    private async Task CancelRequestAsync(string id, CancellationToken token)
    {
        try { await WriteAsync(Encode(new { type = "cancel", id }), token).ConfigureAwait(false); }
        catch { /* A worker can exit at the same time as the caller cancels. */ }
    }
    private static void InterruptProcess(Process? process)
    {
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
    private void StopProcess()
    {
        var process = _process;
        _process = null;
        _frames = null;
        SetWorkerCapabilities();
        _selection = "";
        InterruptProcess(process);
        process?.Dispose();
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        await _gate.WaitAsync().ConfigureAwait(false);
        try { StopProcess(); }
        finally { _gate.Release(); }
    }
}
