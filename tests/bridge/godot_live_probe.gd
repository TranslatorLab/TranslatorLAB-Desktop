extends SceneTree
# Pure in-memory Control fixtures. Never load a selected game or its scripts.
var failures: int = 0

func check(ok: bool, case_name: String) -> void:
    if not ok:
        failures += 1
        print("FAIL ",case_name)

func _initialize() -> void:
    call_deferred("exercise")

func exercise() -> void:
    var bridge = root.get_node_or_null("EnCnLiveTranslator")
    if not bridge:
        print("FAIL missing autoload")
        quit(2)
        return
    bridge.set_process(false)
    bridge._receive({"type":"bridge_reset"},1)
    var panel := Label.new()
    panel.text = "Title"
    root.add_child(panel)
    current_scene = panel
    var button := Button.new()
    button.text = "Start"
    panel.add_child(button)
    var typing := Label.new()
    typing.name = "DialogueText"
    typing.text = "Story"
    typing.visible_ratio = 0.3
    panel.add_child(typing)
    var rich := RichTextLabel.new()
    rich.bbcode_enabled = true
    rich.text = "[b]Bold[/b]"
    panel.add_child(rich)
    var hidden := Label.new()
    hidden.text = "Secret"
    hidden.hide()
    panel.add_child(hidden)
    var edit := LineEdit.new()
    edit.text = "User input"
    panel.add_child(edit)
    bridge._scan(10)
    check(bridge._pending.is_empty(),"stable time")
    bridge._scan(320)
    check(bridge._pending.size()==3,"root, button, rich only")
    for id in bridge._pending.keys():
        var b = bridge._pending[id]
        if b.source=="Start":
            check(b.kind=="menu","button role")
            button.text="Resume"
        var translated := "标题" if b.source=="Title" else "错误"
        bridge._receive({"type":"translation","id":id,"text":b.source,"kind":b.kind,"context":b.context,"translation":translated},350)
    check(panel.text=="标题","root text")
    check(button.text=="Resume","late response")
    check(rich.text=="[b]Bold[/b]","format mismatch")
    check(edit.text=="User input" and hidden.text=="Secret","privacy")
    typing.visible_ratio=1.0
    bridge._scan(400)
    bridge._scan(690)
    check(bridge._pending.size()==2,"new text and finished animation")
    for id in bridge._pending.keys():
        var b = bridge._pending[id]
        if b.source=="Story":
            check(b.kind=="dialogue","story role")
    button.free()
    bridge._scan(750)
    check(bridge._pending.size()==1,"freed control")
    rich.hide()
    bridge._scan(62000)
    check(bridge._pending.is_empty(),"expired response")
    bridge._scan(62500)
    check(not bridge._pending.is_empty(),"retry")
    var held := bridge._bindings.get(panel.get_instance_id()) as RefCounted
    panel.hide()
    bridge._scan(62600)
    panel.show()
    bridge._scan(63000)
    check(held != null and bridge._bindings.get(panel.get_instance_id()) == held,"hidden translated control")
    current_scene=null
    panel.free()
    bridge._scan(63000)
    check(bridge._pending.is_empty() and bridge._bindings.is_empty(),"scene cleared")
    print("live failures=",failures)
    quit(0 if failures==0 else 1)
