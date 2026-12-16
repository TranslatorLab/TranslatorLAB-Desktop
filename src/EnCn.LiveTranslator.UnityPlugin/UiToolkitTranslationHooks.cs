using System;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace EnCn.LiveTranslator.UnityPlugin
{
    internal sealed class UiToolkitTranslationHooks : IDisposable
    {
        private static UiToolkitTranslationHooks _active;
        private readonly Harmony _harmony = new Harmony("com.encn.livetranslator.unity.uitoolkit");
        private readonly ManualLogSource _log;
        private readonly UiToolkitTextAdapter _adapter;
        private readonly NetworkBridge _network;
        private bool _installed, _attempted;
        private DateTime _nextRefresh;

        internal UiToolkitTranslationHooks(CacheStore cache, FontFallback font, NetworkBridge network,
            ManualLogSource log, Func<string, bool> isSource, Func<object, bool> excluded)
        {
            _network = network; _log = log; _active = this;
            _adapter = new UiToolkitTextAdapter((kind, text) => cache.TryGet(kind, "Unity.UI Toolkit", text, out var translation) ? translation : null,
                isSource, font.ApplyToolkit, (kind, text, node) => network.Send(new WireMessage {
                    Type = "capture", Id = node, Kind = kind, Text = text, Context = "Unity.UI Toolkit", NodeId = node }), excluded);
        }

        internal void Install()
        {
            if (_installed || _attempted) return;
            var type = UnityLiveTranslatorPlugin.FindRuntimeType("UnityEngine.UIElements.TextElement");
            if (type == null) return;
            _attempted = true;
            try
            {
                // Both text= and SetValueWithoutNotify reach this boundary. It also
                // covers UXML-created labels and buttons without touching text inputs.
                var setter = type.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name.EndsWith(".SetValueWithoutNotify", StringComparison.Ordinal)
                        && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string));
                setter = setter ?? type.GetProperty("text")?.GetSetMethod(true);
                if (setter == null) throw new MissingMethodException(type.FullName, "SetValueWithoutNotify");
                _harmony.Patch(setter, prefix: new HarmonyMethod(typeof(UiToolkitTranslationHooks).GetMethod(nameof(TextPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                var attach = type.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name == "OnAttachToPanel" && m.GetParameters().Length == 1);
                if (attach != null) _harmony.Patch(attach, postfix: new HarmonyMethod(typeof(UiToolkitTranslationHooks).GetMethod(nameof(AttachPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                _installed = true;
                _network.Send(new WireMessage { Type = "bridge_status", Id = "uitk", Kind = "status",
                    Text = "Unity UI Toolkit 文字桥已接入：菜单、选项、动态标签及中文字体。" });
            }
            catch (Exception error) { _log.LogWarning("UI Toolkit 接入失败：" + error.Message); }
        }

        internal void Refresh()
        {
            if (!_installed || DateTime.UtcNow < _nextRefresh) return;
            _nextRefresh = DateTime.UtcNow.AddMilliseconds(100);
            try { _adapter.Refresh(); }
            catch (Exception error) { _log.LogWarning("UI Toolkit 回填失败：" + error.Message); }
        }

        private static void TextPrefix(object __instance, ref string __0)
        {
            try { _active?._adapter.Observe(__instance, ref __0); }
            catch (Exception error) { _active?._log.LogWarning("UI Toolkit 捕获失败：" + error.Message); }
        }
        private static void AttachPostfix(object __instance)
        {
            try { _active?._adapter.Attached(__instance); }
            catch (Exception error) { _active?._log.LogWarning("UI Toolkit 字体准备失败：" + error.Message); }
        }
        public void Dispose() { _harmony.UnpatchSelf(); if (ReferenceEquals(_active, this)) _active = null; }
    }
}
