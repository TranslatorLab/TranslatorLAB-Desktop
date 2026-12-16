#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace EnCn.LiveTranslator.UnityPlugin
{
    // UI Toolkit elements are managed objects, not UnityEngine.Object components.
    // Retain only observed elements through weak references, never scan a scene.
    internal sealed class UiToolkitTextAdapter
    {
        internal const int MaximumBindings = 2048;
        private readonly ConditionalWeakTable<object, Binding> _bindings = new ConditionalWeakTable<object, Binding>();
        private readonly List<WeakReference> _observed = new List<WeakReference>();
        private readonly Func<string, string, string> _lookup;
        private readonly Func<string, bool> _isSource;
        private readonly Action<object, string> _font;
        private readonly Action<string, string, string> _capture;
        private readonly Func<object, bool> _excluded;
        private readonly Func<DateTime> _now;
        private long _nextId;
        private bool _writing;

        internal UiToolkitTextAdapter(Func<string, string> lookup, Func<string, bool> isSource,
            Action<object, string> font, Action<string, string, string> capture,
            Func<object, bool> excluded = null, Func<DateTime> now = null)
            : this((kind, text) => lookup(text), isSource, font, capture, excluded, now) { }

        internal UiToolkitTextAdapter(Func<string, string, string> lookup, Func<string, bool> isSource,
            Action<object, string> font, Action<string, string, string> capture,
            Func<object, bool> excluded = null, Func<DateTime> now = null)
        {
            _lookup = lookup; _isSource = isSource; _font = font; _capture = capture;
            _excluded = excluded; _now = now ?? (() => DateTime.UtcNow);
        }

        internal void Observe(object element, ref string text)
        {
            if (_writing || element == null || IsEditable(element)) return;
            if (_excluded?.Invoke(element) == true) { _font(element, text); return; }
            if (string.IsNullOrWhiteSpace(text)) { _bindings.Remove(element); return; }
            if (text.Length > 50000) return;
            Binding binding;
            if (_bindings.TryGetValue(element, out binding) && text == binding.Display)
            {
                _font(element, text);
                return;
            }
            if (!_isSource(text)) { _bindings.Remove(element); _font(element, text); return; }
            if (binding == null)
            {
                Prune();
                binding = new Binding { Node = "uitk:" + (++_nextId).ToString(System.Globalization.CultureInfo.InvariantCulture) };
                _bindings.Add(element, binding);
                _observed.Add(new WeakReference(element));
            }
            if (binding.Source != text)
            {
                binding.Source = text; binding.Display = text; binding.Reported = false;
                binding.StableAt = _now().AddMilliseconds(180);
            }
            var translated = _lookup(Kind(element), text);
            if (!string.IsNullOrEmpty(translated)) { binding.Display = translated; text = translated; _font(element, text); }
        }

        internal void Attached(object element)
        {
            var text = Read(element, "text") as string;
            if (text == null) return;
            var original = text;
            Observe(element, ref text);
            _font(element, text);
            if (text != original) WriteText(element, text);
        }

        internal void Refresh()
        {
            for (var index = _observed.Count - 1; index >= 0; index--)
            {
                var element = _observed[index].Target;
                Binding binding;
                if (element == null || !_bindings.TryGetValue(element, out binding)) { _observed.RemoveAt(index); continue; }
                if (Read(element, "panel") == null || !Visible(element)) continue;
                if (IsEditable(element) || _excluded?.Invoke(element) == true) { _bindings.Remove(element); continue; }
                var current = Read(element, "text") as string;
                if (current != binding.Source && current != binding.Display) { _bindings.Remove(element); continue; }
                if (_now() < binding.StableAt) continue;
                if (!binding.Reported)
                {
                    binding.Reported = true;
                    _capture(Kind(element), binding.Source, binding.Node);
                }
                var translation = _lookup(Kind(element), binding.Source);
                if (!string.IsNullOrEmpty(translation) && current != translation)
                {
                    binding.Display = translation;
                    WriteText(element, translation);
                    _font(element, translation);
                }
            }
        }

        private void Prune()
        {
            for (var index = _observed.Count - 1; index >= 0; index--)
            {
                var element = _observed[index].Target;
                if (element == null || !_bindings.TryGetValue(element, out _)) _observed.RemoveAt(index);
            }
            while (_observed.Count >= MaximumBindings)
            {
                var oldest = _observed[0].Target;
                if (oldest != null) _bindings.Remove(oldest);
                _observed.RemoveAt(0);
            }
        }

        private void WriteText(object element, string value)
        {
            _writing = true;
            try
            {
                // Do not emit synthetic ChangeEvent callbacks into game logic.
                foreach (var method in element.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                    if (method.Name.EndsWith(".SetValueWithoutNotify", StringComparison.Ordinal)
                        && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == typeof(string))
                    { method.Invoke(element, new object[] { value }); return; }
                element.GetType().GetProperty("text")?.SetValue(element, value, null);
            }
            finally { _writing = false; }
        }

        internal static object Read(object element, string property)
        {
            try { return element?.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public)?.GetValue(element, null); }
            catch { return null; }
        }

        internal static bool IsEditable(object element)
        {
            for (var depth = 0; element != null && depth < 64; depth++, element = Read(element, "parent"))
                for (var type = element.GetType(); type != null; type = type.BaseType)
                    if (type.Name.StartsWith("TextInput", StringComparison.Ordinal) || type.Name == "TextField") return true;
            return false;
        }

        private static bool Visible(object element)
        {
            for (var depth = 0; element != null && depth < 64; depth++, element = Read(element, "parent"))
            {
                var style = Read(element, "resolvedStyle");
                if (Convert.ToString(Read(style, "display")) == "None" || Convert.ToString(Read(style, "visibility")) == "Hidden") return false;
            }
            return true;
        }

        private static string Kind(object element)
        {
            for (var depth = 0; element != null && depth < 64; depth++, element = Read(element, "parent"))
                for (var type = element.GetType(); type != null; type = type.BaseType)
                    if (type.Name == "Button") return "menu";
            return "ui";
        }

        private sealed class Binding
        {
            internal string Source, Display, Node;
            internal DateTime StableAt;
            internal bool Reported;
        }
    }
}
