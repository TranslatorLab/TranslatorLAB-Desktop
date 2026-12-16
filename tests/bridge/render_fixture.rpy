define config.name = 'Translator isolated presentation check'
define config.version = '1'
define config.screen_width = 1280
define config.screen_height = 720
define config.save_directory = None
define config.autosave_on_choice = False
define config.autosave_on_quit = False
define config.developer = False
define config.rollback_enabled = False
define config.window_title = 'Translator isolated rendering test'
image check_a = 'a.png'
image check_b = 'b.png'
image check_c = 'c.png'
image check_d = 'd.png'
init python:
    import os, json, time, io
    fx_root = os.environ['TRANSLATOR_RENDER_FIXTURE']
    fx_phase = 'startup'
    fx_trace = []
    fx_steps = []
    fx_started = time.time()
    fx_first_draw = None
    # Renderer selection belongs to the launcher environment. Do not force it
    # here: doing so hid the legacy-GL startup failure in older Ren'Py games.
    def fx_write(name, value):
        with io.open(os.path.join(fx_root, name), 'w', encoding='utf-8') as stream:
            stream.write(unicode(json.dumps(value, ensure_ascii=True, indent=2)) if renpy.version_tuple[0] < 8 else json.dumps(value, ensure_ascii=True, indent=2))
    def fx_state():
        fun = renpy.display.core.Interface.draw_screen
        fun = getattr(fun, '__func__', getattr(fun, 'im_func', fun))
        closure = getattr(fun, '__closure__', getattr(fun, 'func_closure', None))
        code = getattr(fun, '__code__', getattr(fun, 'func_code', None))
        values = dict(zip(code.co_freevars, [cell.cell_contents for cell in closure or ()]))
        return values.get('_f_session') or getattr(fun, '__globals__', getattr(fun, 'func_globals', {})).get('_f_session')
    def fx_info():
        s=fx_state()
        return dict(phase=fx_phase, at=time.time()-fx_started, error=s.error, marks=len(s.frame_marks),
            waiting=s.presentation_waiting, active=list(s.active_assets), connected=s.connected,
            controlRevision=s.control_revision, displayPaused=s.desired_paused, controlSeen=s.control_seen,
            controlReadError=s.control_read_error, route=list(s.route_images), nextReady=s.asset_entry('b.png') is not None,
            committedKilled=getattr(s.committed_root,'killed',None), committedChildren=len(getattr(s.committed_root,'children',())),
            menu=s.menu_realtime, stats=dict(s.stats))
    def fx_instrument():
        s=fx_state()
        native=s.did_draw
        def did_draw():
            global fx_first_draw
            if fx_first_draw is None: fx_first_draw=time.time()
            result=native()
            fx_trace.append(fx_info())
            if len(fx_trace)%20==0:
                fx_write('live.json',fx_trace[-1])
            # Driver/shader startup precedes the first drawable frame. Bound
            # the actual test sequence separately; production deadlines stay.
            if time.time()-fx_first_draw>50:
                fx_snapshot('timeout')
                fx_finish(20)
            if len(fx_trace)>1200: del fx_trace[:100]
            return result
        s.did_draw=did_draw
    def fx_hold(seconds):
        start=time.time()
        while time.time()-start<seconds:
            renpy.pause(.05,hard=True)
    def fx_wait_ready(seconds=8):
        # Cold native initialization varies with the runtime's disk/shader cache.
        # Wait for real presentation, never assume a fixed 4-second warmup passed.
        # A production failure stops this wait and is still rejected by the checker.
        start=time.time()
        while time.time()-start<seconds:
            s=fx_state()
            if s.error or (s.frame_marks and not s.presentation_waiting): return
            renpy.pause(.05,hard=True)
    def fx_plan(revision, paused=False):
        # Exercise the on-disk plan reader in the game's actual bundled Python,
        # including optional BOM support. Direct method calls miss codec failures.
        value=dict(protocolVersion=2,revision=revision,generation=1,connectionId='fixture',anchorId='next',paused=False,
            media=[dict(kind='image',path='b.png',position=1)],displayPaused=paused,controlRevision=revision)
        with open(os.environ['EN_CN_LT_DLSS5_PLAN'],'wb') as stream:
            stream.write(b'\xef\xbb\xbf'+json.dumps(value).encode('utf-8'))
    def fx_snapshot(name):
        renpy.screenshot(os.path.join(fx_root,name+'.png'))
        fx_steps.append(fx_info())
        fx_write('progress.json',fx_steps[-1])
    def fx_finish(code=0):
        fx_write('result.json',dict(engine=renpy.version(),steps=fx_steps,trace=fx_trace))
        renpy.quit(status=code)
    def fx_exception(tb):
        fx_write('exception.json',str(tb))
        fx_finish(19)
    config.exception_handler=fx_exception

