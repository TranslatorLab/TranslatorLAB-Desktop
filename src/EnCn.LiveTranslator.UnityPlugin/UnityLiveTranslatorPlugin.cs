using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Logging;
using EnCn.LiveTranslator.Shared;
using UnityEngine;

namespace EnCn.LiveTranslator.UnityPlugin
{
    internal static class TextIdentity
    {
        public static string Canonicalize(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        }
    }

    [BepInPlugin("com.encn.livetranslator.unity", "EN-CN Live Translator Unity Bridge", "1.4.52")]
    public sealed class UnityLiveTranslatorPlugin : BaseUnityPlugin
    {
        private NetworkBridge _network;
        private CacheStore _cache;
        private FontFallback _fontFallback;
        private DirectoryTranslationHooks _directoryHooks;
        private UiToolkitTranslationHooks _toolkitHooks;
        private ResonanceDialogueHooks _resonanceHooks;
        private string _sourceLanguage;
        private string _targetLanguage;
        private DateTime _nextDirectoryMaintenance;

        private static readonly TimeSpan DirectoryMaintenanceInterval = TimeSpan.FromSeconds(1);

        private void Awake()
        {
            int port;
            var controller = Environment.GetEnvironmentVariable("EN_CN_LT_PORT");
            bool standalone = string.IsNullOrEmpty(controller);
            string cachePath;
            if (standalone)
            {
                port = 0;
                cachePath = null;
                _cache = CacheStore.OpenStandalone(Path.Combine(Paths.ConfigPath,"TranslatorLAB-Mono.json"),
                    Path.GetFileName(Application.dataPath),out _sourceLanguage,out _targetLanguage);
                if (_cache == null) { enabled = false; return; }
            }
            else
            {
                if (!int.TryParse(controller,out port) || port<=0 || port>IPEndPoint.MaxPort)
                { enabled = false; return; }
                _sourceLanguage = Environment.GetEnvironmentVariable("EN_CN_LT_SOURCE_LANGUAGE") ?? "en";
                _targetLanguage = Environment.GetEnvironmentVariable("EN_CN_LT_TARGET_LANGUAGE") ?? "zh-CN";
                cachePath = Environment.GetEnvironmentVariable("EN_CN_LT_CACHE_PATH") ?? string.Empty;
                _cache = new CacheStore(cachePath, _sourceLanguage, _targetLanguage);
            }
            var fontFamily = Environment.GetEnvironmentVariable("EN_CN_LT_FONT_FAMILY") ?? "Microsoft YaHei";
            _network = new NetworkBridge(port);
            _fontFallback = new FontFallback(fontFamily, _targetLanguage, Logger,
                detail => _network.Send(new WireMessage { Type = "bridge_status", Id = "unity-font", Kind = "status", Text = detail }));
            _resonanceHooks = new ResonanceDialogueHooks(_cache, _network, Logger, ContainsSourceLanguageText);
            _toolkitHooks = new UiToolkitTranslationHooks(_cache, _fontFallback, _network, Logger,
                ContainsSourceLanguageText, _resonanceHooks.IsTypewriterElement);
            _directoryHooks = new DirectoryTranslationHooks(
                _cache,
                _fontFallback,
                ContainsSourceLanguageText,
                cachePath,
                Logger,
                ReportDirectoryHookStatus);
            _network.Start();
            _fontFallback.Refresh();
            _network.Send(new WireMessage
            {
                Type = "bridge_status",
                Id = "0",
                Kind = "status",
                Text = "Unity 目录译库桥已启动：使用本地精确键与动态模板，不扫描画面，也不在游戏进程内提交在线翻译。",
            });
            _directoryHooks.Refresh();
            _resonanceHooks.Install();
            _toolkitHooks.Install();
            Logger.LogInfo("EN-CN Live Translator Unity directory-cache bridge started.");
        }

        private void Update()
        {
            if (_network == null)
            {
                return;
            }

            ApplyResponses();
            _resonanceHooks.Refresh();
            _toolkitHooks.Refresh();
            var now = DateTime.UtcNow;
            if (now < _nextDirectoryMaintenance)
            {
                return;
            }

            _nextDirectoryMaintenance = now + DirectoryMaintenanceInterval;
            _cache.ReloadIfChanged();
            _fontFallback.Refresh();
            _directoryHooks.Refresh();
            _resonanceHooks.Install();
            _toolkitHooks.Install();
        }

