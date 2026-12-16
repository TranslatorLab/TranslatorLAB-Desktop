using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Logging;
namespace EnCn.LiveTranslator.UnityPlugin
{
    internal sealed class FontFallback
    {
        private readonly string _family;
        private readonly string _targetLanguage;
        private readonly ManualLogSource _log;
        private object _legacyFont;
        private bool _applyFailureReported;
        private bool _toolkitFontFailureReported;
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> _toolkitLegacyAssets =
            new System.Runtime.CompilerServices.ConditionalWeakTable<object, object>();
        private int _toolkitLegacyAssetCount;
        private readonly Dictionary<string, object> _systemFonts = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<object, object> _tmpAssets = new Dictionary<object, object>();
        private readonly Dictionary<object, object> _toolkitAssets = new Dictionary<object, object>();
        private readonly HashSet<string> _fontDiagnostics = new HashSet<string>(StringComparer.Ordinal);
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> _originalLegacyFonts =
            new System.Runtime.CompilerServices.ConditionalWeakTable<object, object>();
        private string[] _installedFamilies;
        private readonly Dictionary<string, object> _compositeFonts = new Dictionary<string, object>(StringComparer.Ordinal);
        private readonly Action<string> _diagnostic;
        private readonly HashSet<int> _missingGlyphs = new HashSet<int>();
        private readonly Dictionary<object, object> _assetAlternates = new Dictionary<object, object>();

        public FontFallback(string family, string targetLanguage, ManualLogSource log, Action<string> diagnostic = null)
        {
            _family = family;
            _targetLanguage = targetLanguage ?? "zh-CN";
            _log = log;
            _diagnostic = diagnostic;
        }

        public void Refresh()
        {
            // Font assets are created for actual rendered characters, never for
            // an assumed Chinese language or by loading every installed font.
            if (_installedFamilies != null) return;
            try
            {
                var type = UnityLiveTranslatorPlugin.FindRuntimeType("UnityEngine.Font");
                if (type == null) return;
                var installed = type.GetMethod("GetOSInstalledFontNames", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null) as string[];
                if (installed == null) return;
                _installedFamilies = UnityFontRouting.CandidateFamilies(
                    Environment.GetEnvironmentVariable("EN_CN_LT_FONT_FAMILIES"), _family, installed);
            }
            catch { ReportFont("unity_font_missing", "windows_font_inventory", true); }
        }

        public void Apply(UnityEngine.Object target)
        {
            if (target == null)
            {
                return;
            }

            string text = null;
            try
            {
                var textProperty = target.GetType().GetProperty(
                    "text",
                    BindingFlags.Instance | BindingFlags.Public);
                text = textProperty != null && textProperty.CanRead
                    ? textProperty.GetValue(target, null) as string
                    : null;
            }
            catch
            {
            }

            Apply(target, text);
        }

