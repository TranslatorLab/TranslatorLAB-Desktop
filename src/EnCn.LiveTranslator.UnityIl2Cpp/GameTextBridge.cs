using System.Globalization;
using System.Text.RegularExpressions;
using static EnCn.LiveTranslator.UnityIl2Cpp.Il2Cpp;
using Message = EnCn.LiveTranslator.UnityIl2Cpp.TranslationLink.Message;

namespace EnCn.LiveTranslator.UnityIl2Cpp;

internal sealed unsafe class GameTextBridge : IDisposable
{
    private const string Core = "UnityEngine.CoreModule.dll";
    private const string TextMeshPro = "Unity.TextMeshPro.dll";
    private const int MaxBindings = 256;
    private static readonly Regex RichText = new("</?[A-Za-z][^<>\\r\\n]*>", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly nint _alive, _find, _id, _name, _transform, _parent, _enabled, _canvas, _renderer, _cull, _getColor;
    private readonly nint _component, _groupType, _alpha, _ignoreParent, _writerType, _writerIsWriting, _writerWaiting;
    private readonly nint _visibleCharacters, _characterCount, _textInfo, _setLegacyFont;
    private readonly TextControl _tmp, _legacy;
    private readonly LegacyFont _legacyFont;
    private readonly TmpFallback _fallback;
    private readonly TranslationLink _link;
    private readonly Dictionary<int, Binding> _bindings = new();
    private readonly Dictionary<string, Binding> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<int> _visible = new();
    private readonly List<Binding> _ready = new();
    private TranslationLink.Connection? _connection;
    private long _requestId;

    private sealed record TextControl(nint Type, nint GetText, nint SetText, nint GetFont, bool IsTmp)
    {
        internal static TextControl Create(nint type, nint cls, bool tmp) => new(BoxedType(type),
            Method(cls, "get_text"), Method(cls, "set_text", 1), Method(cls, "get_font"), tmp);
    }

    private sealed class Binding(int objectId, nuint handle, TextControl control, string text, string context, string kind)
    {
        internal readonly int Id = objectId;
        internal readonly nuint Handle = handle;
        internal readonly string Original = text;
        internal readonly string Context = context;
        internal readonly string Kind = kind;
        internal readonly TextControl Control = control;
        internal nuint OriginalFont;
        internal nint ReplacedFont;
        internal string? RequestId;
        internal string? Translation;
        internal long RetryAt;
    }

    internal GameTextBridge(int port)
    {
        var obj = Class(Core, "UnityEngine", "Object");
        _alive = Method(obj, "op_Implicit", 1);
        _find = Method(obj, "FindObjectsByType", 3);
        _id = Method(obj, "GetInstanceID");
        _name = Method(obj, "get_name");
        var component = Class(Core, "UnityEngine", "Component");
        _transform = Method(component, "get_transform");
        _component = Method(component, "GetComponent", 1);
        var writer = Class("Fungus.dll", "Fungus", "Writer");
        _writerType = BoxedType(writer);
        _writerIsWriting = Method(writer, "get_IsWriting");
        _writerWaiting = Method(writer, "get_IsWaitingForInput");
        _parent = Method(Class(Core, "UnityEngine", "Transform"), "get_parent");
        _enabled = Method(Class(Core, "UnityEngine", "Behaviour"), "get_isActiveAndEnabled");
        var tmp = Class(TextMeshPro, "TMPro", "TMP_Text");
        var ui = Class(TextMeshPro, "TMPro", "TextMeshProUGUI");
        _tmp = TextControl.Create(ui, tmp, true);
        var legacy = Class("UnityEngine.UI.dll", "UnityEngine.UI", "Text");
        _legacy = TextControl.Create(legacy, legacy, false);
        _setLegacyFont = Method(legacy, "set_font", 1);
        _visibleCharacters = Method(tmp, "get_maxVisibleCharacters");
        _textInfo = Method(tmp, "get_textInfo");
        _characterCount = Field(Class(TextMeshPro, "TMPro", "TMP_TextInfo"), "characterCount");
        var graphic = Class("UnityEngine.UI.dll", "UnityEngine.UI", "Graphic");
        _canvas = Method(graphic, "get_canvas");
        _renderer = Method(graphic, "get_canvasRenderer");
        _getColor = Method(graphic, "get_color");
        var group = Class("UnityEngine.UIModule.dll", "UnityEngine", "CanvasGroup");
        _groupType = BoxedType(group);
        _alpha = Method(group, "get_alpha");
        _ignoreParent = Method(group, "get_ignoreParentGroups");
        var canvasRenderer = Class("UnityEngine.UIModule.dll", "UnityEngine", "CanvasRenderer");
        _cull = Method(canvasRenderer, "get_cull");

        _fallback = new TmpFallback(Class(TextMeshPro, "TMPro", "TMP_FontAsset"),
            Class(TextMeshPro, "TMPro", "TMP_Settings"));
        _legacyFont = new LegacyFont();
        _link = new TranslationLink(port);
    }

    internal void Update()
    {
        var connection = _link.Current;
        if (connection != _connection)
        {
            RestoreAll();
            _connection = connection;
        }
        if (connection is null) return;

        _visible.Clear();
        _ready.Clear();
        var now = Environment.TickCount64;
        Scan(_legacy, now);
        Scan(_tmp, now);
        foreach (var binding in _bindings.Values.ToArray())
            if (!_visible.Contains(binding.Id)) Forget(binding, restore: true);

        for (var count = 0; count < 64 && connection.Incoming.Reader.TryRead(out var reply); count++)
        {
            if (reply.Type == "bridge_reset")
            {
                RestoreAll();
                return;
            }
            Apply(connection, reply, now);
        }

        // Dialogue and choices take precedence over persistent HUD labels.
        foreach (var binding in _ready.OrderBy(item => item.Kind == "ui"))
        {
            if (_pending.Count >= 96) break;
            var request = (++_requestId).ToString(CultureInfo.InvariantCulture);
            if (!connection.Outgoing.Writer.TryWrite(new("lookup", request, binding.Kind, binding.Original, binding.Context)))
                break;
            binding.RequestId = request;
            _pending.Add(request, binding);
        }
    }

    private void Scan(TextControl control, long now)
    {
        var mode = 0; // Exclude inactive objects, skip sorting.
        var array = Invoke(_find, args: [control.Type, (nint)(&mode), (nint)(&mode)]);
        if (array == 0) return;
        var arrayHandle = Hold(array);
        try
        {
            foreach (var element in Objects(array))
            {
                if (!IsVisible(element)) continue;
                var id = Int32(Invoke(_id, element));
                var text = GetText(element, control);
                _bindings.TryGetValue(id, out var binding);
                if (binding is not null && il2cpp_gchandle_get_target(binding.Handle) == element
                    && (text == binding.Original || text == binding.Translation))
                {
                    _visible.Add(id);
                    if (binding.Translation == text) continue;
                    if (binding.RequestId is null && now >= binding.RetryAt && IsFullyRevealed(element, control, binding.Kind))
                        _ready.Add(binding);
                    continue;
                }

                if (binding is not null) Forget(binding, restore: true);
                if (_bindings.Count >= MaxBindings || !CanTranslate(text)) continue;
                var path = GetPath(element);
                if (path.Length == 0) continue;
                var kind = Classify(path);
                if (!IsFullyRevealed(element, control, kind) || kind == "dialogue"
                    && text.StartsWith("Story textfff", StringComparison.Ordinal)) continue;
                binding = new Binding(id, Weak(element), control, text, "unity:mode-life:" + path, kind);
                _bindings.Add(id, binding);
                _visible.Add(id);
                _ready.Add(binding);
            }
        }
        finally { il2cpp_gchandle_free(arrayHandle); }
    }

    private void Apply(TranslationLink.Connection connection, Message reply, long now)
    {
        if (reply.Id is null || !_pending.Remove(reply.Id, out var binding)) return;
        binding.RequestId = null;
        binding.RetryAt = now + 15_000;
        if (reply.Type != "translation" || reply.Text != binding.Original || reply.Context != binding.Context
            || reply.Kind != binding.Kind || reply.Translation is not { Length: > 0 and <= 16000 } translation
            || !RichText.Matches(binding.Original).Select(match => match.Value)
                .SequenceEqual(RichText.Matches(translation).Select(match => match.Value))) return;

        var element = il2cpp_gchandle_get_target(binding.Handle);
        var control = binding.Control;
        if (!IsVisible(element) || GetText(element, control) != binding.Original
            || !IsFullyRevealed(element, control, binding.Kind)) return;
        if (binding.Context != "unity:mode-life:" + GetPath(element))
        {
            Forget(binding, restore: false);
            return;
        }
        var originalFont = Invoke(control.GetFont, element);
        if (control.IsTmp) _fallback.Prepare(translation, originalFont);
        else
        {
            var replacement = _legacyFont.Find(originalFont, RichText.Replace(translation, ""));
            if (replacement == 0) return;
            if (replacement != originalFont)
            {
                binding.OriginalFont = originalFont == 0 ? 0 : Hold(originalFont);
                binding.ReplacedFont = replacement;
                Invoke(_setLegacyFont, element, [replacement]);
            }
        }
        SetText(element, control, translation);
        if (GetText(element, control) != translation) return;
        binding.Translation = translation;
        connection.Outgoing.Writer.TryWrite(new("translation_applied", reply.Id, binding.Kind,
            binding.Original, binding.Context, Status: "applied"));
    }

    private bool IsVisible(nint element)
    {
        if (element == 0 || !Boolean(Invoke(_enabled, element))) return false;
        var canvas = Invoke(_canvas, element);
        if (canvas == 0 || !Boolean(Invoke(_enabled, canvas))) return false;
        var renderer = Invoke(_renderer, element);
        if (renderer == 0 || Boolean(Invoke(_cull, renderer))
            || Single(Invoke(il2cpp_object_get_virtual_method(element, _getColor), element), 3) <= 0.01f) return false;

        var alpha = 1f;
        for (var node = Invoke(_transform, element); node != 0; node = Invoke(_parent, node))
        {
            var group = Invoke(_component, node, [_groupType]);
            if (group == 0 || !Boolean(Invoke(_enabled, group))) continue;
            alpha *= Single(Invoke(_alpha, group));
            if (alpha <= 0.01f) return false;
            if (Boolean(Invoke(_ignoreParent, group))) break;
        }
        return true;
    }

    private bool IsFullyRevealed(nint element, TextControl control, string kind)
    {
        if (!control.IsTmp)
        {
            if (kind != "dialogue") return true;
            for (var node = Invoke(_transform, element); node != 0; node = Invoke(_parent, node))
            {
                var writer = Invoke(_component, node, [_writerType]);
                if (writer != 0) return Boolean(Invoke(_writerWaiting, writer)) || !Boolean(Invoke(_writerIsWriting, writer));
            }
            return true;
        }
        var max = Int32(Invoke(_visibleCharacters, element));
        if (max == int.MaxValue) return true;
        var info = Invoke(_textInfo, element);
        var count = info == 0 ? 0 : ReadIntField(info, _characterCount);
        return count > 0 && max >= count;
    }

    private string GetPath(nint element)
    {
        var names = new List<string>();
        for (var node = Invoke(_transform, element); node != 0 && names.Count < 12; node = Invoke(_parent, node))
            names.Add(ReadString(Invoke(_name, node), 100));
        names.Reverse();
        return string.Join('/', names);
    }

    private static string Classify(string path)
    {
        if (path.Contains("/MenuDialog/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Choice", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Actions/Dialogue/", StringComparison.OrdinalIgnoreCase)) return "menu";
        if (path.EndsWith("/StoryText", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/DialogueText", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/CanvasStart/LastText/", StringComparison.OrdinalIgnoreCase)) return "dialogue";
        return "ui";
    }

    private static bool CanTranslate(string text) =>
        text.Length is >= 2 and <= 8000 && !text.Contains('\0') && RichText.Replace(text, "").Any(char.IsLetter);

    private static string GetText(nint element, TextControl control) =>
        ReadString(Invoke(il2cpp_object_get_virtual_method(element, control.GetText), element), 16000);

    private static void SetText(nint element, TextControl control, string value) =>
        Invoke(il2cpp_object_get_virtual_method(element, control.SetText), element, [String(value)]);

    private void Forget(Binding binding, bool restore)
    {
        _bindings.Remove(binding.Id);
        if (binding.RequestId is not null) _pending.Remove(binding.RequestId);
        try
        {
            var element = il2cpp_gchandle_get_target(binding.Handle);
            if (!restore || element == 0 || !Boolean(Invoke(_alive, args: [element]))) return;
            if (binding.Translation is not null && GetText(element, binding.Control) == binding.Translation)
                SetText(element, binding.Control, binding.Original);
            if (binding.ReplacedFont != 0 && Invoke(binding.Control.GetFont, element) == binding.ReplacedFont)
                Invoke(_setLegacyFont, element, [binding.OriginalFont == 0 ? 0 : il2cpp_gchandle_get_target(binding.OriginalFont)]);
        }
        finally
        {
            if (binding.OriginalFont != 0) il2cpp_gchandle_free(binding.OriginalFont);
            il2cpp_gchandle_free(binding.Handle);
        }
    }

    private void RestoreAll()
    {
        foreach (var binding in _bindings.Values.ToArray()) Forget(binding, restore: true);
        _fallback.Reset();
    }

    public void Dispose()
    {
        _link.Dispose();
        RestoreAll();
    }
}
