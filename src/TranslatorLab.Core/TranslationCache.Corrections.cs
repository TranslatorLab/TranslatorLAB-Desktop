using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TranslatorLab.App;

internal enum TranslationCorrectionError { InvalidText, Controls, Stale, Busy, ReadOnly, Storage }

internal sealed class TranslationCorrectionException(TranslationCorrectionError error) : InvalidOperationException(error switch
{
    TranslationCorrectionError.InvalidText => "请输入有效译文，不能留空或含有无效字符。",
    TranslationCorrectionError.Controls => "请按原文保留变量、格式标记和控制符，数量和顺序须一致。",
    TranslationCorrectionError.Stale => "这条译文已发生变化，请重新打开核对后再保存。",
    TranslationCorrectionError.Busy => "该项目正由另一会话写入，请在当前会话校对或稍后重试。",
    TranslationCorrectionError.ReadOnly => "该条目不属于可编辑的项目译库。",
    _ => "无法保存校对。请检查项目目录和写入权限。"
})
{
    internal TranslationCorrectionError Error { get; } = error;
}

internal sealed partial class TranslationCache
{
    private Action<CacheTranslationPublication>? CorrectionObservers() => TranslationPublished;

    internal bool IsSharedCorrectionLabel(string source,string target,string context,string text)
    {
        lock (_gate) return TryGetSharedUi(source,target,"ui",context,text,out _);
    }

    // The live runtime holds a file lease and owns all pending cache changes.
    // A detached history view keeps only the validated path and syntax flags.
    internal sealed partial class CorrectionSession
    {
        private readonly object _handoff = new();
        private readonly string _file;
        private readonly bool _renPy,_rpg,_library;
        private WeakReference<TranslationCache>? _active;
        private WeakReference<FileStream>? _writer;
        internal bool Supported { get; }

        internal CorrectionSession(TranslationCache cache)
        {
            _file=System.IO.Path.GetFullPath(cache.Path);
            _renPy=cache.UsesRenPySyntax;
            _rpg=cache.UsesRpgMakerTextSyntax;
            _library=cache._memory!=null;
            // Legacy authoring projects require a separate native-file transaction.
            Supported=cache.NativeStore==null;
            _active=new(cache);
        }

        internal void Attach(FileStream writer)
        {
            if (Volatile.Read(ref _writer)==null)
                Interlocked.CompareExchange(ref _writer,new WeakReference<FileStream>(writer),null);
        }

        internal void Close()
        {
            lock (_handoff) _active=null;
        }

        private static TranslationCorrectionException Reject(TranslationCorrectionError error) => new(error);

