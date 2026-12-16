define config.name = 'Translator isolated legacy text check'
define config.version = '1'
define config.screen_width = 800
define config.screen_height = 600
define config.save_directory = None
define config.autosave_on_choice = False
define config.autosave_on_quit = False
define config.developer = False
define config.rollback_enabled = False
define config.window_title = 'Translator isolated legacy text check'

init python:
    import os, json
    fx_root = os.environ['TRANSLATOR_TEXT_FIXTURE']
    fx_result = {}
    def fx_snapshot(name):
        renpy.screenshot(os.path.join(fx_root, name + '.png'))
    def fx_finish():
        fx_result['engine'] = renpy.version()
        fx_result['language'] = _preferences.language
        fx_result['renderer'] = renpy.get_renderer_info().get('renderer')
        fx_result['bridge_hooked'] = bool(getattr(renpy.character.display_say, '_en_cn_live_translator_say', False))
        fx_result['searchpath'] = list(renpy.config.searchpath)
        fx_result['native_controls'] = _lt_native_languages.install_native_controls.status
        with open(os.path.join(fx_root, 'result.json'), 'wb') as stream:
            stream.write(json.dumps(fx_result, ensure_ascii=True, indent=2).encode('utf-8'))
        renpy.quit(relaunch=False, status=0)

screen say(who, what):
    text what id 'what' size 28 xalign 0.5 yalign 0.5
    timer 0.8 action Function(renpy.end_interaction, True)

screen choice(items):
    vbox:
        xalign 0.5
        yalign 0.5
        for i in items:
            textbutton i.caption action i.action text_size 28
    timer 0.2 action Function(fx_snapshot, 'choice')
    timer 1.0 action items[0].action

screen preferences():
    vbox:
        xalign 0.5
        yalign 0.5
        textbutton 'English' action Language(None)
        textbutton 'French' action Language('french')

screen fixture_ui():
    text 'Legacy menu text' id 'caption' size 28 xalign 0.5 yalign 0.25

label main_menu:
    $ main_menu = False
    scene expression Solid('#162330')
    show screen fixture_ui
    $ renpy.pause(1.0, hard=True)
    $ fx_snapshot('ui')
    $ fx_result['ui_text'] = ''.join(renpy.get_widget('fixture_ui', 'caption').text)
    hide screen fixture_ui
    'This is the first test dialogue.'
    'This is the second test dialogue.'
    menu:
        'Choose the first option':
            $ fx_result['choice'] = 'first'
        'Choose the second option':
            $ fx_result['choice'] = 'second'
    $ renpy.change_language(None)
    show screen fixture_ui
    $ renpy.pause(0.3, hard=True)
    $ fx_result['original_text'] = ''.join(renpy.get_widget('fixture_ui', 'caption').text)
    $ fx_finish()
    return

label start:
    return
