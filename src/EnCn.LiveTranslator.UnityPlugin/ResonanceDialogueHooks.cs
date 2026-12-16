using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using System.IO;
using BepInEx.Logging;
using HarmonyLib;
using EnCn.LiveTranslator.Shared;

namespace EnCn.LiveTranslator.UnityPlugin
{
    // The game-specific boundary is gated by the inspected assembly, not its title.
    internal sealed class ResonanceDialogueHooks : IDisposable
    {
        internal const string AssemblySha256 = "96572e05da9e23daee3a6f24eae927e962fa5e1e8fdc28d399ed59932e061157";
        private static ResonanceDialogueHooks _active;
        private readonly Harmony _harmony = new Harmony("com.encn.livetranslator.unity.resonance038");
        private readonly CacheStore _cache;
        private readonly NetworkBridge _network;
        private readonly ManualLogSource _log;
        private readonly Func<string, bool> _isSource;
        private Type _managerType;
        private MethodInfo _showLine;
        private bool _attempted, _installed, _replaying;
        private bool? _lastSkipping;
        private WeakReference _textContainer;
        private WeakReference _controller;
        private PendingLine _currentLine;
        private PendingLine _pending;
        private RouteState _route;
        private long _sequence;
        private DateTime _nextRefresh;

        internal ResonanceDialogueHooks(CacheStore cache, NetworkBridge network, ManualLogSource log, Func<string, bool> isSource)
        { _cache = cache; _network = network; _log = log; _isSource = isSource; _active = this; }

