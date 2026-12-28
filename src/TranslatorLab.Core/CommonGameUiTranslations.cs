namespace TranslatorLab.App;

/// <summary>Reviewed interface labels shared by every game; never learned from dialogue.</summary>
internal static class CommonGameUiTranslations
{
    internal const string CacheKind = "shared_ui";

    // Ren'Py formats these standalone UI labels before parsing text tags.
    // Do not treat a bare {} elsewhere as a valid tag or mine arbitrary fields.
    internal static readonly IReadOnlyDictionary<string,string> NumberedStatLabels =
        new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
        {
            ["+{} Loyalty"] = "+{} 忠诚度",
            ["+{} Lust"] = "+{} 欲望值",
            ["+{} Open Mind"] = "+{} 开放度",
            ["+{} Guilt"] = "+{} 负罪感",
            ["+{} Confidence"] = "+{} 自信心",
        };

    internal static readonly IReadOnlyDictionary<string,string> NumberedUiLabels =
        new Dictionary<string,string>(NumberedStatLabels, StringComparer.OrdinalIgnoreCase)
        {
            ["Page {}"] = "第 {} 页",
            ["{} page"] = "第 {} 页",
            ["Página {}"] = "第 {} 页",
            ["Slot {}"] = "存档位 {}",
            ["Save slot {}"] = "存档位 {}",
            ["Chapter {}"] = "第 {} 章",
            ["Scene {}"] = "场景 {}",
            ["Episode {}"] = "第 {} 集",
            ["Episode {} - {}"] = "第 {} 集 - {}",
            ["{} / {} unlocked"] = "已解锁 {} / {}",
            ["Could not check the latest version: {}"] = "无法检查最新版本：{}",
            ["Could not start Patreon sign-in: {}"] = "无法启动 Patreon 登录：{}",
            ["Could not verify Patreon access: {}"] = "无法验证 Patreon 访问权限：{}",
            ["Download authorization failed: {}"] = "下载授权失败：{}",
            ["Day {}"] = "第 {} 天",
            ["Day {} · {}"] = "第 {} 天 · {}",
            ["+{} more"] = "+{} 项",
            ["The last {} are kept"] = "保留最近 {} 条",
            ["{} lines"] = "{} 行",
            ["{} likes"] = "{} 个赞",
        };