        private void Validate(string text,string value,string key)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length>32768 || string.IsNullOrWhiteSpace(value) ||
                value.Length>32768 || value.Any(c=>char.IsControl(c) && c is not ('\n' or '\t') ||
                    c is '\u2028' or '\u2029' or '\ufeff' or '\ufffd') ||
                HasWrongLanguage(key,value,TranslationResultQuality.Curated))
                throw Reject(TranslationCorrectionError.InvalidText);
            try { _ = new UTF8Encoding(false,true).GetByteCount(value); }
            catch (EncoderFallbackException) { throw Reject(TranslationCorrectionError.InvalidText); }
            var before=RenPyTextProtector.Protect(text,_rpg,_renPy);
            var after=RenPyTextProtector.Protect(value,_rpg,_renPy);
            // Long angle dialogue can legitimately become a short sentence
            // whose translated body no longer matches the English input rule.
            bool controlsMatch = before.RpgNarration && text.StartsWith('<')
                ? RpgMakerTextSyntax.MatchesAngle(text, value)
                : before.RpgNarration && RpgMakerTextSyntax.TryPausedAside(text, out var start, out var end)
                    ? RpgMakerTextSyntax.MatchesPausedAside(text, value, start, end)
                    : before.Tokens.Values.SequenceEqual(after.Tokens.Values);
            if (!controlsMatch ||
                _renPy && (!RenPyTextProtector.HasSameRenPyControls(text,value) ||
                    after.Text.AsSpan().IndexOfAny('[','{')>=0) ||
                value.Contains(before.PlaceholderPrefix,StringComparison.Ordinal) &&
                    !text.Contains(before.PlaceholderPrefix,StringComparison.Ordinal) ||
                RenPyTextProtector.Restore(after.Text,after)!=value)
                throw Reject(TranslationCorrectionError.Controls);
        }

        internal void Save(string source,string target,string kind,string context,string text,string prior,
            TranslationResultQuality? quality,string translation,Action<string> updateHistory,CancellationToken token,
            Action<IReadOnlyDictionary<string,string>>? updateRelated=null)
        {
            if (!Supported || string.IsNullOrEmpty(kind) || kind is NativeUiCacheKind or CommonGameUiTranslations.CacheKind ||
                new[]{source,target,kind,context,text}.Any(x=>x.Contains('\u001e')))
                throw Reject(TranslationCorrectionError.ReadOnly);
            var key=Key(source,target,kind,context,text);
            var value=(translation??"").Replace("\r\n","\n").Replace('\r','\n');
            Validate(text,value,key);
            token.ThrowIfCancellationRequested();
            try
            {
                var dir=System.IO.Path.GetDirectoryName(_file)!;
                string marker=System.IO.Path.Combine(dir,"translator-writer.lock");
                if (_library) GameLibrary.Guard(_file);
                ValidateRepairPath(_file);
                ValidateRepairPath(marker);
                var owner=Volatile.Read(ref _active);
                TranslationCache? live=null;
                if (owner!=null && !owner.TryGetTarget(out live)) throw Reject(TranslationCorrectionError.Busy);
                live?._saveGate.Wait(token);
                try
                {
                    lock (_handoff)
                    {
                        if (owner!=_active) throw Reject(TranslationCorrectionError.Busy);
                        token.ThrowIfCancellationRequested();
                        using var acquired=Lease(dir,marker,live!=null);
                        if (live!=null)
                            CommitLive(live,key,value,prior,quality,source,target,kind,context,text,token);
                        else
                        {
                            var related=CommitHistory(key,value,prior,quality,token);
                            updateHistory(value);
                            if (related.Count>0) updateRelated?.Invoke(related);
                        }
                    }
                }
                finally { live?._saveGate.Release(); }
            }
            catch (OperationCanceledException) { throw; }
            catch (TranslationCorrectionException) { throw; }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException
                or UnauthorizedAccessException or NotSupportedException or FormatException or OverflowException or ArgumentException)
            {
                throw Reject(TranslationCorrectionError.Storage);
            }
        }

        private FileStream? Lease(string directory,string marker,bool active)
        {
            if (active && Volatile.Read(ref _writer) is { } bound)
            {
                if (!bound.TryGetTarget(out var file) || !file.CanWrite ||
                    !string.Equals(file.Name,marker,StringComparison.OrdinalIgnoreCase))
                    throw Reject(TranslationCorrectionError.Busy);
                return null;
            }
            if (!Directory.Exists(directory) && (!active || _library)) throw Reject(TranslationCorrectionError.Storage);
            try { return TranslationRuntime.AcquireWriterLease(directory); }
            catch (InvalidOperationException ex) when (ex.InnerException is IOException)
            { throw Reject(TranslationCorrectionError.Busy); }
        }

        private static void Expect(string? current,TranslationResultQuality? actual,
            string prior,TranslationResultQuality? quality)
        {
            if ((current??"")!=prior || actual!=quality)
                throw Reject(TranslationCorrectionError.Stale);
        }

        // Serialize outside the cache gate. The save semaphore orders this
        // snapshot against the normal saver. Other translations published in
        // the meantime remain dirty and are included in its next flush.
        private void CommitLive(TranslationCache cache,string key,string value,string prior,TranslationResultQuality? quality,
            string source,string target,string kind,string context,string text,CancellationToken token)
        {
            CacheDocument snapshot;
            long version;
            void Verify()
            {
                if (cache.TryGetSharedUi(source,target,kind,context,text,out _))
                    throw Reject(TranslationCorrectionError.ReadOnly);
                var current=cache._entries.GetValueOrDefault(key);
                Expect(current,current==null ? null : cache.QualityForKey(key),prior,quality);
            }
            lock (cache._gate)
            {
                Verify();
                snapshot=cache.SnapshotDocument();
                version=cache._mutationVersion;
            }
            List<Change> Plan(CacheDocument doc) => Follow(key,prior,value,doc.Entries,
                id=>doc.Qualities.GetValueOrDefault(id,TranslationResultQuality.CodexFinal),
                stamp=>doc.ChoiceReviews?.GetValueOrDefault(stamp),token);
            var related=kind=="name" ? Plan(snapshot) : [];
            var before=related.ToDictionary(change=>change.Key,change=>snapshot.Entries[change.Key],StringComparer.Ordinal);
            foreach (var edit in related)
            {
                snapshot.Entries[edit.Key]=edit.Value;
                if (edit.Stamp!=null) snapshot.ChoiceReviews![edit.Stamp]=edit.Review!;
            }
            snapshot.Entries[key]=value;
            snapshot.Qualities[key]=TranslationResultQuality.Curated;
            snapshot.Revision=checked(snapshot.Revision+1);
            Action<CacheTranslationPublication>? observers=null;
            CacheTranslationPublication publication=default;
            Stage(snapshot,commit=>
            {
                lock (cache.NameCommitGate)
                lock (cache._gate)
                {
                    Verify();
                    // A chapter may have finished while the file was being
                    // serialized. Never commit stale drafts over a later edit.
                    if (kind=="name" && cache._mutationVersion!=version &&
                        (!Plan(cache.SnapshotDocument()).SequenceEqual(related) ||
                         related.Any(change=>cache._entries.GetValueOrDefault(change.Key)!=before[change.Key])))
                        throw Reject(TranslationCorrectionError.Stale);
                    token.ThrowIfCancellationRequested();
                    commit();
                    foreach (var change in related)
                    {
                        cache._entries[change.Key]=change.Value;
                        if (change.Stamp!=null) cache._choiceReviews[change.Stamp]=change.Review!;
                    }
                    cache._entries[key]=value;
                    cache._qualities[key]=TranslationResultQuality.Curated;
                    if (kind=="name") cache.IndexName(key);
                    cache._contentRevision++;
                    cache._mutationVersion++;
                    cache._savedVersion=cache._mutationVersion==version+1 ? cache._mutationVersion : version;
                    observers=cache.CorrectionObservers();
                    publication=new(key,true,cache._mutationVersion,TranslationResultQuality.Curated);
                }
            },token);
            foreach (var change in related)
                NotifyTranslationPublished(observers,new(change.Key,true,publication.MutationVersion,TranslationResultQuality.MachineDraft));
            NotifyTranslationPublished(observers,publication);
        }

        private Dictionary<string,string> CommitHistory(string key,string value,string prior,TranslationResultQuality? quality,
            CancellationToken token)
        {
            // Open only the already-persisted document. Reopening a runtime
            // would run migrations, recall unrelated keys or alter shared UI.
            if (!File.Exists(_file)) throw Reject(TranslationCorrectionError.Stale);
            JsonObject doc;
            using (var stream=OpenSnapshotForRead(_file))
                doc=JsonNode.Parse(stream) as JsonObject ?? throw Reject(TranslationCorrectionError.Storage);
            if (doc["version"]?.GetValue<int>()!=CurrentDocumentVersion || doc["entries"] is not JsonObject entries
                || doc["qualities"] is not JsonObject qualities)
                throw Reject(TranslationCorrectionError.ReadOnly);
            if (doc["sharedUi"] is JsonObject shared && key.Split('\u001e') is [var src,var dst,"ui",var context,var text])
            {
                bool scoped=RenPyNativeLanguageContext.TryRead(context,out _,out var unscoped);
                if ((scoped ? unscoped : context) is "menu:main" or "menu:preferences" or "menu:save" or "menu:load" &&
                    (shared.ContainsKey(Key(src,dst,NativeUiCacheKind,scoped ? context : "",text)) ||
                    CommonGameUiTranslations.TryResolve(text,out var label,out _,out _,out _) &&
                    shared.ContainsKey(Key(src,dst,CommonGameUiTranslations.CacheKind,label))))
                    throw Reject(TranslationCorrectionError.ReadOnly);
            }
            var current=entries[key]?.GetValue<string>();
            TranslationResultQuality? actual=qualities[key] is { } saved
                ? (TranslationResultQuality)saved.GetValue<int>() : current==null ? null : TranslationResultQuality.CodexFinal;
            Expect(current,actual,prior,quality);
            var reviews=doc["choiceReviews"] as JsonObject;
            var related=key.Split('\u001e')[2]=="name"
                ? Follow(key,prior,value,entries.Select(p=>new KeyValuePair<string,string>(p.Key,p.Value?.GetValue<string>()??"")),
                    id=>qualities[id] is {} savedQuality ? (TranslationResultQuality)savedQuality.GetValue<int>() : TranslationResultQuality.CodexFinal,
                    stamp=>reviews?[stamp]?.GetValue<string>(),token)
                : [];
            foreach (var edit in related)
            {
                entries[edit.Key]=edit.Value;
                if (edit.Stamp!=null) reviews![edit.Stamp]=edit.Review;
            }
            entries[key]=value;
            qualities[key]=(int)TranslationResultQuality.Curated;
            if (doc["revision"] is not { } revision) throw Reject(TranslationCorrectionError.ReadOnly);
            doc["revision"]=checked(revision.GetValue<long>()+1);
            Stage(doc,commit=>commit(),token);
            return related.ToDictionary(r=>r.Key,r=>r.Value,StringComparer.Ordinal);
        }

        private void Stage<T>(T snapshot,Action<Action> accept,CancellationToken token)
        {
            string tmp=_file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using (var output=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    JsonSerializer.Serialize(output,snapshot,JsonOptions);
                    output.Flush(true);
                }
                token.ThrowIfCancellationRequested();
                ValidateRepairPath(_file);
                accept(()=>File.Move(tmp,_file,true));
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
