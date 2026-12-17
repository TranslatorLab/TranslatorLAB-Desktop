extends SceneTree
# Headless fixture. The server must provide only translations for the three synthetic labels.
var start: int
var caption: Label
var menu: Button
var rich: RichTextLabel

func _initialize() -> void:
    start = Time.get_ticks_msec()
    call_deferred("create_controls")

func create_controls() -> void:
    caption = Label.new()
    caption.name = "Dialogue"
    caption.text = "Welcome"
    root.add_child(caption)
    current_scene = caption
    menu = Button.new()
    menu.text = "Continue"
    caption.add_child(menu)
    rich = RichTextLabel.new()
    rich.bbcode_enabled = true
    rich.text = "[b]Hello[/b]"
    caption.add_child(rich)

func _process(_dt: float) -> bool:
    if caption and caption.text=="欢迎" and menu.text=="继续" and rich.text=="[b]你好[/b]":
        if root.get_node("EnCnLiveTranslator")._outgoing.is_empty():
            print("wire: all translated")
            quit(0)
    if Time.get_ticks_msec()-start > 9000:
        print("wire: timeout")
        quit(1)
    return false