        public void Apply(UnityEngine.Object target, string text)
        {
            if (target == null)
            {
                return;
            }

            var targetType = target.GetType();
            var fontProperty = targetType.GetProperty("font", BindingFlags.Instance | BindingFlags.Public);
            if (fontProperty == null || !fontProperty.CanWrite)
            {
                return;
            }

            try
            {
                var currentFont = fontProperty.GetValue(target, null);
                var legacyTextType = UnityLiveTranslatorPlugin.FindRuntimeType("UnityEngine.UI.Text");
                if (legacyTextType != null
                    && legacyTextType.IsInstanceOfType(target))
                {
                    object original;
                    if (!_originalLegacyFonts.TryGetValue(target, out original) && currentFont != null)
                    { original = currentFont; _originalLegacyFonts.Add(target, original); }
                    if (!NeedsFallback(text))
                    {
                        if (original != null && !ReferenceEquals(currentFont, original)) fontProperty.SetValue(target, original, null);
                        return;
                    }
                    var alreadyCovered = original != null;
                    foreach (var point in UnityFontRouting.RequiredCodePoints(text)) alreadyCovered &= HasLegacyGlyph(original, point);
                    if (alreadyCovered)
                    {
                        if (!ReferenceEquals(currentFont, original)) fontProperty.SetValue(target, original, null);
                        return;
                    }
                    var fonts = PrepareFonts(text);
                    if (fonts.Count == 0) return;
                    if (TryExtendLegacyFont(original, fonts, text)) return;
                    if (UnityFontRouting.HasPrivateUse(text))
                    {
                        if (original != null && !ReferenceEquals(currentFont, original)) fontProperty.SetValue(target, original, null);
                        ReportFont("unity_font_pua_preserved", "legacy_static_font", true);
                        return;
                    }
                    var replacement = CompositeLegacyFont(fonts, text);
                    if (replacement != null && !ReferenceEquals(currentFont, replacement)) fontProperty.SetValue(target, replacement, null);
                }
                else if (targetType.FullName != null
                         && targetType.FullName.StartsWith("TMPro.", StringComparison.Ordinal)
                         && NeedsFallback(text))
                {
                    foreach (var pair in PrepareFonts(text))
                    {
                        var asset = FontAsset(pair.Value, "TMPro.TMP_FontAsset", _tmpAssets, text);
                        if (asset == null) continue;
                        if (currentFont == null) { fontProperty.SetValue(target, asset, null); currentFont = asset; }
                        else if (!AddFallback(currentFont, asset)) ReportFont("unity_font_missing", "tmp_fallback_api", true);
                    }
                }
            }
            catch (Exception exception)
            {
                if (!_applyFailureReported)
                {
                    _applyFailureReported = true;
                    _log?.LogWarning("EN-CN Live Translator: 应用中文字体回退失败：" + exception.Message);
                }
            }
        }

        public bool NeedsFallback(string text)
        {
            return UnityFontRouting.RequiredCodePoints(text).Length != 0;
        }