        private void OnDestroy()
        {
            _resonanceHooks?.Dispose();
            _toolkitHooks?.Dispose();
            if (_directoryHooks != null)
            {
                _directoryHooks.Dispose();
                _directoryHooks = null;
            }

            if (_network != null)
            {
                _network.Stop();
            }
        }

        private void ReportDirectoryHookStatus(string text)
        {
            if (_network == null || string.IsNullOrEmpty(text))
            {
                return;
            }

            _network.Send(new WireMessage
            {
                Type = "bridge_status",
                Id = "0",
                Kind = "status",
                Text = text,
            });
        }

        private void ApplyResponses()
        {
            WireMessage message;
            while (_network.TryReceive(out message))
            {
                _resonanceHooks?.Receive(message);
                if (!string.Equals(message.Type, "translation", StringComparison.Ordinal)
                    || (message.Kind != "dialogue" && message.Kind != "menu" && message.Kind != "ui" && message.Kind != "name")
                    || string.IsNullOrEmpty(message.Text)
                    || string.IsNullOrEmpty(message.Translation))
                {
                    continue;
                }

                _cache.Set(message.Kind, message.Context ?? string.Empty, message.Text, message.Translation);
            }
        }

        private bool ContainsSourceLanguageText(string text)
        {
            foreach (var character in text)
            {
                if (string.Equals(_sourceLanguage, "en", StringComparison.OrdinalIgnoreCase))
                {
                    if ((character >= 'A' && character <= 'Z') || (character >= 'a' && character <= 'z'))
                    {
                        return true;
                    }
                }
                else if (string.Equals(_sourceLanguage, "ru", StringComparison.OrdinalIgnoreCase))
                {
                    if ((character >= '\u0400' && character <= '\u052F'))
                    {
                        return true;
                    }
                }
                else if (string.Equals(_sourceLanguage, "ja", StringComparison.OrdinalIgnoreCase))
                {
                    if ((character >= '\u3040' && character <= '\u30FF')
                        || (character >= '\u4E00' && character <= '\u9FFF'))
                    {
                        return true;
                    }
                }
                else if (char.IsLetter(character))
                {
                    return true;
                }
            }

            return false;
        }

        internal static Type FindRuntimeType(string fullName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var type = assembly.GetType(fullName, false);
                    if (type != null)
                    {
                        return type;
                    }
                }
                catch
                {
                }
            }

