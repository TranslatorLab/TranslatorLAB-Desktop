extends SceneTree
# Run in an empty temporary project, never in a game. Use -- create, -- check or -- hy.
func _initialize() -> void:
    var args := OS.get_cmdline_user_args()
    if args.size() != 1:
        quit(2)
        return
    match args[0]:
        "create":
            quit(0 if create_pack() else 1)
        "check","hy":
            quit(0 if verify(args[0]) else 1)
        _:
            quit(2)

func create_pack() -> bool:
    var en := Translation.new()
    en.locale = "en"
    en.add_message("GREETING","Hello {player}")
    en.add_message("BYE","Farewell")
    en.add_message("OPEN","Open")
    var zh := Translation.new()
    zh.locale = "zh_CN"
    zh.add_message("OPEN","打开")
    var compact := OptimizedTranslation.new()
    compact.generate(en)
    var pack := PCKPacker.new()
    if pack.pck_start("res://out.pck") != OK:
        return false
    for item in [[en,"base.en.translation"],[zh,"base.zh_CN.translation"],[compact,"compact.en.translation"]]:
        var path := "res://" + str(item[1])
        if ResourceSaver.save(item[0],path) != OK or pack.add_file(path,path) != OK:
            return false
    return pack.flush() == OK

func verify(mode: String) -> bool:
    var table := ResourceLoader.load("res://" + mode + ".po","Translation") as Translation
    if table == null or table.locale != "zh_CN":
        return false
    var first := String(table.get_message("GREETING"))
    var last := String(table.get_message("BYE"))
    var ok := table.get_message("OPEN") == "打开" and first.count("{player}") == 1
    if mode == "check":
        ok = ok and first == "你好 {player}" and last == "再见"
    else:
        ok = ok and not last.is_empty() and last != "Farewell" and first != "Hello {player}"
    print("readback=",ok," locale=",table.locale)
    return ok