        internal bool IsChineseTargetText(string text)
        {
            if (!_targetLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (var point in UnityFontRouting.RequiredCodePoints(text))
                if ((point >= 0x2e80 && point <= 0x9fff) || (point >= 0xf900 && point <= 0xfaff)
                    || (point >= 0xff00 && point <= 0xffef) || (point >= 0x20000 && point <= 0x3134f)) return true;
            return false;
        }

        public void ApplyToolkit(object target, string text)
        {
            if (target == null || !NeedsFallback(text)) return;
            var fonts = PrepareFonts(text);
            if (fonts.Count == 0) return;
            try
            {
                var style = UiToolkitTextAdapter.Read(target, "style");
                if (style == null) return;
                var definitionProperty = style.GetType().GetProperty("unityFontDefinition", BindingFlags.Instance | BindingFlags.Public);
                var definitionType = UnityLiveTranslatorPlugin.FindRuntimeType("UnityEngine.UIElements.FontDefinition");
                if (definitionProperty == null || definitionType == null) return;
                var resolvedDefinition = UiToolkitTextAdapter.Read(UiToolkitTextAdapter.Read(target, "resolvedStyle"), "unityFontDefinition");
                var originalAsset = UiToolkitTextAdapter.Read(resolvedDefinition, "fontAsset");
                var derivedOriginal = false;
                if (originalAsset == null)
                {
                    var originalFont = UiToolkitTextAdapter.Read(resolvedDefinition, "font")
                        ?? UiToolkitTextAdapter.Read(UiToolkitTextAdapter.Read(target, "resolvedStyle"), "unityFont");
                    if (originalFont != null)
                    {
                        if (!_toolkitLegacyAssets.TryGetValue(originalFont, out originalAsset) && _toolkitLegacyAssetCount < 64)
                        {
                            originalAsset = CreateFontAsset(originalFont, "UnityEngine.TextCore.Text.FontAsset");
                            if (originalAsset != null) { _toolkitLegacyAssets.Add(originalFont, originalAsset); _toolkitLegacyAssetCount++; }
                        }
                        derivedOriginal = originalAsset != null;
                        // Never replace a known original icon font after the bound.
                        if (originalAsset == null) return;
                    }
                }
                foreach (var pair in fonts)
                {
                    var asset = FontAsset(pair.Value, "UnityEngine.TextCore.Text.FontAsset", _toolkitAssets, text);
                    if (asset == null) continue;
                    if (originalAsset == null) { originalAsset = asset; derivedOriginal = true; }
                    else if (!AddFallback(originalAsset, asset)) ReportFont("unity_font_missing", "toolkit_fallback_api", true);
                }
                if (derivedOriginal && originalAsset != null)
                {
                    var from = definitionType.GetMethod("FromSDFFont", BindingFlags.Public | BindingFlags.Static);
                    var definition = from?.Invoke(null, new[] { originalAsset });
                    if (definition != null) definitionProperty.SetValue(style, Activator.CreateInstance(definitionProperty.PropertyType, new[] { definition }), null);
                }
                target.GetType().GetMethod("MarkDirtyRepaint")?.Invoke(target, null);
            }
            catch (Exception error)
            {
                if (!_toolkitFontFailureReported) { _toolkitFontFailureReported = true; _log?.LogWarning("UI Toolkit 中文字体回退失败：" + error.Message); }
            }
        }

        public void ApplyMenuElement(object target)
        {
            if (target == null)
            {
                return;
            }

            Refresh();
            if (_legacyFont == null)
            {
                return;
            }

            try
            {
                var type = target.GetType();
                while (type != null)
                {
                    var field = type.GetField(
                        "font",
                        BindingFlags.Instance
                        | BindingFlags.Public
                        | BindingFlags.NonPublic
                        | BindingFlags.DeclaredOnly);
                    if (field != null)
                    {
                        var original = field.GetValue(target);
                        var fonts = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        foreach (var pair in _systemFonts) if (ReferenceEquals(pair.Value, _legacyFont)) fonts[pair.Key] = pair.Value;
                        if (original == null) field.SetValue(target, _legacyFont);
                        else if (!TryExtendLegacyFont(original, fonts)) ReportFont("unity_font_pua_preserved", "menu_original_font", false);
                        return;
                    }
                    type = type.BaseType;
                }
            }
            catch
            {
            }
        }

        private Dictionary<string, object> PrepareFonts(string text)
        {
            Refresh();
            var selected = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var remaining = new HashSet<int>(UnityFontRouting.RequiredCodePoints(text));
            remaining.ExceptWith(_missingGlyphs);
            var fontType = UnityLiveTranslatorPlugin.FindRuntimeType("UnityEngine.Font");
            var create = fontType?.GetMethod("CreateDynamicFontFromOSFont", BindingFlags.Public | BindingFlags.Static,
                null, new[] { typeof(string), typeof(int) }, null);
            if (create == null || _installedFamilies == null) return selected;
            var attempts = 0;
            foreach (var family in _installedFamilies)
            {
                if (remaining.Count == 0 || attempts++ >= 128) break;
                object font;
                var retained = _systemFonts.TryGetValue(family, out font);
                if (!retained && _systemFonts.Count >= UnityFontRouting.MaximumFonts) continue;
                try { if (!retained) font = create.Invoke(null, new object[] { family, 32 }); }
                catch { continue; }
                if (font == null) continue;
                var covered = new List<int>();
                foreach (var point in remaining) if (HasLegacyGlyph(font, point)) covered.Add(point);
                if (covered.Count == 0) { if (!retained) Destroy(font); continue; }
                if (!retained) _systemFonts.Add(family, font);
                selected[family] = font; foreach (var point in covered) remaining.Remove(point);
            }
            if (selected.Count != 0)
            {
                if (_legacyFont == null) foreach (var font in selected.Values) { _legacyFont = font; break; }
                ReportFont("unity_font_route", "families=" + string.Join(",", selected.Keys) + ";glyphs=" + Points(UnityFontRouting.RequiredCodePoints(text)), false);
            }
            if (remaining.Count != 0)
            {
                ReportFont("unity_font_missing", "codepoints=" + Points(remaining), true);
                foreach (var point in remaining) if (_missingGlyphs.Count < 128) _missingGlyphs.Add(point);
            }
            return selected;
        }

        private static bool HasLegacyGlyph(object font, int point)
        {
            if (font == null) return false;
            try
            {
                var type = font.GetType();
                var method = type.GetMethod("HasCharacter", new[] { typeof(int) });
                if (method != null) return Equals(method.Invoke(font, new object[] { point }), true);
                method = type.GetMethod("HasCharacter", new[] { typeof(char) });
                return point <= 0xffff && method != null && Equals(method.Invoke(font, new object[] { (char)point }), true);
            }
            catch { return false; }
        }

        private object CompositeLegacyFont(Dictionary<string, object> fonts, string text)
        {
            if (fonts.Count == 1) { foreach (var font in fonts.Values) return font; }
            var families = new List<string>(fonts.Keys).ToArray();
            var key = string.Join("\u001e", families);
            if (_compositeFonts.TryGetValue(key, out var existing)) return existing;
            if (_compositeFonts.Count >= UnityFontRouting.MaximumFonts) { ReportFont("unity_font_missing", "composite_limit", true); return null; }
            var type = UnityLiveTranslatorPlugin.FindRuntimeType("UnityEngine.Font");
            var create = type?.GetMethod("CreateDynamicFontFromOSFont", BindingFlags.Public | BindingFlags.Static,
                null, new[] { typeof(string[]), typeof(int) }, null);
            var combined = create?.Invoke(null, new object[] { families, 32 });
            foreach (var point in UnityFontRouting.RequiredCodePoints(text))
                if (!HasLegacyGlyph(combined, point)) { Destroy(combined); ReportFont("unity_font_missing", "legacy_composite_glyph", true); return null; }
            if (combined != null) _compositeFonts[key] = combined;
            return combined;
        }

        private bool TryExtendLegacyFont(object original, Dictionary<string, object> fonts, string text = null)
        {
            if (original == null || fonts.Count == 0) return false;
            var type = original.GetType();
            var namesProperty = type.GetProperty("fontNames", BindingFlags.Instance | BindingFlags.Public);
            if (!Equals(type.GetProperty("dynamic")?.GetValue(original, null), true) || namesProperty?.CanWrite != true) return false;
            var names = namesProperty.GetValue(original, null) as string[];
            if (names == null || names.Length == 0) return false;
            var available = new HashSet<string>(_installedFamilies ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var name in names) if (!available.Contains(name)) return false;
            var combined = new List<string>(names);
            foreach (var family in fonts.Keys) if (!combined.Contains(family)) combined.Add(family);
            if (combined.Count != names.Length) namesProperty.SetValue(original, combined.ToArray(), null);
            foreach (var point in UnityFontRouting.RequiredCodePoints(text))
                if (!HasLegacyGlyph(original, point)) { namesProperty.SetValue(original, names, null); return false; }
            return true;
        }

        private object FontAsset(object font, string typeName, Dictionary<object, object> cache, string text)
        {
            if (!cache.TryGetValue(font, out var asset))
            {
                if (cache.Count >= UnityFontRouting.MaximumFonts) return null;
                asset = CreateFontAsset(font, typeName, preferFamily: true);
                if (asset == null) { ReportFont("unity_font_missing", "asset_api=" + typeName, true); return null; }
                cache[font] = asset;
            }
            var characters = new System.Text.StringBuilder();
            foreach (var point in UnityFontRouting.RequiredCodePoints(text))
                if (HasLegacyGlyph(font, point)) characters.Append(char.ConvertFromUtf32(point));
            var glyphOwner = _assetAlternates.TryGetValue(asset, out var acceptedAlternate) ? acceptedAlternate : asset;
            if (!TryAddGlyphs(glyphOwner, characters.ToString()))
            {
                // Older TMP engines may not support OS family creation; retry
                // the already verified Unity Font boundary before reporting.
                var alternate = _assetAlternates.Count < UnityFontRouting.MaximumFonts && acceptedAlternate == null
                    ? CreateFontAsset(font, typeName) : null;
                if (alternate != null && TryAddGlyphs(alternate, characters.ToString()) && AddFallback(asset, alternate))
                {
                    // Existing game assets may already reference this fallback.
                    // Preserve it; append a bounded alternate instead of destroying
                    // a live native asset when new characters arrive.
                    _assetAlternates[asset] = alternate;
                }
                else { Destroy(alternate); ReportFont("unity_font_missing", "asset_glyph=" + typeName, true); }
            }
            return asset;
        }

        private static object CreateFontAsset(object font, string typeName, bool preferFamily = false)
        {
            var type = UnityLiveTranslatorPlugin.FindRuntimeType(typeName);
            if (type == null || font == null) return null;
            if (preferFamily)
            {
                var names = font.GetType().GetProperty("fontNames")?.GetValue(font, null) as string[];
                var familyMethod = type.GetMethod("CreateFontAsset", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(string), typeof(string), typeof(int) }, null);
                if (familyMethod != null && names != null && names.Length != 0)
                    foreach (var style in new[] { "Regular", "Normal" })
                        try { var asset = familyMethod.Invoke(null, new object[] { names[0], style, 90 }); if (asset != null) return asset; }
                        catch { }
            }
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                var parameters = method.GetParameters();
                if (method.Name != "CreateFontAsset" || parameters.Length == 0 || !parameters[0].ParameterType.IsInstanceOfType(font)) continue;
                var args = new object[parameters.Length]; args[0] = font; var compatible = true;
                for (var index = 1; index < parameters.Length; index++)
                {
                    if (parameters[index].HasDefaultValue) args[index] = parameters[index].DefaultValue;
                    else { compatible = false; break; }
                }
                if (!compatible) continue;
                try { var result = method.Invoke(null, args); if (result != null) return result; }
                catch { }
            }
            return null;
        }