        internal void Install()
        {
            if (_attempted) return;
            var uiType = UnityLiveTranslatorPlugin.FindRuntimeType("DialogueUIController");
            var manager = UnityLiveTranslatorPlugin.FindRuntimeType("DialogueManager");
            if (uiType == null || manager == null) return;
            _attempted = true;
            try
            {
                using (var input = File.OpenRead(uiType.Assembly.Location))
                using (var sha = SHA256.Create())
                    if (BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant() != AssemblySha256) return;
                _managerType = manager;
                _showLine = uiType.GetMethod("HandleDialogueLineRequested", BindingFlags.Instance | BindingFlags.NonPublic);
                if (_showLine == null || _showLine.GetParameters().Length != 3
                    || _showLine.GetParameters()[1].ParameterType != typeof(string)
                    || manager.GetField("_scriptLines", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType != typeof(string[])) return;
                _harmony.Patch(_showLine, prefix: new HarmonyMethod(typeof(ResonanceDialogueHooks).GetMethod(nameof(LinePrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                _installed = true;
                _network.Send(new WireMessage { Type = "bridge_status", Id = "resonance", Kind = "status",
                    Text = "Resonance 0.38 整句文字桥已接入：打字前查译文、当前脚本预读及快进撤销。" });
            }
            catch (Exception error) { _log.LogWarning("Resonance 剧情接入失败：" + error.Message); }
        }

        internal bool IsTypewriterElement(object element)
        {
            var container = _textContainer?.Target;
            if (container == null) return false;
            for (var depth = 0; element != null && depth < 64; depth++, element = UiToolkitTextAdapter.Read(element, "parent"))
                if (ReferenceEquals(element, container)) return true;
            return false;
        }

        private static void LinePrefix(object __instance, object[] __args)
        {
            try { _active?.ObserveLine(__instance, __args); }
            catch (Exception error) { _active?._log.LogWarning("Resonance 整句捕获失败：" + error.Message); }
        }

        private void ObserveLine(object controller, object[] args)
        {
            var container = Field(controller, "_textContainer");
            if (container != null) _textContainer = new WeakReference(container);
            _controller = new WeakReference(controller);
            if (_replaying) return;
            _pending = null; _route = null; _currentLine = null;
            var text = args[1] as string;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 8000 || !_isSource(text)) return;
            var manager = Manager;
            var script = Field(manager, "_currentScript");
            var index = Field(manager, "_currentLineIndex") as int?;
            var scriptName = Convert.ToString(UiToolkitTextAdapter.Read(script, "name")) ?? "runtime";
            if (scriptName.Length > 80) scriptName = scriptName.Substring(0, 80);
            var context = "Resonance.Dialogue:" + scriptName;
            var node = "resonance:" + scriptName + ":" + (index ?? -1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var character = args[0];
            var anchor = new WireMessage { Type = "capture", Id = "resonance-" + (++_sequence).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Kind = "dialogue", Text = text, Context = context, NodeId = node, BranchPath = "resonance:" + scriptName,
                RouteAnchor = index.HasValue && index.Value >= 0 && script != null,
                SpeakerKey = Convert.ToString(Field(character, "characterID")), SpeakerDisplay = Convert.ToString(UiToolkitTextAdapter.Read(character, "DisplayName")) };
            _network.Send(anchor);
            var pending = new PendingLine { Controller = new WeakReference(controller), Script = new WeakReference(script ?? controller),
                Index = index ?? -1, Source = text, Context = context, Character = new WeakReference(character ?? controller),
                HasCharacter = character != null, Thought = args[2] as bool? ?? false, Anchor = anchor };
            _currentLine = pending;
            if (_cache.TryGet("dialogue", context, text, out var translated) && !string.IsNullOrEmpty(translated)) args[1] = translated;
            else _pending = pending;
            BuildRoute(pending);
        }

        private void BuildRoute(PendingLine pending)
        {
            var manager = Manager;
            var lines = Field(manager, "_scriptLines") as string[];
            if (!pending.Anchor.RouteAnchor || !Current(pending) || lines == null || lines.Length > 100000 || IsSkipping(pending.Controller.Target)) return;
            _route = new RouteState { Pending = pending, Cursor = Guid.NewGuid().ToString("N"),
                Reader = new ResonanceScriptRoute(lines, pending.Index, Keys(Field(manager, "_characterMap")),
                    Keys(Field(manager, "_exactCommands")), Keys(Field(manager, "_prefixCommands"))) };
            SendPage(_route, "");
        }

        internal void Refresh()
        {
            if (!_installed || DateTime.UtcNow < _nextRefresh) return;
            _nextRefresh = DateTime.UtcNow.AddMilliseconds(100);
            try
            {
                var controller = _controller?.Target;
                var skipping = controller != null && IsSkipping(controller);
                if (_lastSkipping != skipping)
                {
                    var wasSkipping = _lastSkipping == true;
                    _lastSkipping = skipping;
                    _network.Send(new WireMessage { Type = "playback_state", Version = 1, Id = "resonance-skip", IsSkipping = skipping });
                    if (skipping) _route = null;
                    else if (wasSkipping && _currentLine != null && Current(_currentLine))
                    {
                        ReissueAnchor(_currentLine);
                        BuildRoute(_currentLine);
                    }
                }
                if (_pending == null || skipping) return;
                var pending = _pending;
                if (!Current(pending) || !Equals(Field(pending.Controller.Target, "_fullLineText"), pending.Source)) { _pending = null; return; }
                if (!_cache.TryGet("dialogue", pending.Context, pending.Source, out var translation) || string.IsNullOrEmpty(translation)) return;
                _pending = null; _replaying = true;
                try { _showLine.Invoke(pending.Controller.Target, new object[] { pending.HasCharacter ? pending.Character.Target : null, translation, pending.Thought }); }
                finally { _replaying = false; }
            }
            catch (Exception error) { _pending = null; _log.LogWarning("Resonance 译文回填失败：" + error.Message); }
        }

        internal void Receive(WireMessage message)
        {
            if (message.Type == "bridge_reset")
            {
                _lastSkipping = null;
                _route = null;
                if (_currentLine != null && Current(_currentLine))
                { ReissueAnchor(_currentLine); BuildRoute(_currentLine); }
                return;
            }
            if (message.Type != "prediction_continue" || message.Version != 1 || _route == null || !Current(_route.Pending)
                || IsSkipping(_route.Pending.Controller.Target) || message.AnchorId != _route.Pending.Anchor.Id
                || message.Cursor != _route.Cursor || string.IsNullOrEmpty(message.Id) || message.Id.Length > 128) return;
            if (_route.LastRequest == message.Id) { if (_route.LastPage != null) _network.Send(_route.LastPage); return; }
            if (!_route.Reader.CanContinue || _route.Page >= 512) return;
            _route.Page++; SendPage(_route, message.Id);
        }

        private void SendPage(RouteState state, string requestId)
        {
            var anchor = state.Pending.Anchor;
            var page = new WireMessage { Type = "prediction", Version = 1, AnchorId = anchor.Id, AnchorKind = anchor.Kind,
                AnchorText = anchor.Text, AnchorContext = anchor.Context, AnchorLocation = anchor.NodeId, Page = state.Page,
                RequestId = requestId.Length == 0 ? null : requestId, Entries = new List<WireRouteEntry>() };
            // Account for JSON escaping and repeated metadata, not just source text.
            // A rejected last entry remains at the cursor for the next page.
            page.Cursor = state.Cursor; page.Truncated = true; page.Reason = "branch_or_state_command";
            state.Reader.ReadPage(admit: line =>
            {
                page.Entries.Add(new WireRouteEntry { Kind = "dialogue", Text = line.Text,
                    Context = anchor.Context, NodeId = anchor.BranchPath + ":" + line.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    BranchPath = anchor.BranchPath, SpeakerKey = line.Speaker, SpeakerDisplay = line.Speaker, Confidence = "static" });
                if (JsonCodec.Serialize(page).Length <= 58000) return true;
                page.Entries.RemoveAt(page.Entries.Count - 1); return false;
            });
            page.Cursor = state.Reader.CanContinue ? state.Cursor : null;
            page.Truncated = state.Reader.CanContinue; page.Reason = state.Reader.Reason;
            state.LastRequest = requestId; state.LastPage = page; _network.Send(page);
        }

        private void ReissueAnchor(PendingLine pending)
        {
            var previous = pending.Anchor;
            pending.Anchor = new WireMessage { Type = "capture", Id = "resonance-" + (++_sequence).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Kind = previous.Kind, Text = previous.Text, Context = previous.Context, NodeId = previous.NodeId,
                BranchPath = previous.BranchPath, RouteAnchor = previous.RouteAnchor,
                SpeakerKey = previous.SpeakerKey, SpeakerDisplay = previous.SpeakerDisplay };
            _network.Send(pending.Anchor);
        }

        private bool Current(PendingLine pending) => pending.Controller.IsAlive && pending.Script.IsAlive
            && ReferenceEquals(pending.Controller.Target, _controller?.Target)
            && !Equals(UiToolkitTextAdapter.Read(pending.Controller.Target, "isActiveAndEnabled"), false)
            && ReferenceEquals(Field(Manager, "_currentScript"), pending.Script.Target)
            && Equals(Field(Manager, "_currentLineIndex"), pending.Index);
        private object Manager => _managerType?.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public)?.GetValue(null, null);
        private static bool IsSkipping(object controller) => Equals(Field(controller, "_isSkipping"), true);
        private static object Field(object target, string name) => target?.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(target);
        private static List<string> Keys(object dictionary)
        {
            var result = new List<string>();
            if (dictionary is IDictionary entries)
                foreach (var key in entries.Keys) if (key is string name && name.Length < 128 && result.Count < 512) result.Add(name);
            return result;
        }
        public void Dispose() { _harmony.UnpatchSelf(); _route = null; _pending = null; _currentLine = null; if (ReferenceEquals(_active, this)) _active = null; }
        private sealed class PendingLine
        {
            internal WeakReference Controller, Script, Character;
            internal int Index;
            internal string Source, Context;
            internal bool HasCharacter, Thought;
            internal WireMessage Anchor;
        }
        private sealed class RouteState
        {
            internal PendingLine Pending;
            internal ResonanceScriptRoute Reader;
            internal string Cursor, LastRequest;
            internal WireMessage LastPage;
            internal int Page;
        }
    }
}
