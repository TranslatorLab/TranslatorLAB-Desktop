# Headless synthetic translation fixture only. Pass -- original or -- portable.
extends SceneTree

func _initialize():
    var messages := TranslationServer.get_loaded_locales()
    print("locales=",messages)
    var active := TranslationServer.get_locale()
    var loaded := "zh_CN" in messages
    var args := OS.get_cmdline_user_args()
    if args.size() != 1 or args[0] not in ["original", "portable"]:
        quit(2)
        return
    var ok := "en" in messages and loaded == (args[0] == "portable")
    if loaded:
        ok = ok and active.begins_with("zh") and TranslationServer.translate("HELLO") == "欢迎"
        ok = ok and TranslationServer.translate("QUOTE") == "他说：\"你好\""
        ok = ok and TranslationServer.translate("LINES") == "第一行\n第二行"
        ok = ok and TranslationServer.translate("MANUAL") == "手工译文"
        ok = ok and TranslationServer.translate("TAG") == "[b]开始[/b] {player}"
        print("all=", ok, " active=",active)
    TranslationServer.set_locale("en")
    ok = ok and TranslationServer.translate("HELLO") == "Welcome"
    print("english=", TranslationServer.translate("HELLO")," passed=",ok)
    quit(0 if ok else 1)