        private static bool TryAddGlyphs(object asset, string characters)
        {
            if (characters.Length == 0) return true;
            foreach (var method in asset.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                var parameters = method.GetParameters();
                if (method.Name != "TryAddCharacters" || parameters.Length == 0 || parameters[0].ParameterType != typeof(string)) continue;
                var args = new object[parameters.Length]; args[0] = characters; var compatible = true;
                for (var index = 1; index < parameters.Length; index++)
                {
                    if (parameters[index].ParameterType == typeof(string).MakeByRefType()) args[index] = null;
                    // Include mark/kerning features for combining sequences and
                    // extended Latin text, alongside the actual glyph entries.
                    else if (parameters[index].ParameterType == typeof(bool)) args[index] = true;
                    else if (parameters[index].HasDefaultValue) args[index] = parameters[index].DefaultValue;
                    else { compatible = false; break; }
                }
                if (!compatible) continue;
                try { return Equals(method.Invoke(asset, args), true); } catch { }
            }
            return false;
        }

        private static bool AddFallback(object original, object fallback)
        {
            if (ReferenceEquals(original, fallback)) return true;
            var property = original?.GetType().GetProperty("fallbackFontAssetTable", BindingFlags.Instance | BindingFlags.Public);
            var list = property?.CanRead == true ? property.GetValue(original, null) as System.Collections.IList : null;
            if (list == null && property?.CanWrite == true)
            { list = Activator.CreateInstance(property.PropertyType) as System.Collections.IList; property.SetValue(original, list, null); }
            if (list == null) return false;
            if (!list.Contains(fallback)) list.Add(fallback);
            return true;
        }

        private static void Destroy(object font) { if (font is UnityEngine.Object value) UnityEngine.Object.Destroy(value); }
        private static string Points(IEnumerable<int> points)
        {
            var values = new List<string>(); var count = 0;
            foreach (var point in points) { if (count++ < 32) values.Add("U+" + point.ToString("X", System.Globalization.CultureInfo.InvariantCulture)); }
            return string.Join(",", values) + (count > 32 ? ",total=" + count : "");
        }
        private void ReportFont(string name, string detail, bool warning)
        {
            var message = name + ";target=" + _targetLanguage + ";" + detail;
            if (_fontDiagnostics.Count >= 128 || !_fontDiagnostics.Add(message)) return;
            if (warning) _log?.LogWarning(message); else _log?.LogInfo(message);
            _diagnostic?.Invoke(message);
        }
    }
}

