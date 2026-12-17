using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace EnCn.LiveTranslator.UnityPlugin
{
    /// <summary>
    /// Applies exact or deterministic template translations that already
    /// exist in the directory cache. This
    /// class never scans the visible scene and never sends text to a model.
    /// </summary>
    internal sealed class DirectoryTranslationHooks : IDisposable
    {
        private const string HarmonyId = "com.encn.livetranslator.unity.directory-cache";
        private const string CibelleAssemblySha256 =
            "e15c925fc53a6496dd9555e935f73c4fbd2b2da1194119517b931864a3a6e40f";
        private const int MaximumRuntimeMissTextLength = 50000;
        private const int MaximumPendingGenericMisses = 4096;
        private const int MaximumRuntimeProgressFileBytes = 4 * 1024 * 1024;
        private const int MaximumKnownProgressDebounceEntries = 1024;
        private static readonly Guid CibelleAssemblyMvid =
            new Guid("10367911-06da-4a62-87c1-15f0baf50dc6");
        private static readonly TimeSpan GenericMissStableDelay = TimeSpan.FromMilliseconds(350);
        private static readonly TimeSpan GenericMissRetryDelay = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan KnownProgressDebounceInterval = TimeSpan.FromSeconds(1);

        private static DirectoryTranslationHooks _active;

        [ThreadStatic]
        private static bool _insideTextPatch;

        private readonly object _patchGate = new object();
        private readonly CacheStore _cache;
        private readonly FontFallback _fontFallback;
        private readonly Func<string, bool> _containsSourceLanguageText;
        private readonly ManualLogSource _log;
        private readonly Action<string> _status;
        private readonly Harmony _harmony;
        private readonly RuntimeMissRecorder _misses;
        private readonly RuntimeProgressRecorder _progress;
        private readonly HashSet<MethodBase> _patchedMethods = new HashSet<MethodBase>();
        private readonly HashSet<MethodBase> _failedPatchMethods = new HashSet<MethodBase>();
        private readonly Dictionary<MethodBase, SinkSpec> _sinkSpecs =
            new Dictionary<MethodBase, SinkSpec>();
        private readonly HashSet<string> _reportedStatus =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly object _pendingGenericMissGate = new object();
        private readonly Dictionary<int, PendingGenericMiss> _pendingGenericMisses =
            new Dictionary<int, PendingGenericMiss>();
        private readonly Dictionary<int, PendingGenericProgress> _pendingGenericProgress =
            new Dictionary<int, PendingGenericProgress>();
        private readonly Dictionary<int, GenericProgressState> _genericProgressStates =
            new Dictionary<int, GenericProgressState>();
        private readonly Dictionary<int, ActiveGenericBinding> _activeGenericBindings =
            new Dictionary<int, ActiveGenericBinding>();
        private readonly object _knownProgressGate = new object();
        private readonly Dictionary<string, DateTime> _knownProgressRecentlySeen =
            new Dictionary<string, DateTime>(StringComparer.Ordinal);

        private Type _tmpInputFieldType;
        private Type _legacyInputFieldType;
        private int _cibelleState;
        private bool _disposed;
        private bool _genericStatusReported;

        private FieldInfo _dialogueLineText;
        private FieldInfo _dialogueLinePrompts;
        private FieldInfo _promptText;
        private FieldInfo _promptTooltip;
        private readonly bool _standalone;

        public DirectoryTranslationHooks(
            CacheStore cache,
            FontFallback fontFallback,
            Func<string, bool> containsSourceLanguageText,
            string cachePath,
            ManualLogSource log,
            Action<string> status)
        {
            _cache = cache;
            _fontFallback = fontFallback;
            _containsSourceLanguageText = containsSourceLanguageText;
            _log = log;
            _status = status;
            _harmony = new Harmony(HarmonyId);
            _standalone = cachePath==null;
            _misses = new RuntimeMissRecorder(cachePath==null ? null : BuildMissPath(cachePath), log);
            _progress = new RuntimeProgressRecorder(cachePath==null ? null : BuildProgressPath(cachePath), log);
            _active = this;
        }

        public void Refresh()
        {
            if (_disposed)
            {
                return;
            }

            InstallGenericTextHooks();
            TryInstallCibelleHooks();
            FlushStableGenericProgress();
            FlushStableGenericMisses();
            RefreshActiveGenericBindings();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _harmony.UnpatchSelf();
            }
            catch (Exception exception)
            {
                _log.LogWarning("EN-CN Live Translator: failed to remove Harmony patches: " + exception.Message);
            }

            lock (_patchGate)
            {
                _patchedMethods.Clear();
                _failedPatchMethods.Clear();
                _sinkSpecs.Clear();
            }

            lock (_pendingGenericMissGate)
            {
                _pendingGenericMisses.Clear();
                _pendingGenericProgress.Clear();
                _genericProgressStates.Clear();
                _activeGenericBindings.Clear();
            }

            lock (_knownProgressGate)
            {
                _knownProgressRecentlySeen.Clear();
            }

            if (ReferenceEquals(_active, this))
            {
                _active = null;
            }
        }

        private void InstallGenericTextHooks()
        {
            var installed = false;
            var textSetterPrefix = GetPatchMethod("GenericTextSetterPrefix");
            var onEnablePostfix = GetPatchMethod("GenericTextOnEnablePostfix");

            var tmpText = UnityLiveTranslatorPlugin.FindRuntimeType("TMPro.TMP_Text");
            if (tmpText != null)
            {
                var textProperty = tmpText.GetProperty(
                    "text",
                    BindingFlags.Instance | BindingFlags.Public);
                installed |= EnsurePatched(
                    textProperty != null ? textProperty.GetSetMethod(true) : null,
                    textSetterPrefix,
                    null);

                foreach (var method in tmpText.GetMethods(BindingFlags.Instance | BindingFlags.Public))
                {
                    var parameters = method.GetParameters();
                    if (method.Name == "SetText"
                        && parameters.Length > 0
                        && parameters[0].ParameterType == typeof(string))
                    {
                        installed |= EnsurePatched(method, textSetterPrefix, null);
                    }
                }
            }

            foreach (var typeName in new[] { "TMPro.TextMeshProUGUI", "TMPro.TextMeshPro" })
            {
                installed |= EnsurePatched(
                    FindMethod(
                        UnityLiveTranslatorPlugin.FindRuntimeType(typeName),
                        "OnEnable",
                        Type.EmptyTypes),
                    null,
                    onEnablePostfix);
            }

            var legacyText = UnityLiveTranslatorPlugin.FindRuntimeType("UnityEngine.UI.Text");
            if (legacyText != null)
            {
                var textProperty = legacyText.GetProperty(
                    "text",
                    BindingFlags.Instance | BindingFlags.Public);
                installed |= EnsurePatched(
                    textProperty != null ? textProperty.GetSetMethod(true) : null,
                    textSetterPrefix,
                    null);
                installed |= EnsurePatched(
                    FindMethod(legacyText, "OnEnable", Type.EmptyTypes),
                    null,
                    onEnablePostfix);
            }

            _tmpInputFieldType = _tmpInputFieldType
                                 ?? UnityLiveTranslatorPlugin.FindRuntimeType("TMPro.TMP_InputField");
            _legacyInputFieldType = _legacyInputFieldType
                                    ?? UnityLiveTranslatorPlugin.FindRuntimeType("UnityEngine.UI.InputField");

            if (installed && !_genericStatusReported)
            {
                _genericStatusReported = true;
                ReportOnce("Unity 目录译库：已启用 TMP/UI.Text 生命周期、精确键与动态模板查表。", false);
            }
        }

        private void TryInstallCibelleHooks()
        {
            if (_cibelleState != 0)
            {
                return;
            }

            Assembly assembly = null;
            foreach (var candidate in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (string.Equals(
                        candidate.GetName().Name,
                        "Assembly-CSharp",
                        StringComparison.Ordinal))
                    {
                        assembly = candidate;
                        break;
                    }
                }
                catch
                {
                }
            }

            if (assembly == null)
            {
                return;
            }

            string digest;
            try
            {
                digest = ComputeSha256(assembly.Location);
            }
            catch (Exception exception)
            {
                RejectCibelle("无法读取 Assembly-CSharp 指纹：" + exception.Message);
                return;
            }

            if (!string.Equals(digest, CibelleAssemblySha256, StringComparison.OrdinalIgnoreCase)
                || assembly.ManifestModule.ModuleVersionId != CibelleAssemblyMvid)
            {
                RejectCibelle("Assembly-CSharp 版本与 Cibelle v0.23 指纹不匹配");
                return;
            }

            MethodInfo runDialogue;
            Type dialogueLine;
            Type dialoguePrompt;
            string error;
            if (!ValidateCibelleSignatures(
                assembly,
                out runDialogue,
                out dialogueLine,
                out dialoguePrompt,
                out error))
            {
                RejectCibelle(error);
                return;
            }

            if (!EnsurePatched(runDialogue, GetPatchMethod("CibelleRunDialoguePrefix"), null))
            {
                RejectCibelle("无法安装 DialogueBox.RunDialogue 前缀");
                return;
            }

            InstallCibelleKnownSinks(assembly);
            _cibelleState = 1;
            ReportOnce(
                "Cibelle v0.23 目录适配已启用：整句、动态模板、选项、技能提示和短时 UI 均使用本地译库。",
                false);
        }

        private bool ValidateCibelleSignatures(
            Assembly assembly,
            out MethodInfo runDialogue,
            out Type dialogueLine,
            out Type dialoguePrompt,
            out string error)
        {
            runDialogue = null;
            dialogueLine = assembly.GetType("DialogueLine", false);
            dialoguePrompt = assembly.GetType("DialoguePrompt", false);
            var dialogueBox = assembly.GetType("DialogueBox", false);
            var characterAsset = assembly.GetType("CharacterAsset", false);
            error = string.Empty;

            if (dialogueLine == null
                || dialoguePrompt == null
                || dialogueBox == null
                || characterAsset == null
                || !dialogueLine.IsValueType
                || !dialoguePrompt.IsValueType)
            {
                error = "缺少 Cibelle DialogueBox/DialogueLine/DialoguePrompt value-type 签名";
                return false;
            }

            var lineSpeaker = FindField(dialogueLine, "speaker");
            _dialogueLineText = FindField(dialogueLine, "line");
            _dialogueLinePrompts = FindField(dialogueLine, "prompts");
            var linePicture = FindField(dialogueLine, "picture");
            var lineEnd = FindField(dialogueLine, "end");
            var lineLabel = FindField(dialogueLine, "label");

            _promptText = FindField(dialoguePrompt, "prompt");
            var promptFunction = FindField(dialoguePrompt, "function");
            var promptJump = FindField(dialoguePrompt, "jumpTo");
            var promptJumpLabel = FindField(dialoguePrompt, "jumpToLabel");
            var promptActive = FindField(dialoguePrompt, "active");
            _promptTooltip = FindField(dialoguePrompt, "tooltip");

            if (!FieldIs(lineSpeaker, characterAsset)
                || !FieldIs(_dialogueLineText, typeof(string))
                || !FieldIs(_dialogueLinePrompts, dialoguePrompt.MakeArrayType())
                || !FieldIs(linePicture, typeof(string))
                || !FieldIs(lineEnd, typeof(bool))
                || !FieldIs(lineLabel, typeof(string))
                || !FieldIs(_promptText, typeof(string))
                || !FieldIs(promptFunction, typeof(Action))
                || !FieldIs(promptJump, typeof(int))
                || !FieldIs(promptJumpLabel, typeof(string))
                || !FieldIs(promptActive, typeof(bool))
                || !FieldIs(_promptTooltip, typeof(string)))
            {
                error = "Cibelle DialogueLine/DialoguePrompt 字段签名不匹配";
                return false;
            }

            runDialogue = FindMethod(
                dialogueBox,
                "RunDialogue",
                new[] { dialogueLine.MakeArrayType(), typeof(int) });
            if (runDialogue == null || runDialogue.ReturnType != typeof(IEnumerator))
            {
                error = "Cibelle DialogueBox.RunDialogue(DialogueLine[], int) 签名不匹配";
                return false;
            }

            return true;
        }

        private void InstallCibelleKnownSinks(Assembly assembly)
        {
            var choiceWindow = assembly.GetType("ChoiceWindow", false);
            PatchKnownSink(
                FindMethod(choiceWindow, "SetText", new[] { typeof(string) }),
                new SinkSpec("menu", "Cibelle.ChoiceWindow.SetText", new[] { 0 }, null));
            PatchKnownSink(
                FindMethod(choiceWindow, "AddChoice", new[] { typeof(string), typeof(Action) }),
                new SinkSpec("menu", "Cibelle.ChoiceWindow.AddChoice", new[] { 0 }, null));

            var menuManager = assembly.GetType("MenuManager", false);
            PatchKnownSink(
                FindMethod(
                    menuManager,
                    "AddText",
                    new[] { typeof(string), typeof(Nullable<Color>) }),
                new SinkSpec("dialogue", "Cibelle.MenuManager.AddText", new[] { 0 }, null));

            var uiManager = assembly.GetType("UIManager", false);
            PatchKnownSink(
                FindMethod(uiManager, "StatusText", new[] { typeof(string), typeof(Transform) }),
                new SinkSpec("dialogue", "Cibelle.UIManager.StatusText", new[] { 0 }, null));
            PatchKnownSink(
                FindMethod(uiManager, "SpriteText", new[] { typeof(string), typeof(Transform) }),
                new SinkSpec("dialogue", "Cibelle.UIManager.SpriteText.transform", new[] { 0 }, null));
            PatchKnownSink(
                FindMethod(uiManager, "SpriteText", new[] { typeof(string), typeof(Vector3) }),
                new SinkSpec("dialogue", "Cibelle.UIManager.SpriteText.vector", new[] { 0 }, null));
            PatchKnownSink(
                FindMethod(uiManager, "BottomText", new[] { typeof(string) }),
                new SinkSpec("dialogue", "Cibelle.UIManager.BottomText", new[] { 0 }, null));
            PatchKnownSink(
                FindMethod(
                    uiManager,
                    "InstantiateTooltip",
                    new[] { typeof(string), typeof(string) }),
                new SinkSpec(
                    "menu",
                    "Cibelle.UIManager.InstantiateTooltip.text",
                    new[] { 0, 1 },
                    null));
            PatchKnownSink(
                FindMethod(
                    uiManager,
                    "InstantiateTooltip",
                    new[] { typeof(string[]), typeof(string) }),
                new SinkSpec(
                    "menu",
                    "Cibelle.UIManager.InstantiateTooltip.lines",
                    new[] { 1 },
                    new[] { 0 }));

            var tooltip = assembly.GetType("Tooltip", false);
            var tooltipInit = FindMethod(
                tooltip,
                "Init",
                new[] { typeof(string[]), typeof(string) });
            if (tooltipInit == null)
            {
                _log.LogWarning("EN-CN Live Translator: Cibelle Tooltip.Init sink is missing.");
            }
            else if (EnsurePatched(
                         tooltipInit,
                         GetPatchMethod("CibelleTooltipInitPrefix"),
                         null))
            {
                ReportOnce(
                    "Cibelle 技能、装备与状态 Tooltip 强类型逐行查表已启用。",
                    false);
            }
            else
            {
                _log.LogWarning(
                    "EN-CN Live Translator: failed to patch strong Tooltip.Init sink; TMP setter fallback remains active.");
            }
        }

        private void PatchKnownSink(MethodInfo method, SinkSpec spec)
        {
            if (method == null)
            {
                _log.LogWarning("EN-CN Live Translator: Cibelle sink is missing: " + spec.Source);
                return;
            }

            lock (_patchGate)
            {
                _sinkSpecs[method] = spec;
            }

            if (!EnsurePatched(method, GetPatchMethod("KnownSinkPrefix"), null))
            {
                lock (_patchGate)
                {
                    _sinkSpecs.Remove(method);
                }
                _log.LogWarning("EN-CN Live Translator: failed to patch sink: " + spec.Source);
            }
        }

        private void ApplyGenericTextSetter(MethodBase originalMethod, object target, ref string text)
        {
            if (_disposed
                || _insideTextPatch
                || target == null
                || IsEditableInputTextComponent(target))
            {
                return;
            }

            if (string.IsNullOrEmpty(text))
            {
                ResetGenericProgress(target);
                RemovePendingGenericMiss(target);
                RemoveActiveGenericBinding(target);
                return;
            }

            var unityTarget = target as UnityEngine.Object;
            if (unityTarget != null && _fontFallback.IsChineseTargetText(text))
            {
                RemovePendingGenericProgress(target);
                RemovePendingGenericMiss(target);
                RemoveActiveGenericBindingIfUnrelated(target, text);
                _fontFallback.Apply(unityTarget, text);
                return;
            }

            // A Cyrillic/accented source needs glyphs too, while still being an
            // untranslated runtime miss. Font preparation must not consume it.
            if (unityTarget != null && _fontFallback.NeedsFallback(text)) _fontFallback.Apply(unityTarget, text);

            QueueGenericProgress(target, text, originalMethod);
            string translation;
            if (!(IsTrustedStandardMenu(target)
                    ? _cache.TryGet("ui", text, out translation)
                    : _cache.TryGetAny(text, out translation)) || string.IsNullOrEmpty(translation))
            {
                RemoveActiveGenericBindingIfUnrelated(target, text);
                QueueGenericMiss(target, text, originalMethod);
                return;
            }

            MarkGenericProgressDisplay(target, text, translation);
            RemovePendingGenericMiss(target);
            TrackActiveGenericBinding(target, text, translation);
            text = translation;
            if (unityTarget != null)
            {
                _fontFallback.Apply(unityTarget, translation);
            }
        }

        private void ApplyGenericOnEnable(MethodBase originalMethod, object target)
        {
            if (_disposed
                || _insideTextPatch
                || target == null
                || IsEditableInputTextComponent(target))
            {
                return;
            }

            try
            {
                var property = target.GetType().GetProperty(
                    "text",
                    BindingFlags.Instance | BindingFlags.Public);
                if (property == null || !property.CanRead || !property.CanWrite)
                {
                    return;
                }

                var source = property.GetValue(target, null) as string;
                string translation;
                if (string.IsNullOrEmpty(source))
                {
                    ResetGenericProgress(target);
                    RemovePendingGenericMiss(target);
                    RemoveActiveGenericBinding(target);
                    return;
                }

                var unityTarget = target as UnityEngine.Object;
                if (unityTarget != null && _fontFallback.IsChineseTargetText(source))
                {
                    RemovePendingGenericProgress(target);
                    RemovePendingGenericMiss(target);
                    RemoveActiveGenericBindingIfUnrelated(target, source);
                    _fontFallback.Apply(unityTarget, source);
                    return;
                }

                if (unityTarget != null && _fontFallback.NeedsFallback(source)) _fontFallback.Apply(unityTarget, source);

                QueueGenericProgress(target, source, originalMethod);
                if (!(IsTrustedStandardMenu(target)
                        ? _cache.TryGet("ui", source, out translation)
                        : _cache.TryGetAny(source, out translation))
                    || string.IsNullOrEmpty(translation))
                {
                    RemoveActiveGenericBindingIfUnrelated(target, source);
                    QueueGenericMiss(target, source, originalMethod);
                    return;
                }

                MarkGenericProgressDisplay(target, source, translation);
                RemovePendingGenericMiss(target);
                TrackActiveGenericBinding(target, source, translation);
                _insideTextPatch = true;
                try
                {
                    property.SetValue(target, translation, null);
                }
                finally
                {
                    _insideTextPatch = false;
                }

                if (unityTarget != null)
                {
                    _fontFallback.Apply(unityTarget, translation);
                }
            }
            catch (Exception exception)
            {
                _log.LogWarning("EN-CN Live Translator: OnEnable cache lookup failed: " + exception.Message);
            }
        }

        private void QueueGenericProgress(object target, string source, MethodBase originalMethod)
        {
            if (_standalone) return;
            var unityTarget = target as UnityEngine.Object;
            var canonical = TextIdentity.Canonicalize(source);
            if (unityTarget == null)
            {
                return;
            }

            if (canonical.Length == 0 || !_containsSourceLanguageText(canonical))
            {
                ResetGenericProgress(target);
                return;
            }

            if (canonical.Length > MaximumRuntimeMissTextLength)
            {
                return;
            }

            int instanceId;
            try
            {
                instanceId = UnityComponentIdentity.Get(unityTarget);
            }
            catch
            {
                return;
            }

            var pending = new PendingGenericProgress(
                instanceId,
                unityTarget,
                source,
                canonical,
                GenericSourceIdentity(originalMethod, target),
                DateTime.UtcNow + GenericMissStableDelay);
            lock (_pendingGenericMissGate)
            {
                GenericProgressState reported;
                if (_genericProgressStates.TryGetValue(instanceId, out reported)
                    && ReferenceEquals(reported.Target, unityTarget)
                    && string.Equals(reported.Canonical, canonical, StringComparison.Ordinal))
                {
                    PendingGenericProgress obsolete;
                    if (_pendingGenericProgress.TryGetValue(instanceId, out obsolete)
                        && !string.Equals(obsolete.Canonical, canonical, StringComparison.Ordinal))
                    {
                        _pendingGenericProgress.Remove(instanceId);
                    }
                    return;
                }

                PendingGenericProgress existing;
                if (_pendingGenericProgress.TryGetValue(instanceId, out existing)
                    && ReferenceEquals(existing.Target, unityTarget)
                    && string.Equals(existing.Canonical, canonical, StringComparison.Ordinal))
                {
                    // Repeated per-frame setters retain the first stability
                    // deadline instead of producing one progress row per frame.
                    return;
                }

                if (existing == null
                    && _pendingGenericProgress.Count >= MaximumPendingGenericMisses)
                {
                    PruneGenericProgressLocked();
                    if (_pendingGenericProgress.Count >= MaximumPendingGenericMisses)
                    {
                        return;
                    }
                }

                _pendingGenericProgress[instanceId] = pending;
            }
        }

        private static bool IsTrustedStandardMenu(object target)
        {
            try
            {
                var component = target as Component;
                var current = component != null ? component.transform : null;
                var foundMenu = false;
                for (var depth = 0; current != null && depth < 12; depth++)
                {
                    var name = (current.name ?? string.Empty).Trim().ToLowerInvariant();
                    if (name.EndsWith("(clone)", StringComparison.Ordinal))
                    {
                        name = name.Substring(0, name.Length - 7).TrimEnd();
                    }
                    name = name.Replace(" ", string.Empty).Replace("_", string.Empty).Replace("-", string.Empty);
                    // A story/choice container anywhere in the inspected
                    // ancestry overrides a menu-looking parent. A Button or
                    // a short word alone never establishes a UI role.
                    if (name.Contains("dialog") || name.Contains("choice")
                        || name.Contains("conversation") || name.Contains("response")
                        || name.Contains("subtitle") || name.Contains("narrative")
                        || name.Contains("cutscene") || name.Contains("story")
                        || name.Contains("chat"))
                    {
                        return false;
                    }
                    if (name == "mainmenu" || name == "titlescreen" || name == "titlemenu"
                        || name == "pausemenu" || name == "savemenu" || name == "loadmenu"
                        || name == "settingsmenu" || name == "optionsmenu"
                        || name == "preferencesmenu")
                    {
                        foundMenu = true;
                    }
                    current = current.parent;
                }
                // Do not trust an ancestry we could not inspect within the
                // bounded walk, or objects that are not Unity components.
                return current == null && foundMenu;
            }
            catch
            {
                return false;
            }
        }

        private void MarkGenericProgressDisplay(object target, string source, string display)
        {
            var unityTarget = target as UnityEngine.Object;
            if (unityTarget == null)
            {
                return;
            }

            try
            {
                var instanceId = UnityComponentIdentity.Get(unityTarget);
                var canonical = TextIdentity.Canonicalize(source);
                var displayCanonical = TextIdentity.Canonicalize(display);
                lock (_pendingGenericMissGate)
                {
                    PendingGenericProgress pending;
                    if (_pendingGenericProgress.TryGetValue(instanceId, out pending)
                        && ReferenceEquals(pending.Target, unityTarget)
                        && string.Equals(pending.Canonical, canonical, StringComparison.Ordinal))
                    {
                        pending.DisplayCanonical = displayCanonical;
                    }
                }
            }
            catch
            {
            }
        }

        private void RemovePendingGenericProgress(object target)
        {
            var unityTarget = target as UnityEngine.Object;
            if (unityTarget == null)
            {
                return;
            }

            try
            {
                lock (_pendingGenericMissGate)
                {
                    _pendingGenericProgress.Remove(UnityComponentIdentity.Get(unityTarget));
                }
            }
            catch
            {
            }
        }

        private void ResetGenericProgress(object target)
        {
            var unityTarget = target as UnityEngine.Object;
            if (unityTarget == null)
            {
                return;
            }

            try
            {
                var instanceId = UnityComponentIdentity.Get(unityTarget);
                lock (_pendingGenericMissGate)
                {
                    _pendingGenericProgress.Remove(instanceId);
                    _genericProgressStates.Remove(instanceId);
                }
            }
            catch
            {
            }
        }

        private void FlushStableGenericProgress()
        {
            var now = DateTime.UtcNow;
            var due = new List<PendingGenericProgress>();
            lock (_pendingGenericMissGate)
            {
                foreach (var pair in _pendingGenericProgress)
                {
                    if (pair.Value.NotBefore <= now)
                    {
                        due.Add(pair.Value);
                    }
                }

                foreach (var pending in due)
                {
                    PendingGenericProgress current;
                    if (_pendingGenericProgress.TryGetValue(pending.InstanceId, out current)
                        && ReferenceEquals(current, pending))
                    {
                        _pendingGenericProgress.Remove(pending.InstanceId);
                    }
                }
            }

            foreach (var pending in due)
            {
                try
                {
                    if (pending.Target == null || IsEditableInputTextComponent(pending.Target))
                    {
                        continue;
                    }

                    var property = pending.Target.GetType().GetProperty(
                        "text",
                        BindingFlags.Instance | BindingFlags.Public);
                    var current = property != null && property.CanRead
                        ? property.GetValue(pending.Target, null) as string
                        : null;
                    var currentCanonical = TextIdentity.Canonicalize(current);
                    if (!string.Equals(currentCanonical, pending.Canonical, StringComparison.Ordinal)
                        && (pending.DisplayCanonical.Length == 0
                            || !string.Equals(
                                currentCanonical,
                                pending.DisplayCanonical,
                                StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    if (!_progress.Record(
                            IsTrustedStandardMenu(pending.Target) ? "ui" : "script",
                            pending.Source, string.Empty, pending.SourceIdentity))
                    {
                        RequeueGenericProgress(
                            pending,
                            DateTime.UtcNow + GenericMissRetryDelay);
                        continue;
                    }

                    lock (_pendingGenericMissGate)
                    {
                        _genericProgressStates[pending.InstanceId] = new GenericProgressState(
                            pending.Target,
                            pending.Canonical);
                        PruneGenericProgressLocked();
                    }
                }
                catch (TargetInvocationException exception)
                {
                    _log.LogWarning(
                        "EN-CN Live Translator: stable generic progress check failed: "
                        + (exception.InnerException != null
                            ? exception.InnerException.Message
                            : exception.Message));
                }
                catch (MissingReferenceException)
                {
                }
                catch (NullReferenceException)
                {
                }
                catch (Exception exception)
                {
                    _log.LogWarning(
                        "EN-CN Live Translator: stable generic progress check failed: "
                        + exception.Message);
                }
            }
        }

        private void RequeueGenericProgress(PendingGenericProgress pending, DateTime notBefore)
        {
            if (_disposed || pending == null || pending.Target == null)
            {
                return;
            }

            pending.NotBefore = notBefore;
            lock (_pendingGenericMissGate)
            {
                if (!_pendingGenericProgress.ContainsKey(pending.InstanceId)
                    && _pendingGenericProgress.Count < MaximumPendingGenericMisses)
                {
                    _pendingGenericProgress[pending.InstanceId] = pending;
                }
            }
        }

        private void PruneGenericProgressLocked()
        {
            if (_pendingGenericProgress.Count < MaximumPendingGenericMisses
                && _genericProgressStates.Count < MaximumPendingGenericMisses)
            {
                return;
            }

            var deadPending = new List<int>();
            foreach (var pair in _pendingGenericProgress)
            {
                if (pair.Value.Target == null)
                {
                    deadPending.Add(pair.Key);
                }
            }
            foreach (var key in deadPending)
            {
                _pendingGenericProgress.Remove(key);
            }

            var deadStates = new List<int>();
            foreach (var pair in _genericProgressStates)
            {
                if (pair.Value.Target == null)
                {
                    deadStates.Add(pair.Key);
                }
            }
            foreach (var key in deadStates)
            {
                _genericProgressStates.Remove(key);
            }
        }

        private static string GenericSourceIdentity(MethodBase originalMethod, object target)
        {
            var declaringType = originalMethod != null && originalMethod.DeclaringType != null
                ? originalMethod.DeclaringType.FullName
                : target.GetType().FullName;
            var memberName = originalMethod != null ? originalMethod.Name : "text";
            return "Unity."
                   + (declaringType ?? target.GetType().Name)
                   + "."
                   + memberName;
        }

        private void QueueGenericMiss(object target, string source, MethodBase originalMethod)
        {
            if (_standalone) return;
            var unityTarget = target as UnityEngine.Object;
            var canonical = TextIdentity.Canonicalize(source);
            if (unityTarget == null
                || canonical.Length == 0
                || canonical.Length > MaximumRuntimeMissTextLength
                || !_containsSourceLanguageText(canonical))
            {
                return;
            }

            int instanceId;
            try
            {
                instanceId = UnityComponentIdentity.Get(unityTarget);
            }
            catch
            {
                return;
            }

            var sourceIdentity = GenericSourceIdentity(originalMethod, target);
            var pending = new PendingGenericMiss(
                instanceId,
                unityTarget,
                source,
                canonical,
                sourceIdentity,
                DateTime.UtcNow + GenericMissStableDelay);

            lock (_pendingGenericMissGate)
            {
                PendingGenericMiss existing;
                if (_pendingGenericMisses.TryGetValue(instanceId, out existing)
                    && ReferenceEquals(existing.Target, unityTarget)
                    && string.Equals(
                        existing.Canonical,
                        canonical,
                        StringComparison.Ordinal))
                {
                    // Repeated per-frame assignments of the same value must
                    // not keep moving the stability deadline forward forever.
                    return;
                }

                if (existing == null
                    && _pendingGenericMisses.Count >= MaximumPendingGenericMisses)
                {
                    return;
                }

                _pendingGenericMisses[instanceId] = pending;
            }
        }

        private void RemovePendingGenericMiss(object target)
        {
            var unityTarget = target as UnityEngine.Object;
            if (unityTarget == null)
            {
                return;
            }

            try
            {
                lock (_pendingGenericMissGate)
                {
                    _pendingGenericMisses.Remove(UnityComponentIdentity.Get(unityTarget));
                }
            }
            catch
            {
            }
        }

        private void FlushStableGenericMisses()
        {
            var now = DateTime.UtcNow;
            var due = new List<PendingGenericMiss>();
            lock (_pendingGenericMissGate)
            {
                foreach (var pair in _pendingGenericMisses)
                {
                    if (pair.Value.NotBefore <= now)
                    {
                        due.Add(pair.Value);
                    }
                }

                foreach (var pending in due)
                {
                    PendingGenericMiss current;
                    if (_pendingGenericMisses.TryGetValue(pending.InstanceId, out current)
                        && ReferenceEquals(current, pending))
                    {
                        _pendingGenericMisses.Remove(pending.InstanceId);
                    }
                }
            }

            foreach (var pending in due)
            {
                try
                {
                    if (pending.Target == null || IsEditableInputTextComponent(pending.Target))
                    {
                        continue;
                    }

                    var property = pending.Target.GetType().GetProperty(
                        "text",
                        BindingFlags.Instance | BindingFlags.Public);
                    var current = property != null && property.CanRead
                        ? property.GetValue(pending.Target, null) as string
                        : null;
                    if (!string.Equals(
                            TextIdentity.Canonicalize(current),
                            pending.Canonical,
                            StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string translation;
                    if (!(IsTrustedStandardMenu(pending.Target)
                            ? _cache.TryGet("ui", pending.Source, out translation)
                            : _cache.TryGetAny(pending.Source, out translation))
                        || string.IsNullOrEmpty(translation))
                    {
                        _misses.Record(IsTrustedStandardMenu(pending.Target) ? "ui" : "script",
                            pending.Source, pending.SourceIdentity);
                        RequeueGenericMiss(pending, DateTime.UtcNow + GenericMissRetryDelay);
                        continue;
                    }

                    if (property == null || !property.CanWrite)
                    {
                        continue;
                    }

                    _insideTextPatch = true;
                    try
                    {
                        property.SetValue(pending.Target, translation, null);
                    }
                    finally
                    {
                        _insideTextPatch = false;
                    }

                    _fontFallback.Apply(pending.Target, translation);
                    TrackActiveGenericBinding(pending.Target, pending.Source, translation);
                }
                catch (TargetInvocationException exception)
                {
                    _log.LogWarning(
                        "EN-CN Live Translator: stable generic miss apply failed: "
                        + (exception.InnerException != null
                            ? exception.InnerException.Message
                            : exception.Message));
                }
                catch (MissingReferenceException)
                {
                    // Unity destroyed the text component while a translation
                    // was being produced. Its next live instance will pass
                    // through the setter hook again.
                }
                catch (NullReferenceException)
                {
                    // Unity's overloaded null can race object destruction.
                }
                catch (Exception exception)
                {
                    _log.LogWarning(
                        "EN-CN Live Translator: stable generic miss check failed: "
                        + exception.Message);
                }
            }
        }

        private void TrackActiveGenericBinding(object target, string source, string display)
        {
            var unityTarget = target as UnityEngine.Object;
            var sourceCanonical = TextIdentity.Canonicalize(source);
            var displayCanonical = TextIdentity.Canonicalize(display);
            if (unityTarget == null || sourceCanonical.Length == 0 || displayCanonical.Length == 0)
            {
                return;
            }

            try
            {
                var instanceId = UnityComponentIdentity.Get(unityTarget);
                lock (_pendingGenericMissGate)
                {
                    ActiveGenericBinding existing;
                    if (!_activeGenericBindings.TryGetValue(instanceId, out existing)
                        && _activeGenericBindings.Count >= MaximumPendingGenericMisses)
                    {
                        PruneActiveGenericBindingsLocked();
                        if (_activeGenericBindings.Count >= MaximumPendingGenericMisses)
                        {
                            return;
                        }
                    }

                    _activeGenericBindings[instanceId] = new ActiveGenericBinding(
                        instanceId,
                        unityTarget,
                        source,
                        sourceCanonical,
                        displayCanonical);
                }
            }
            catch
            {
            }
        }

        private void RemoveActiveGenericBinding(object target)
        {
            var unityTarget = target as UnityEngine.Object;
            if (unityTarget == null)
            {
                return;
            }

            try
            {
                lock (_pendingGenericMissGate)
                {
                    _activeGenericBindings.Remove(UnityComponentIdentity.Get(unityTarget));
                }
            }
            catch
            {
            }
        }

        private void RemoveActiveGenericBindingIfUnrelated(object target, string current)
        {
            var unityTarget = target as UnityEngine.Object;
            if (unityTarget == null)
            {
                return;
            }

            try
            {
                var instanceId = UnityComponentIdentity.Get(unityTarget);
                var canonical = TextIdentity.Canonicalize(current);
                lock (_pendingGenericMissGate)
                {
                    ActiveGenericBinding binding;
                    if (_activeGenericBindings.TryGetValue(instanceId, out binding)
                        && ReferenceEquals(binding.Target, unityTarget)
                        && !string.Equals(binding.SourceCanonical, canonical, StringComparison.Ordinal)
                        && !string.Equals(binding.LastDisplayCanonical, canonical, StringComparison.Ordinal))
                    {
                        _activeGenericBindings.Remove(instanceId);
                    }
                }
            }
            catch
            {
            }
        }

        private void RefreshActiveGenericBindings()
        {
            List<ActiveGenericBinding> bindings;
            lock (_pendingGenericMissGate)
            {
                bindings = new List<ActiveGenericBinding>(_activeGenericBindings.Values);
            }

            foreach (var binding in bindings)
            {
                var keep = false;
                try
                {
                    var component = binding.Target as Component;
                    if (binding.Target == null
                        || IsEditableInputTextComponent(binding.Target)
                        || component != null && !component.gameObject.activeInHierarchy)
                    {
                        RemoveActiveGenericBinding(binding);
                        continue;
                    }

                    var property = binding.Target.GetType().GetProperty(
                        "text",
                        BindingFlags.Instance | BindingFlags.Public);
                    if (property == null || !property.CanRead || !property.CanWrite)
                    {
                        RemoveActiveGenericBinding(binding);
                        continue;
                    }

                    var current = property.GetValue(binding.Target, null) as string;
                    var currentCanonical = TextIdentity.Canonicalize(current);
                    if (!string.Equals(
                            currentCanonical,
                            binding.SourceCanonical,
                            StringComparison.Ordinal)
                        && !string.Equals(
                            currentCanonical,
                            binding.LastDisplayCanonical,
                            StringComparison.Ordinal))
                    {
                        RemoveActiveGenericBinding(binding);
                        continue;
                    }

                    string translation;
                    if (!(IsTrustedStandardMenu(binding.Target)
                            ? _cache.TryGet("ui", binding.Source, out translation)
                            : _cache.TryGetAny(binding.Source, out translation))
                        || string.IsNullOrEmpty(translation))
                    {
                        RemoveActiveGenericBinding(binding);
                        continue;
                    }

                    var nextCanonical = TextIdentity.Canonicalize(translation);
                    keep = true;
                    if (nextCanonical.Length == 0
                        || string.Equals(
                            nextCanonical,
                            binding.LastDisplayCanonical,
                            StringComparison.Ordinal))
                    {
                        continue;
                    }

                    _insideTextPatch = true;
                    try
                    {
                        property.SetValue(binding.Target, translation, null);
                    }
                    finally
                    {
                        _insideTextPatch = false;
                    }

                    _fontFallback.Apply(binding.Target, translation);
                    lock (_pendingGenericMissGate)
                    {
                        ActiveGenericBinding currentBinding;
                        if (_activeGenericBindings.TryGetValue(binding.InstanceId, out currentBinding)
                            && ReferenceEquals(currentBinding, binding))
                        {
                            binding.LastDisplayCanonical = nextCanonical;
                        }
                    }
                }
                catch (TargetInvocationException exception)
                {
                    _log.LogWarning(
                        "EN-CN Live Translator: active generic translation refresh failed: "
                        + (exception.InnerException != null
                            ? exception.InnerException.Message
                            : exception.Message));
                }
                catch (MissingReferenceException)
                {
                }
                catch (NullReferenceException)
                {
                }
                catch (Exception exception)
                {
                    _log.LogWarning(
                        "EN-CN Live Translator: active generic translation refresh failed: "
                        + exception.Message);
                }
                finally
                {
                    if (!keep)
                    {
                        RemoveActiveGenericBinding(binding);
                    }
                }
            }
        }

        private void RemoveActiveGenericBinding(ActiveGenericBinding binding)
        {
            lock (_pendingGenericMissGate)
            {
                ActiveGenericBinding current;
                if (_activeGenericBindings.TryGetValue(binding.InstanceId, out current)
                    && ReferenceEquals(current, binding))
                {
                    _activeGenericBindings.Remove(binding.InstanceId);
                }
            }
        }

        private void PruneActiveGenericBindingsLocked()
        {
            var dead = new List<int>();
            foreach (var pair in _activeGenericBindings)
            {
                if (pair.Value.Target == null)
                {
                    dead.Add(pair.Key);
                }
            }

            foreach (var key in dead)
            {
                _activeGenericBindings.Remove(key);
            }
        }

        private void RequeueGenericMiss(PendingGenericMiss pending, DateTime notBefore)
        {
            if (_disposed || pending == null || pending.Target == null)
            {
                return;
            }

            pending.NotBefore = notBefore;
            lock (_pendingGenericMissGate)
            {
                if (!_pendingGenericMisses.ContainsKey(pending.InstanceId)
                    && _pendingGenericMisses.Count < MaximumPendingGenericMisses)
                {
                    _pendingGenericMisses[pending.InstanceId] = pending;
                }
            }
        }

        private bool IsEditableInputTextComponent(object target)
        {
            var component = target as Component;
            if (component == null)
            {
                return false;
            }

            try
            {
                var cursor = component.transform;
                for (var depth = 0; cursor != null && depth < 24; depth++, cursor = cursor.parent)
                {
                    if (IsTextComponentOfInput(cursor.gameObject, _tmpInputFieldType, target)
                        || IsTextComponentOfInput(cursor.gameObject, _legacyInputFieldType, target))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool IsTextComponentOfInput(GameObject gameObject, Type inputType, object target)
        {
            if (gameObject == null || inputType == null)
            {
                return false;
            }

            try
            {
                var input = gameObject.GetComponent(inputType);
                if (input == null)
                {
                    return false;
                }

                var property = inputType.GetProperty(
                    "textComponent",
                    BindingFlags.Instance | BindingFlags.Public);
                return property != null && ReferenceEquals(property.GetValue(input, null), target);
            }
            catch
            {
                return false;
            }
        }

        private void ApplyKnownSink(MethodBase originalMethod, object[] arguments)
        {
            if (_disposed || originalMethod == null || arguments == null)
            {
                return;
            }

            SinkSpec spec;
            lock (_patchGate)
            {
                if (!_sinkSpecs.TryGetValue(originalMethod, out spec))
                {
                    return;
                }
            }

            foreach (var index in spec.StringArguments)
            {
                if (index < 0 || index >= arguments.Length)
                {
                    continue;
                }

                var source = arguments[index] as string;
                string translation;
                if (TryTranslateKnown(
                    spec.Kind,
                    source,
                    spec.Source + ":arg" + index,
                    out translation))
                {
                    arguments[index] = translation;
                }
            }

            foreach (var index in spec.StringArrayArguments)
            {
                if (index < 0 || index >= arguments.Length)
                {
                    continue;
                }

                var source = arguments[index] as string[];
                if (source == null)
                {
                    continue;
                }

                var clone = (string[])source.Clone();
                var changed = false;
                for (var itemIndex = 0; itemIndex < clone.Length; itemIndex++)
                {
                    string translation;
                    if (TryTranslateKnown(
                        spec.Kind,
                        clone[itemIndex],
                        spec.Source + ":arg" + index + "[" + itemIndex + "]",
                        out translation))
                    {
                        clone[itemIndex] = translation;
                        changed = true;
                    }
                }

                if (changed)
                {
                    arguments[index] = clone;
                }
            }
        }

        private void ApplyCibelleDialogue(object[] arguments)
        {
            if (_disposed
                || _cibelleState != 1
                || arguments == null
                || arguments.Length == 0)
            {
                return;
            }

            var sourceLines = arguments[0] as Array;
            if (sourceLines == null)
            {
                return;
            }

            try
            {
                var translatedLines = (Array)sourceLines.Clone();
                for (var lineIndex = 0; lineIndex < translatedLines.Length; lineIndex++)
                {
                    var line = translatedLines.GetValue(lineIndex);
                    if (line == null)
                    {
                        continue;
                    }

                    var sourceLine = _dialogueLineText.GetValue(line) as string;
                    string translatedLine;
                    if (TryTranslateKnown(
                        "dialogue",
                        sourceLine,
                        "Cibelle.DialogueBox.RunDialogue:line",
                        out translatedLine))
                    {
                        _dialogueLineText.SetValue(line, translatedLine);
                    }

                    var prompts = _dialogueLinePrompts.GetValue(line) as Array;
                    if (prompts != null)
                    {
                        var translatedPrompts = (Array)prompts.Clone();
                        for (var promptIndex = 0; promptIndex < translatedPrompts.Length; promptIndex++)
                        {
                            var prompt = translatedPrompts.GetValue(promptIndex);
                            if (prompt == null)
                            {
                                continue;
                            }

                            var sourcePrompt = _promptText.GetValue(prompt) as string;
                            string translatedPrompt;
                            if (TryTranslateKnown(
                                "menu",
                                sourcePrompt,
                                "Cibelle.DialogueBox.RunDialogue:prompt",
                                out translatedPrompt))
                            {
                                _promptText.SetValue(prompt, translatedPrompt);
                            }

                            var sourceTooltip = _promptTooltip.GetValue(prompt) as string;
                            string translatedTooltip;
                            if (TryTranslateKnown(
                                "menu",
                                sourceTooltip,
                                "Cibelle.DialogueBox.RunDialogue:tooltip",
                                out translatedTooltip))
                            {
                                _promptTooltip.SetValue(prompt, translatedTooltip);
                            }

                            translatedPrompts.SetValue(prompt, promptIndex);
                        }

                        _dialogueLinePrompts.SetValue(line, translatedPrompts);
                    }

                    translatedLines.SetValue(line, lineIndex);
                }

                // Assign only after the complete clone succeeds. A reflection
                // failure therefore leaves the original game data untouched.
                arguments[0] = translatedLines;
            }
            catch (Exception exception)
            {
                _log.LogWarning("EN-CN Live Translator: Cibelle dialogue clone failed: " + exception.Message);
            }
        }

        private void ApplyCibelleTooltip(ref string[] lines, ref string title)
        {
            if (_disposed)
            {
                return;
            }

            string translatedTitle;
            if (TryTranslateKnown(
                    "name",
                    title,
                    "Cibelle.Tooltip.Init:title",
                    out translatedTitle))
            {
                title = translatedTitle;
            }

            if (lines == null || lines.Length == 0)
            {
                return;
            }

            var translatedLines = (string[])lines.Clone();
            var changed = false;
            for (var index = 0; index < translatedLines.Length; index++)
            {
                string translation;
                if (!TryTranslateKnown(
                        "description",
                        translatedLines[index],
                        "Cibelle.Tooltip.Init:line[" + index + "]",
                        out translation))
                {
                    continue;
                }

                translatedLines[index] = translation;
                changed = true;
            }

            if (changed)
            {
                lines = translatedLines;
            }
        }

        private bool RecordKnownProgress(
            string kind,
            string source,
            string sourceIdentity)
        {
            var canonical = TextIdentity.Canonicalize(source);
            if (canonical.Length == 0)
            {
                return false;
            }

            var key = string.Join(
                "\u001f",
                new[] { kind ?? string.Empty, sourceIdentity ?? string.Empty, canonical });
            var now = DateTime.UtcNow;
            lock (_knownProgressGate)
            {
                DateTime previous;
                var hadPrevious = _knownProgressRecentlySeen.TryGetValue(key, out previous);
                if (hadPrevious && now - previous < KnownProgressDebounceInterval)
                {
                    // A sink that redraws every frame keeps one short rolling
                    // debounce window. Once it disappears for long enough, the
                    // same text can become current progress again.
                    _knownProgressRecentlySeen[key] = now;
                    return false;
                }

                if (!hadPrevious
                    && _knownProgressRecentlySeen.Count >= MaximumKnownProgressDebounceEntries)
                {
                    PruneKnownProgressLocked(now);
                }

                _knownProgressRecentlySeen[key] = now;
                if (_progress.Record(kind, source, string.Empty, sourceIdentity))
                {
                    return true;
                }

                if (hadPrevious)
                {
                    _knownProgressRecentlySeen[key] = previous;
                }
                else
                {
                    _knownProgressRecentlySeen.Remove(key);
                }
                return false;
            }
        }

        private void PruneKnownProgressLocked(DateTime now)
        {
            var stale = new List<string>();
            foreach (var pair in _knownProgressRecentlySeen)
            {
                if (now - pair.Value >= KnownProgressDebounceInterval)
                {
                    stale.Add(pair.Key);
                }
            }
            foreach (var key in stale)
            {
                _knownProgressRecentlySeen.Remove(key);
            }

            while (_knownProgressRecentlySeen.Count >= MaximumKnownProgressDebounceEntries)
            {
                string oldestKey = null;
                var oldestAt = DateTime.MaxValue;
                foreach (var pair in _knownProgressRecentlySeen)
                {
                    if (pair.Value < oldestAt)
                    {
                        oldestAt = pair.Value;
                        oldestKey = pair.Key;
                    }
                }

                if (oldestKey == null)
                {
                    break;
                }
                _knownProgressRecentlySeen.Remove(oldestKey);
            }
        }

        private bool TryTranslateKnown(
            string kind,
            string source,
            string sourceIdentity,
            out string translation)
        {
            translation = null;
            if (string.IsNullOrEmpty(source))
            {
                return false;
            }

            if (source.Length <= MaximumRuntimeMissTextLength
                && _containsSourceLanguageText(source))
            {
                var progressKind = kind == "dialogue" || kind == "menu"
                    ? kind
                    : "ui";
                RecordKnownProgress(progressKind, source, sourceIdentity);
            }

            if (_cache.TryGet(kind, sourceIdentity, source, out translation)
                && !string.IsNullOrEmpty(translation))
            {
                return true;
            }

            if (source.Length <= 50000 && _containsSourceLanguageText(source))
            {
                _misses.Record(kind, source, sourceIdentity);
            }

            return false;
        }

        private bool EnsurePatched(MethodBase original, MethodInfo prefix, MethodInfo postfix)
        {
            if (original == null)
            {
                return false;
            }

            lock (_patchGate)
            {
                if (_patchedMethods.Contains(original))
                {
                    return true;
                }

                if (_failedPatchMethods.Contains(original))
                {
                    return false;
                }

                try
                {
                    _harmony.Patch(
                        original,
                        prefix != null ? new HarmonyMethod(prefix) : null,
                        postfix != null ? new HarmonyMethod(postfix) : null);
                    _patchedMethods.Add(original);
                    return true;
                }
                catch (Exception exception)
                {
                    _failedPatchMethods.Add(original);
                    _log.LogWarning(
                        "EN-CN Live Translator: Harmony patch failed for "
                        + original.DeclaringType
                        + "."
                        + original.Name
                        + ": "
                        + exception.Message);
                    return false;
                }
            }
        }

        private void RejectCibelle(string reason)
        {
            _cibelleState = 2;
            ReportOnce("Cibelle 精确适配未启用：" + reason + "。通用目录查表仍可用。", true);
        }

        private void ReportOnce(string message, bool warning)
        {
            lock (_reportedStatus)
            {
                if (!_reportedStatus.Add(message))
                {
                    return;
                }
            }

            if (warning)
            {
                _log.LogWarning(message);
            }
            else
            {
                _log.LogInfo(message);
            }

            if (_status != null)
            {
                _status(message);
            }
        }

        private static MethodInfo GetPatchMethod(string name)
        {
            return typeof(DirectoryTranslationHooks).GetMethod(
                name,
                BindingFlags.Static | BindingFlags.NonPublic);
        }

        private static MethodInfo FindMethod(Type type, string name, Type[] parameterTypes)
        {
            if (type == null)
            {
                return null;
            }

            return type.GetMethod(
                name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                parameterTypes,
                null);
        }

        private static FieldInfo FindField(Type type, string name)
        {
            return type != null
                ? type.GetField(
                    name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                : null;
        }

        private static bool FieldIs(FieldInfo field, Type expectedType)
        {
            return field != null && field.FieldType == expectedType && !field.IsStatic;
        }

        private static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                var digest = sha.ComputeHash(stream);
                var builder = new StringBuilder(digest.Length * 2);
                foreach (var value in digest)
                {
                    builder.Append(value.ToString("x2"));
                }
                return builder.ToString();
            }
        }

        private static string BuildMissPath(string cachePath)
        {
            try
            {
                if (!string.IsNullOrEmpty(cachePath))
                {
                    var directory = Path.GetDirectoryName(cachePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        return Path.Combine(directory, "runtime-misses.tsv");
                    }
                }
            }
            catch
            {
            }

            return Path.Combine(BepInEx.Paths.ConfigPath, "EN-CN-Live-Translator", "runtime-misses.tsv");
        }

        private static string BuildProgressPath(string cachePath)
        {
            try
            {
                if (!string.IsNullOrEmpty(cachePath))
                {
                    var directory = Path.GetDirectoryName(cachePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        return Path.Combine(directory, "runtime-progress.tsv");
                    }
                }
            }
            catch
            {
            }

            return Path.Combine(
                BepInEx.Paths.ConfigPath,
                "EN-CN-Live-Translator",
                "runtime-progress.tsv");
        }

        private static void GenericTextSetterPrefix(
            MethodBase __originalMethod,
            object __instance,
            ref string __0)
        {
            var active = _active;
            if (active == null || _insideTextPatch)
            {
                return;
            }

            active.ApplyGenericTextSetter(__originalMethod, __instance, ref __0);
        }

        private static void GenericTextOnEnablePostfix(MethodBase __originalMethod, object __instance)
        {
            var active = _active;
            if (active != null && !_insideTextPatch)
            {
                active.ApplyGenericOnEnable(__originalMethod, __instance);
            }
        }

        private static void KnownSinkPrefix(MethodBase __originalMethod, object[] __args)
        {
            var active = _active;
            if (active != null)
            {
                active.ApplyKnownSink(__originalMethod, __args);
            }
        }

        private static void CibelleTooltipInitPrefix(ref string[] __0, ref string __1)
        {
            var active = _active;
            if (active != null)
            {
                active.ApplyCibelleTooltip(ref __0, ref __1);
            }
        }

        private static void CibelleRunDialoguePrefix(object[] __args)
        {
            var active = _active;
            if (active != null)
            {
                active.ApplyCibelleDialogue(__args);
            }
        }

        private sealed class SinkSpec
        {
            public SinkSpec(
                string kind,
                string source,
                int[] stringArguments,
                int[] stringArrayArguments)
            {
                Kind = kind;
                Source = source;
                StringArguments = stringArguments ?? new int[0];
                StringArrayArguments = stringArrayArguments ?? new int[0];
            }

            public string Kind { get; private set; }
            public string Source { get; private set; }
            public int[] StringArguments { get; private set; }
            public int[] StringArrayArguments { get; private set; }
        }

        private sealed class PendingGenericMiss
        {
            public PendingGenericMiss(
                int instanceId,
                UnityEngine.Object target,
                string source,
                string canonical,
                string sourceIdentity,
                DateTime notBefore)
            {
                InstanceId = instanceId;
                Target = target;
                Source = source;
                Canonical = canonical;
                SourceIdentity = sourceIdentity;
                NotBefore = notBefore;
            }

            public int InstanceId { get; private set; }
            public UnityEngine.Object Target { get; private set; }
            public string Source { get; private set; }
            public string Canonical { get; private set; }
            public string SourceIdentity { get; private set; }
            public DateTime NotBefore { get; set; }
        }

        private sealed class PendingGenericProgress
        {
            public PendingGenericProgress(
                int instanceId,
                UnityEngine.Object target,
                string source,
                string canonical,
                string sourceIdentity,
                DateTime notBefore)
            {
                InstanceId = instanceId;
                Target = target;
                Source = source;
                Canonical = canonical;
                SourceIdentity = sourceIdentity;
                NotBefore = notBefore;
                DisplayCanonical = string.Empty;
            }

            public int InstanceId { get; private set; }
            public UnityEngine.Object Target { get; private set; }
            public string Source { get; private set; }
            public string Canonical { get; private set; }
            public string SourceIdentity { get; private set; }
            public string DisplayCanonical { get; set; }
            public DateTime NotBefore { get; set; }
        }

        private sealed class GenericProgressState
        {
            public GenericProgressState(UnityEngine.Object target, string canonical)
            {
                Target = target;
                Canonical = canonical;
            }

            public UnityEngine.Object Target { get; private set; }
            public string Canonical { get; private set; }
        }

        private sealed class ActiveGenericBinding
        {
            public ActiveGenericBinding(
                int instanceId,
                UnityEngine.Object target,
                string source,
                string sourceCanonical,
                string lastDisplayCanonical)
            {
                InstanceId = instanceId;
                Target = target;
                Source = source;
                SourceCanonical = sourceCanonical;
                LastDisplayCanonical = lastDisplayCanonical;
            }

            public int InstanceId { get; private set; }
            public UnityEngine.Object Target { get; private set; }
            public string Source { get; private set; }
            public string SourceCanonical { get; private set; }
            public string LastDisplayCanonical { get; set; }
        }

        private sealed class RuntimeProgressRecorder
        {
            private readonly object _gate = new object();
            private readonly string _path;
            private readonly ManualLogSource _log;
            private bool _writeFailureReported;

            public RuntimeProgressRecorder(string path, ManualLogSource log)
            {
                _path = path;
                _log = log;
            }

            public bool Record(string kind, string text, string context, string location)
            {
                if (_path==null) return false;
                if (kind != "dialogue" && kind != "menu" && kind != "ui" && kind != "script")
                {
                    return false;
                }

                var canonical = TextIdentity.Canonicalize(text);
                var normalizedContext = NormalizeField(context, 2048);
                var normalizedLocation = NormalizeLocationField(location, 512);
                if (canonical.Length == 0
                    || canonical.Length > MaximumRuntimeMissTextLength
                    || canonical.IndexOf('\0') >= 0
                    || normalizedContext == null
                    || normalizedLocation == null)
                {
                    return false;
                }

                var encodedText = Convert.ToBase64String(Encoding.UTF8.GetBytes(canonical));
                var encodedContext = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(normalizedContext));
                var encodedLocation = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(normalizedLocation));
                var serializedLine = string.Join(
                    "\t",
                    new[] { "v1", kind, encodedText, encodedContext, encodedLocation }) + "\n";
                var serializedBytes = Encoding.UTF8.GetByteCount(serializedLine);

                lock (_gate)
                {
                    try
                    {
                        var directory = Path.GetDirectoryName(_path);
                        if (!string.IsNullOrEmpty(directory))
                        {
                            Directory.CreateDirectory(directory);
                        }

                        var currentSize = File.Exists(_path)
                            ? new FileInfo(_path).Length
                            : 0L;
                        var mode = currentSize + serializedBytes >= MaximumRuntimeProgressFileBytes
                            ? FileMode.Create
                            : FileMode.Append;
                        using (var stream = new FileStream(
                            _path,
                            mode,
                            FileAccess.Write,
                            FileShare.Read))
                        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                        {
                            writer.Write(serializedLine);
                        }
                        return true;
                    }
                    catch (Exception exception)
                    {
                        if (!_writeFailureReported)
                        {
                            _writeFailureReported = true;
                            _log.LogWarning(
                                "EN-CN Live Translator: cannot write runtime-progress.tsv: "
                                + exception.Message);
                        }
                        return false;
                    }
                }
            }

            private static string NormalizeField(string value, int maximumLength)
            {
                var normalized = (value ?? string.Empty)
                    .Replace("\r\n", "\n")
                    .Replace("\r", "\n")
                    .Trim();
                return normalized.Length <= maximumLength && normalized.IndexOf('\0') < 0
                    ? normalized
                    : null;
            }

            private static string NormalizeLocationField(string value, int maximumLength)
            {
                var normalized = NormalizeField(value, maximumLength);
                if (string.IsNullOrEmpty(normalized))
                {
                    return null;
                }

                foreach (var character in normalized)
                {
                    if (char.IsControl(character))
                    {
                        return null;
                    }
                }
                return normalized;
            }
        }

        private sealed class RuntimeMissRecorder
        {
            private const int MaximumUniqueEntries = 100000;
            private const int MaximumSerializedLineLength = 300000;

            private readonly object _gate = new object();
            private readonly string _path;
            private readonly ManualLogSource _log;
            private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.Ordinal);
            private bool _writeFailureReported;

            public RuntimeMissRecorder(string path, ManualLogSource log)
            {
                _path = path;
                _log = log;
                LoadExistingEntries();
            }

            public void Record(string kind, string text, string source)
            {
                if (_path==null) return;
                if (string.IsNullOrEmpty(kind)
                    || string.IsNullOrEmpty(text)
                    || string.IsNullOrEmpty(source))
                {
                    return;
                }

                var canonical = TextIdentity.Canonicalize(text);
                if (canonical.Length == 0 || canonical.Length > MaximumRuntimeMissTextLength)
                {
                    return;
                }

                var cleanSource = source.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                var key = MakeKey(kind, canonical);
                lock (_gate)
                {
                    if (_seen.Contains(key) || _seen.Count >= MaximumUniqueEntries)
                    {
                        return;
                    }
                    _seen.Add(key);

                    try
                    {
                        var directory = Path.GetDirectoryName(_path);
                        if (!string.IsNullOrEmpty(directory))
                        {
                            Directory.CreateDirectory(directory);
                        }

                        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
                        using (var stream = new FileStream(
                            _path,
                            FileMode.Append,
                            FileAccess.Write,
                            FileShare.Read))
                        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                        {
                            writer.Write(kind);
                            writer.Write('\t');
                            writer.Write(encoded);
                            writer.Write('\t');
                            writer.Write(cleanSource);
                            writer.Write('\n');
                        }
                    }
                    catch (Exception exception)
                    {
                        _seen.Remove(key);
                        if (!_writeFailureReported)
                        {
                            _writeFailureReported = true;
                            _log.LogWarning(
                                "EN-CN Live Translator: cannot write runtime-misses.tsv: "
                                + exception.Message);
                        }
                    }
                }
            }

            private void LoadExistingEntries()
            {
                if (string.IsNullOrEmpty(_path) || !File.Exists(_path))
                {
                    return;
                }

                try
                {
                    using (var stream = new FileStream(
                        _path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    {
                        string line;
                        while (_seen.Count < MaximumUniqueEntries
                               && (line = reader.ReadLine()) != null)
                        {
                            if (line.Length == 0 || line.Length > MaximumSerializedLineLength)
                            {
                                continue;
                            }

                            var firstTab = line.IndexOf('\t');
                            if (firstTab <= 0 || firstTab > 64)
                            {
                                continue;
                            }

                            var secondTab = line.IndexOf('\t', firstTab + 1);
                            var encodedLength = (secondTab >= 0 ? secondTab : line.Length) - firstTab - 1;
                            if (encodedLength <= 0)
                            {
                                continue;
                            }

                            try
                            {
                                var kind = line.Substring(0, firstTab);
                                var encoded = line.Substring(firstTab + 1, encodedLength);
                                var text = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                                var canonical = TextIdentity.Canonicalize(text);
                                if (canonical.Length == 0
                                    || canonical.Length > MaximumRuntimeMissTextLength)
                                {
                                    continue;
                                }

                                _seen.Add(MakeKey(kind, canonical));
                            }
                            catch (FormatException)
                            {
                                // Ignore a malformed or partially-written row.
                            }
                            catch (ArgumentException)
                            {
                                // Ignore invalid text data without disabling the bridge.
                            }
                        }
                    }
                }
                catch (Exception exception)
                {
                    _log.LogWarning(
                        "EN-CN Live Translator: cannot preload runtime-misses.tsv: "
                        + exception.Message);
                }
            }

            private static string MakeKey(string kind, string canonical)
            {
                // Source location remains in the file for diagnostics, while
                // de-duplication is based on what would actually be translated.
                return kind + "\u001e" + canonical;
            }
        }
    }
}