screen fx_choice():
    text 'ARE YOU 18 YEARS OF AGE OR OLDER?' color '#ffffff' size 28 xalign .5 ypos .22
    vbox:
        xalign .5
        ypos .36
        spacing 25
        textbutton '{color=#04d936}Yes':
            action NullAction()
            text_size 30
            xsize 800
            background '#191919'
            hover_background '#0060b0'
        textbutton '{color=#c20e2b}No':
            action NullAction()
            text_size 30
            xsize 800
            background '#191919'
            hover_background '#0060b0'

screen choice(items):
    vbox:
        xalign .5
        ypos .35
        spacing 25
        for i in items:
            textbutton i.caption:
                action i.action
                text_size 30
                xsize 800
                background '#191919'
                hover_background '#0060b0'
    timer 1.5 action [Function(fx_snapshot, 'native-choice'), items[0].action]

label main_menu:
    $ Start()()

label start:
    $ fx_instrument()
    $ renpy.change_language('live_translator_schinese')
    $ fx_phase='first-art'
    scene check_a
    $ fx_wait_ready()
    $ fx_snapshot('first-art')
    $ fx_phase='control-pause'
    $ fx_plan(1, True)
    $ fx_hold(.4)
    $ fx_snapshot('control-pause')
    $ fx_phase='control-resume'
    $ fx_plan(2, False)
    $ fx_hold(1)
    $ fx_snapshot('control-resume')
    $ fx_phase='cutscene'
    $ fx_video_start=time.time()
    $ renpy.movie_cutscene('clip.webm', delay=1.5)
    $ fx_write('video-clock.json',dict(elapsed=time.time()-fx_video_start))
    scene black with dissolve
    $ fx_hold(.2)
    $ fx_phase='choice'
    scene black
    show screen fx_choice
    $ fx_hold(2)
    $ fx_snapshot('choice')
    hide screen fx_choice
    $ fx_phase='native-choice'
    $ fx_schedule = fx_state().schedule_work
    $ fx_prefetch = fx_state().prefetch_step
    $ fx_state().schedule_work = lambda: None
    $ fx_state().prefetch_step = lambda: None
    scene check_c
    menu:
        '{color=#04d936}Yes':
            pass
        '{color=#c20e2b}No':
            pass
    $ fx_state().schedule_work = fx_schedule
    $ fx_state().prefetch_step = fx_prefetch
    $ fx_phase='second-art'
    scene check_b with dissolve
    $ fx_hold(3)
    $ fx_snapshot('second-art')
    $ fx_phase='reuse-art'
    scene check_a with dissolve
    $ fx_hold(2)
    $ fx_snapshot('reuse-art')
    $ fx_phase='move-transition'
    show check_b at left
    with None
    show check_b at right
    with MoveTransition(0.25)
    $ fx_hold(.5)
    $ fx_snapshot('move-transition')
    hide check_b
    $ fx_hold(.2)
    $ fx_phase='churn'
    python:
        for fx_index in range(12):
            renpy.scene()
            renpy.show('check_a' if fx_index % 2 else 'check_b')
            fx_hold(.08)
        fx_snapshot('churn')
    $ fx_phase='failure'
    $ fx_state().schedule_work = lambda: None
    $ fx_state().prefetch_step = lambda: None
    scene check_d
    $ fx_hold(6)
    $ fx_snapshot('failure')
    $ fx_finish()