    // Exact labels only. Keep game-specific meanings and sentences contextual.
    internal static readonly IReadOnlyDictionary<string, string> EnglishToSimplifiedChinese =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["new game"] = "开始游戏",
            ["start game"] = "开始游戏",
            ["start"] = "开始",
            ["continue"] = "继续",
            ["resume"] = "继续游戏",
            ["save"] = "存档",
            ["save game"] = "保存游戏",
            ["load"] = "读取存档",
            ["load game"] = "读取存档",
            ["load day"] = "加载当天存档",
            ["quick save"] = "快速存档",
            ["quicksave"] = "快速存档",
            ["q.save"] = "快存",
            ["quick load"] = "快速读档",
            ["quickload"] = "快速读档",
            ["q.load"] = "快读",
            ["auto save"] = "自动存档",
            ["autosave"] = "自动存档",
            ["main menu"] = "主菜单",
            ["return to main menu"] = "返回主菜单",
            ["setting"] = "设置",
            ["settings"] = "设置",
            ["preferences"] = "设置",
            ["options"] = "选项",
            ["history"] = "历史记录",
            ["skip"] = "跳过",
            ["auto"] = "自动",
            ["back"] = "返回",
            ["return"] = "返回",
            ["help"] = "帮助",
            ["about"] = "关于",
            ["quit"] = "退出",
            ["exit"] = "退出",
            ["quit game"] = "退出游戏",
            ["exit game"] = "退出游戏",
            ["language"] = "语言",
            ["fullscreen"] = "全屏",
            ["windowed"] = "窗口模式",
            ["text speed"] = "文字显示速度",
            ["music volume"] = "音乐音量",
            ["sound volume"] = "音效音量",
            ["voice volume"] = "语音音量",
            ["empty slot"] = "空存档位",
            ["credits"] = "制作人员",
        };

    internal static IReadOnlyDictionary<string,string> Labels(string target)
    {
        var tag=HyLanguageCatalog.Normalize(target) ?? (target.Equals("zh-hans-cn",StringComparison.OrdinalIgnoreCase)?"zh-CN":"");
        var result=tag=="zh-CN" ? new Dictionary<string,string>(EnglishToSimplifiedChinese) : new Dictionary<string,string>();
        if(tag.Length!=0 && UiPacks.Ready("menus"))
            foreach(var key in EnglishToSimplifiedChinese.Keys)
                if(UiPacks.Lookup("menus",tag+"/"+key) is string value)result[key]=value;
        return result;
    }

    internal static bool NumberedLabelLanguage(string source, string label) =>
        source.Equals("auto",StringComparison.OrdinalIgnoreCase)
        || HyLanguageCatalog.Normalize(source)==(label.Equals("Página {}",StringComparison.OrdinalIgnoreCase) ? "es" : "en");

    // The disambiguator and letter together identify a save-page tab.
    // Cyrillic А/Б and Latin A/Q are exact, case-sensitive pairs.
    internal static bool TrySavePageTab(string source, string target, string kind, string context,
        string text, out string translation)
    {
        translation = "";
        if (kind is not ("menu" or "ui")) return false;
        var language = text switch
        {
            "{#auto_page}\u0410" or "{#quick_page}\u0411" => "ru",
            "{#auto_page}A" or "{#quick_page}Q" => "en",
            _ => null
        };
        if (language == null || HyLanguageCatalog.Normalize(target) is not ("zh-CN" or "zh-TW")
            || !source.Equals("auto", StringComparison.OrdinalIgnoreCase)
                && HyLanguageCatalog.Normalize(source) != language) return false;
        if (RenPyNativeLanguageContext.TryRead(context, out var layer, out var location))
        {
            if (layer.Length > 0 && !RenPySourceLanguageLayer.LanguageAliases(language).Contains(layer))
                return false;
            context = location;
        }
        if (context is not ("" or "screen:file_slots" or "compiled-literal:screens.rpyc:")) return false;
        translation = text[..^1] + (text is "{#auto_page}A" or "{#auto_page}\u0410" ? "自" : "快");
        return true;
    }

    internal static bool IsMistypedSavePageDraft(string source, string target, string kind, string context,
        string text, string value) =>
        text == "{#auto_page}\u0410" && value == "{#auto_page}阿"
        && context.StartsWith(RenPyNativeLanguageContext.Prefix, StringComparison.Ordinal)
        && TrySavePageTab(source, target, kind, context, text, out _);

    internal static bool TryNumberedUiLabel(string source, string target, string label, out string translation)
    {
        translation = "";
        if (!NumberedUiLabels.TryGetValue(label, out var simplified) || !NumberedLabelLanguage(source, label))
            return false;
        switch (HyLanguageCatalog.Normalize(target))
        {
            case "zh-CN":
                translation = simplified;
                return true;
            case "zh-TW" when label.Equals("{} likes", StringComparison.OrdinalIgnoreCase):
                translation = "{} 個讚";
                return true;
            case "zh-TW" when label.Equals("Scene {}", StringComparison.OrdinalIgnoreCase):
                translation = "場景 {}";
                return true;
            case "zh-TW" when label.Equals("Page {}", StringComparison.OrdinalIgnoreCase)
                || label.Equals("{} page", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Página {}", StringComparison.OrdinalIgnoreCase):
                translation = "第 {} 頁";
                return true;
            default:
                return false;
        }
    }

    internal static bool English(string source) => source.Equals("auto",StringComparison.OrdinalIgnoreCase)
        || HyLanguageCatalog.Normalize(source)=="en";
    internal static bool Supports(string sourceLanguage,string targetLanguage)
        => English(sourceLanguage) && Labels(targetLanguage).Count!=0;

    internal static string NormalizeLabel(string text) => TextIdentity.Canonicalize(text).ToLowerInvariant();

    internal static bool TryResolve(string text, out string label, out string translation,
        out string prefix, out string suffix)
    {
        var body = TextIdentity.Canonicalize(text);
        prefix = suffix = "";
        for (var depth = 0; depth < 8 && body.Length > 0; depth++)
        {
            var left = body[0];
            if (left is not ('{' or '<')) break;
            var right = left == '{' ? '}' : '>';
            var end = body.IndexOf(right);
            if (end is < 2 or > 256) break;
            var token = body[1..end];
            var equals = token.IndexOf('=');
            var name = equals < 0 ? token : token[..equals];
            var simple = name is "b" or "i" or "u" or "s";
            var valued = name is "color" or "size" or "font";
            if ((!simple && !valued) || simple && equals >= 0
                || valued && (equals < 0 || equals == token.Length - 1)
                || token.Contains(left) || token.Contains('\r') || token.Contains('\n')) break;
            var closing = left + "/" + name + right;
            if (!body.EndsWith(closing, StringComparison.Ordinal)
                || body.Length <= end + 1 + closing.Length) break;
            prefix += body[..(end + 1)];
            suffix = closing + suffix;
            body = body[(end + 1)..^closing.Length];
        }
        label = NormalizeLabel(body);
        return EnglishToSimplifiedChinese.TryGetValue(label, out translation!);
    }
}