            return null;
        }
    }

    internal sealed class CacheStore
    {
        private readonly object _gate = new object();
        private readonly string _path;
        private readonly string _sourceLanguage;
        private readonly string _targetLanguage;
        private Dictionary<string, string> _entries;
        private Dictionary<string, string> _sharedUi;
        private Dictionary<string, string> _byText;
        private List<TemplateEntry> _templates;
        private FileStamp _stamp;
        private bool _hasStamp;

        internal static CacheStore OpenStandalone(string path,string dataName,out string source,out string target)
        {
            source=target=null;
            try
            {
                var file=new FileInfo(path);
                if (!file.Exists || file.Length>64*1024*1024 || (file.Attributes&FileAttributes.ReparsePoint)!=0) return null;
                using (var stream=file.OpenRead())
                    return ReadStandalone(stream,dataName,out source,out target);
            }
            catch (Exception) { return null; }
        }

        internal static CacheStore ReadStandalone(Stream stream,string dataName,out string source,out string target)
        {
            source=target=null;
            try
            {
                var doc=JsonCodec.CreateSerializer(typeof(CacheDocument)).ReadObject(stream) as CacheDocument;
                if (doc==null || doc.Format!="TranslatorLAB-Mono-1" || string.IsNullOrEmpty(dataName) ||
                    !string.Equals(doc.DataName,dataName,StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrEmpty(doc.Source) || string.IsNullOrEmpty(doc.Target) || doc.Source==doc.Target ||
                    doc.Entries==null || doc.Entries.Count==0 || doc.Entries.Count>200000) return null;
                var prefix=doc.Source+"\u001e"+doc.Target+"\u001edialogue\u001e";
                foreach(var pair in doc.Entries)
                    if(!pair.Key.StartsWith(prefix,StringComparison.Ordinal) ||
                       pair.Key.IndexOf('\u001e',prefix.Length)>=0 || string.IsNullOrEmpty(pair.Value)) return null;
                source=doc.Source;
                target=doc.Target;
                var store=new CacheStore("",source,target);
                store._entries=doc.Entries;
                store._byText=store.BuildTextIndex(store._entries);
                store._templates=store.BuildTemplateIndex(store._entries);
                return store;
            }
            catch (Exception) { return null; }
        }

        public CacheStore(string path, string sourceLanguage, string targetLanguage)
        {
            _path = path ?? string.Empty;
            _sourceLanguage = sourceLanguage;
            _targetLanguage = targetLanguage;
            Dictionary<string, string> entries;
            Dictionary<string, string> sharedUi;
            FileStamp stamp;
            if (TryLoad(_path, out entries, out sharedUi, out stamp))
            {
                _entries = entries;
                _sharedUi = sharedUi;
                _stamp = stamp;
                _hasStamp = true;
            }
            else
            {
                _entries = new Dictionary<string, string>(StringComparer.Ordinal);
                _sharedUi = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            _byText = BuildTextIndex(_entries);
            _templates = BuildTemplateIndex(_entries);
        }

        public bool TryGet(string kind, string text, out string translation)
        {
            return TryGet(kind, string.Empty, text, out translation);
        }

        public bool TryGet(string kind, string context, string text, out string translation)
        {
            lock (_gate)
            {
                if (string.Equals(kind, "ui", StringComparison.Ordinal)
                    && (context == "menu:main" || context == "menu:preferences" || context == "menu:save" || context == "menu:load")
                    && TryGetSharedUiLocked(text, out translation))
                {
                    return true;
                }

                if (!string.IsNullOrEmpty(context)
                    && TryGetValue(Key(kind, context, text), out translation))
                {
                    return true;
                }

                if (TryGetValue(Key(kind, text), out translation))
                {
                    return true;
                }

                if (TryGetAnyLocked(text, out translation))
                {
                    return true;
                }

                if (TryGetTemplateLocked(kind, text, true, out translation))
                {
                    return true;
                }

                return TryGetTemplateLocked(kind, text, false, out translation);
            }
        }

        public bool TryGetAny(string text, out string translation)
        {
            lock (_gate)
            {
                return TryGetAnyLocked(text, out translation)
                       || TryGetTemplateLocked(string.Empty, text, false, out translation);
            }
        }

        public void Set(string kind, string text, string translation)
        {
            Set(kind, string.Empty, text, translation);
        }

        public void Set(string kind, string context, string text, string translation)
        {
            if (string.IsNullOrEmpty(kind)
                || string.Equals(kind, "shared_ui", StringComparison.Ordinal)
                || string.IsNullOrEmpty(text)
                || string.IsNullOrEmpty(translation))
            {
                return;
            }

            lock (_gate)
            {
                _entries[string.IsNullOrEmpty(context)
                    ? Key(kind, text)
                    : Key(kind, context, text)] = translation;
                _byText = BuildTextIndex(_entries);
                _templates = BuildTemplateIndex(_entries);
            }
        }

        public bool ReloadIfChanged()
        {
            if (string.IsNullOrEmpty(_path))
            {
                return false;
            }

            FileStamp current;
            if (!TryGetStamp(_path, out current))
            {
                // Atomic cache replacement can make the path disappear for a
                // very short time. Keep the last valid dictionary in memory.
                return false;
            }

            lock (_gate)
            {
                if (_hasStamp && _stamp.Equals(current))
                {
                    return false;
                }
            }

            Dictionary<string, string> loaded;
            Dictionary<string, string> loadedSharedUi;
            FileStamp loadedStamp;
            if (!TryLoad(_path, out loaded, out loadedSharedUi, out loadedStamp))
            {
                // Never replace a valid cache with an empty/partial document.
                return false;
            }

            lock (_gate)
            {
                _entries = loaded;
                _sharedUi = loadedSharedUi;
                _byText = BuildTextIndex(loaded);
                _templates = BuildTemplateIndex(loaded);
                _stamp = loadedStamp;
                _hasStamp = true;
            }

            return true;
        }

        private string Key(string kind, string text)
        {
            return string.Join(
                "\u001e",
                new[] { _sourceLanguage, _targetLanguage, kind, TextIdentity.Canonicalize(text) });
        }

        private string Key(string kind, string context, string text)
        {
            var canonicalContext = string.Equals(kind, "name", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : TextIdentity.Canonicalize(context);
            return canonicalContext.Length == 0
                ? Key(kind, text)
                : string.Join(
                    "\u001e",
                    new[]
                    {
                        _sourceLanguage,
                        _targetLanguage,
                        kind,
                        canonicalContext,
                        TextIdentity.Canonicalize(text),
                    });
        }

        private bool TryGetValue(string key, out string translation)
        {
            return _entries.TryGetValue(key, out translation) && !string.IsNullOrEmpty(translation);
        }

        private bool TryGetAnyLocked(string text, out string translation)
        {
            return _byText.TryGetValue(TextIdentity.Canonicalize(text), out translation)
                   && !string.IsNullOrEmpty(translation);
        }

        private bool TryGetSharedUiLocked(string text, out string translation)
        {
            var remaining = TextIdentity.Canonicalize(text);
            var prefix = string.Empty;
            var suffix = string.Empty;
            // Only matched outer presentation tags may wrap a fixed UI word.
            // Never insert shared words into arbitrary template captures.
            for (var depth = 0; depth <= 8; depth++)
            {
                if (_sharedUi.TryGetValue(Key("shared_ui", remaining.ToLowerInvariant()), out translation)
                    && !string.IsNullOrEmpty(translation))
                {
                    translation = prefix + translation + suffix;
                    return true;
                }

                if (depth == 8 || remaining.Length == 0 || remaining[0] != '<')
                {
                    break;
                }
                var tagEnd = remaining.IndexOf('>');
                if (tagEnd < 2 || tagEnd > 128)
                {
                    break;
                }
                var opening = remaining.Substring(1, tagEnd - 1);
                var separator = opening.IndexOf('=');
                var tag = (separator < 0 ? opening : opening.Substring(0, separator)).ToLowerInvariant();
                if (tag != "b" && tag != "i" && tag != "u" && tag != "s"
                    && tag != "color" && tag != "size" && tag != "font"
                    && tag != "mark" && tag != "sub" && tag != "sup")
                {
                    break;
                }
                var closing = "</" + tag + ">";
                if (!remaining.EndsWith(closing, StringComparison.OrdinalIgnoreCase)
                    || remaining.Length <= tagEnd + 1 + closing.Length)
                {
                    break;
                }
                prefix += remaining.Substring(0, tagEnd + 1);
                suffix = remaining.Substring(remaining.Length - closing.Length) + suffix;
                remaining = remaining.Substring(tagEnd + 1, remaining.Length - tagEnd - 1 - closing.Length);
            }
            translation = null;
            return false;
        }

        private bool TryGetTemplateLocked(
            string kind,
            string text,
            bool sameKindOnly,
            out string translation)
        {
            translation = null;
            var canonical = TextIdentity.Canonicalize(text);
            var found = false;
            var bestSpecificity = -1;
            for (var index = 0; index < _templates.Count; index++)
            {
                var candidate = _templates[index];
                if (sameKindOnly
                    && !string.Equals(candidate.Kind, kind, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (found && candidate.Specificity < bestSpecificity)
                {
                    break;
                }

                string[] captures;
                if (!RuntimeTextTemplate.TryMatch(candidate.Source, canonical, out captures))
                {
                    continue;
                }

                for (var captureIndex = 0; captureIndex < captures.Length; captureIndex++)
                {
                    captures[captureIndex] = TranslateTemplateCaptureLocked(captures[captureIndex]);
                }

                string rendered;
                if (!RuntimeTextTemplate.TryRender(
                        candidate.Translation,
                        captures,
                        out rendered)
                    || string.IsNullOrEmpty(rendered))
                {
                    continue;
                }

                if (!found)
                {
                    found = true;
                    bestSpecificity = candidate.Specificity;
                    translation = rendered;
                    continue;
                }

                if (!string.Equals(translation, rendered, StringComparison.Ordinal))
                {
                    translation = null;
                    return false;
                }
            }

            return found;
        }

        private string TranslateTemplateCaptureLocked(string capture)
        {
            string exact;
            if (_byText.TryGetValue(TextIdentity.Canonicalize(capture), out exact)
                && !string.IsNullOrEmpty(exact))
            {
                return exact;
            }

            string templated;
            if (TryApplyTemplateWithoutCaptureTranslationLocked(capture, out templated))
            {
                return templated;
            }

            if (string.IsNullOrEmpty(capture) || capture.IndexOf('<') < 0)
            {
                return capture;
            }

            var builder = new StringBuilder(capture.Length);
            var changed = false;
            var cursor = 0;
            while (cursor < capture.Length)
            {
                var tagStart = capture.IndexOf('<', cursor);
                if (tagStart < 0)
                {
                    AppendTranslatedPlainSegmentLocked(
                        capture,
                        cursor,
                        capture.Length - cursor,
                        builder,
                        ref changed);
                    break;
                }

                AppendTranslatedPlainSegmentLocked(
                    capture,
                    cursor,
                    tagStart - cursor,
                    builder,
                    ref changed);
                var tagEnd = capture.IndexOf('>', tagStart + 1);
                if (tagEnd < 0)
                {
                    builder.Append(capture, tagStart, capture.Length - tagStart);
                    break;
                }

                builder.Append(capture, tagStart, tagEnd - tagStart + 1);
                cursor = tagEnd + 1;
            }

            return changed ? builder.ToString() : capture;
        }

        private bool TryApplyTemplateWithoutCaptureTranslationLocked(
            string text,
            out string translation)
        {
            translation = null;
            var canonical = TextIdentity.Canonicalize(text);
            var found = false;
            var bestSpecificity = -1;
            for (var index = 0; index < _templates.Count; index++)
            {
                var candidate = _templates[index];
                if (found && candidate.Specificity < bestSpecificity)
                {
                    break;
                }

                string rendered;
                if (!RuntimeTextTemplate.TryApply(
                        candidate.Source,
                        candidate.Translation,
                        canonical,
                        out rendered)
                    || string.IsNullOrEmpty(rendered))
                {
                    continue;
                }

                if (!found)
                {
                    found = true;
                    bestSpecificity = candidate.Specificity;
                    translation = rendered;
                    continue;
                }

                if (!string.Equals(translation, rendered, StringComparison.Ordinal))
                {
                    translation = null;
                    return false;
                }
            }

            return found;
        }

        private void AppendTranslatedPlainSegmentLocked(
            string value,
            int offset,
            int length,
            StringBuilder builder,
            ref bool changed)
        {
            if (length <= 0)
            {
                return;
            }

            var segment = value.Substring(offset, length);
            var canonical = TextIdentity.Canonicalize(segment);
            string translated;
            if (canonical.Length == 0
                || !_byText.TryGetValue(canonical, out translated)
                || string.IsNullOrEmpty(translated))
            {
                builder.Append(segment);
                return;
            }

            var leading = 0;
            while (leading < segment.Length && char.IsWhiteSpace(segment[leading]))
            {
                leading++;
            }

            var trailing = segment.Length;
            while (trailing > leading && char.IsWhiteSpace(segment[trailing - 1]))
            {
                trailing--;
            }

            builder.Append(segment, 0, leading);
            builder.Append(translated);
            builder.Append(segment, trailing, segment.Length - trailing);
            changed = true;
        }

        private Dictionary<string, string> BuildTextIndex(IDictionary<string, string> entries)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in entries)
            {
                string[] parts;
                string canonicalKey;
                if (!TryReadKey(pair.Key, out parts, out canonicalKey)
                    || (parts.Length != 4 && parts.Length != 5)
                    || !string.Equals(parts[0], _sourceLanguage, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(parts[1], _targetLanguage, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(parts[2], "shared_ui", StringComparison.Ordinal)
                    || string.IsNullOrEmpty(pair.Value))
                {
                    continue;
                }

                var canonicalText = TextIdentity.Canonicalize(parts[parts.Length - 1]);
                if (ambiguous.Contains(canonicalText))
                {
                    continue;
                }

                string existing;
                if (result.TryGetValue(canonicalText, out existing)
                    && !string.Equals(existing, pair.Value, StringComparison.Ordinal))
                {
                    result.Remove(canonicalText);
                    ambiguous.Add(canonicalText);
                    continue;
                }

                result[canonicalText] = pair.Value;
            }

            return result;
        }

        private List<TemplateEntry> BuildTemplateIndex(IDictionary<string, string> entries)
        {
            var grouped = new Dictionary<string, TemplateBuildState>(StringComparer.Ordinal);
            foreach (var pair in entries)
            {
                string[] parts;
                string canonicalKey;
                if (!TryReadKey(pair.Key, out parts, out canonicalKey)
                    || (parts.Length != 4 && parts.Length != 5)
                    || !string.Equals(parts[0], _sourceLanguage, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(parts[1], _targetLanguage, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(parts[2], "shared_ui", StringComparison.Ordinal)
                    || string.IsNullOrEmpty(pair.Value))
                {
                    continue;
                }

                var source = TextIdentity.Canonicalize(parts[parts.Length - 1]);
                int specificity;
                if (!TryGetTemplateSpecificity(source, out specificity))
                {
                    continue;
                }

                if (string.Equals(
                        TextIdentity.Canonicalize(pair.Value),
                        source,
                        StringComparison.Ordinal))
                {
                    // A numeric/rich-text identity template would claim a
                    // broad family while changing nothing, suppressing the
                    // runtime miss that should obtain a real translation.
                    continue;
                }

                var kind = parts[2];
                var key = kind + "\u001e" + source;
                TemplateBuildState state;
                if (!grouped.TryGetValue(key, out state))
                {
                    state = new TemplateBuildState(kind, source, specificity);
                    grouped[key] = state;
                }

                state.Translations.Add(pair.Value);
            }

            var result = new List<TemplateEntry>();
            foreach (var state in grouped.Values)
            {
                if (state.Translations.Count != 1)
                {
                    continue;
                }

                string translation = null;
                foreach (var value in state.Translations)
                {
                    translation = value;
                }

                result.Add(new TemplateEntry(
                    state.Kind,
                    state.Source,
                    translation,
                    state.Specificity));
            }

            result.Sort(delegate(TemplateEntry left, TemplateEntry right)
            {
                var specificity = right.Specificity.CompareTo(left.Specificity);
                if (specificity != 0)
                {
                    return specificity;
                }

                var source = string.CompareOrdinal(left.Source, right.Source);
                return source != 0
                    ? source
                    : string.CompareOrdinal(left.Kind, right.Kind);
            });
            return result;
        }

        private static bool TryGetTemplateSpecificity(string value, out int specificity)
        {
            specificity = 0;
            var found = false;
            for (var index = 0; index < value.Length; index++)
            {
                if (value[index] != '{')
                {
                    specificity++;
                    continue;
                }

                var cursor = index + 1;
                if (cursor >= value.Length || value[cursor] < '0' || value[cursor] > '9')
                {
                    specificity++;
                    continue;
                }

                while (cursor < value.Length && value[cursor] >= '0' && value[cursor] <= '9')
                {
                    cursor++;
                }

                if (cursor >= value.Length || value[cursor] != '}')
                {
                    specificity++;
                    continue;
                }

                found = true;
                index = cursor;
            }

            return found && specificity > 0;
        }

        private sealed class TemplateBuildState
        {
            public TemplateBuildState(string kind, string source, int specificity)
            {
                Kind = kind;
                Source = source;
                Specificity = specificity;
                Translations = new HashSet<string>(StringComparer.Ordinal);
            }

            public string Kind { get; private set; }
            public string Source { get; private set; }
            public int Specificity { get; private set; }
            public HashSet<string> Translations { get; private set; }
        }

        private sealed class TemplateEntry
        {
            public TemplateEntry(
                string kind,
                string source,
                string translation,
                int specificity)
            {
                Kind = kind;
                Source = source;
                Translation = translation;
                Specificity = specificity;
            }

            public string Kind { get; private set; }
            public string Source { get; private set; }
            public string Translation { get; private set; }
            public int Specificity { get; private set; }
        }

        private static bool TryLoad(
            string path,
            out Dictionary<string, string> entries,
            out Dictionary<string, string> sharedUi,
            out FileStamp stamp)
        {
            entries = null;
            sharedUi = null;
            stamp = default(FileStamp);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return false;
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    FileStamp before;
                    if (!TryGetStamp(path, out before))
                    {
                        continue;
                    }

                    CacheDocument document;
                    var serializer = JsonCodec.CreateSerializer(typeof(CacheDocument));
                    using (var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    {
                        document = serializer.ReadObject(stream) as CacheDocument;
                    }

                    FileStamp after;
                    if (document == null
                        || document.Entries == null
                        || !TryGetStamp(path, out after)
                        || !before.Equals(after))
                    {
                        continue;
                    }

                    entries = NormalizeEntries(document.Entries);
                    sharedUi = document.SharedUi == null
                        ? new Dictionary<string, string>(StringComparer.Ordinal)
                        : NormalizeEntries(document.SharedUi);
                    stamp = after;
                    return true;
                }
                catch
                {
                }
            }

            return false;
        }

        private static Dictionary<string, string> NormalizeEntries(
            IDictionary<string, string> entries)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in entries)
            {
                string[] parts;
                string canonicalKey;
                if (!TryReadKey(pair.Key, out parts, out canonicalKey))
                {
                    result[pair.Key] = pair.Value;
                    continue;
                }

                if (string.Equals(pair.Key, canonicalKey, StringComparison.Ordinal))
                {
                    result[canonicalKey] = pair.Value;
                }
            }

            foreach (var pair in entries)
            {
                string[] parts;
                string canonicalKey;
                if (!TryReadKey(pair.Key, out parts, out canonicalKey))
                {
                    continue;
                }

                if (!result.ContainsKey(canonicalKey))
                {
                    result[canonicalKey] = pair.Value;
                }
            }

            return result;
        }

        private static bool TryReadKey(
            string key,
            out string[] parts,
            out string canonicalKey)
        {
            parts = (key ?? string.Empty).Split(new[] { '\u001e' }, StringSplitOptions.None);
            canonicalKey = string.Empty;
            if (parts.Length == 4)
            {
                canonicalKey = string.Join(
                    "\u001e",
                    new[] { parts[0], parts[1], parts[2], TextIdentity.Canonicalize(parts[3]) });
                return true;
            }

            if (parts.Length == 5)
            {
                canonicalKey = string.Join(
                    "\u001e",
                    new[]
                    {
                        parts[0],
                        parts[1],
                        parts[2],
                        TextIdentity.Canonicalize(parts[3]),
                        TextIdentity.Canonicalize(parts[4]),
                    });
                return true;
            }

            return false;
        }

        private static bool TryGetStamp(string path, out FileStamp stamp)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    stamp = default(FileStamp);
                    return false;
                }

                stamp = new FileStamp(info.LastWriteTimeUtc.Ticks, info.Length);
                return true;
            }
            catch
            {
                stamp = default(FileStamp);
                return false;
            }
        }

        private struct FileStamp : IEquatable<FileStamp>
        {
            public FileStamp(long writeTicks, long length)
            {
                WriteTicks = writeTicks;
                Length = length;
            }

            public long WriteTicks;
            public long Length;

            public bool Equals(FileStamp other)
            {
                return WriteTicks == other.WriteTicks && Length == other.Length;
            }

            public override bool Equals(object value)
            {
                return value is FileStamp && Equals((FileStamp)value);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (WriteTicks.GetHashCode() * 397) ^ Length.GetHashCode();
                }
            }
        }
    }

    [DataContract]
    internal sealed class CacheDocument
    {
        [DataMember(Name="format")] public string Format { get; set; }
        [DataMember(Name="dataName")] public string DataName { get; set; }
        [DataMember(Name="source")] public string Source { get; set; }
        [DataMember(Name="target")] public string Target { get; set; }
        [DataMember(Name = "entries")]
        public Dictionary<string, string> Entries { get; set; }

        [DataMember(Name = "sharedUi", EmitDefaultValue = false)]
        public Dictionary<string, string> SharedUi { get; set; }
    }
}


