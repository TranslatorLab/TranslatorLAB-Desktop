extends SceneTree
# Synthetic output of CreatorCsv, never run in a game directory.
func _initialize() -> void:
    var table := ResourceLoader.load("res://test.po", "Translation") as Translation
    if table == null:
        quit(2)
        return
    var a := String(table.get_message("A"))
    var b := String(table.get_message("B"))
    var d := String(table.get_message("D"))
    var ok := a.begins_with("+20 ") and a.count("+2 ") == 1
    ok = ok and b.begins_with("+{amount} ") and d.begins_with("+50 ")
    ok = ok and String(table.get_message("C")).is_empty() and table.locale == "zh_CN"
    print("bonus=",ok)
    quit(0 if ok else 1)
