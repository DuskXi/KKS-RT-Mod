"""The render bot's commands for everything that is not H (kksbot.Bot).

H (fully undressing, H scenes, positions, motions, thrusting, ejaculation and every body fluid fired) is not here: it is
kksbot.h.HBot, documented in docs/bot_h. A Bot refuses H job keys itself, and the game refuses them from a script that did
not open the h module.
"""
import hashlib
import inspect
import os
import uuid

from .session import BotError, Session

# job keys that are H (the bot's CheckJob says the same)
H_JOB_KEYS = ('pose', 'hmotion', 'nude', 'siru', 'malesilhouette')


def _caller_script():
    for frame in inspect.stack()[2:]:
        name = frame.filename
        if name and not name.startswith('<') and os.path.dirname(os.path.abspath(name)) != os.path.dirname(os.path.abspath(__file__)):
            return os.path.abspath(name)
    return '<interactive>'


def _sha256(path):
    try:
        with open(path, 'rb') as f:
            return hashlib.sha256(f.read()).hexdigest()
    except OSError:
        return ''


def job_text(name, **keys):
    """A job block (the job file format) from keyword arguments: lists joined by |, True / False as 1 / 0, member= one line
    per (card, outfit)."""
    lines = ['name=' + name]
    for key, value in keys.items():
        if key == 'member':
            for m in value:
                lines.append('member=' + ('|'.join(str(x) for x in m) if isinstance(m, (list, tuple)) else str(m)))
            continue
        if isinstance(value, bool):
            value = '1' if value else '0'
        elif isinstance(value, (list, tuple)):
            value = '|'.join(str(x) for x in value)
        lines.append('%s=%s' % (key, value))
    return '\n'.join(lines)


def is_h_job(text):
    """Whether a job block holds an H key (mode=freeh, pose, hmotion, nude, siru, malesilhouette)."""
    for raw in text.splitlines():
        line = raw.strip()
        if line.startswith('#') or '=' not in line:
            continue
        key, value = (x.strip() for x in line.split('=', 1))
        key = key.lower()
        if key == 'mode' and value.lower() == 'freeh':
            return True
        if key in H_JOB_KEYS and not (key == 'nude' and value == '0') and not (key == 'siru' and value == '-1') \
                and not (key == 'malesilhouette' and value.startswith('-')):
            return True
    return False


def split_jobs(text):
    """A job file's text into its job blocks (each from its name= line)."""
    blocks, current = [], []
    for line in text.splitlines():
        # a new block at each name= once the current one has its own (the comments above the first stay with it)
        if line.strip().lower().startswith('name=') and any(l.strip().lower().startswith('name=') for l in current):
            blocks.append('\n'.join(current))
            current = []
        current.append(line)
    if any(l.strip().lower().startswith('name=') for l in current):
        blocks.append('\n'.join(current))
    return blocks


def _kept_note(result):
    """2026-11-17: a scene kept from the last script (KKSBOT_INSTANCE_KEEP=1) says so in the script's output - what it
    carried (reuse count, age, settings changed and put back since its load) or why it was loaded anew - so a controlled
    experiment sees which of its arms ran on a kept scene (compare arms only if both were fresh or both kept)."""
    if isinstance(result, dict):
        if result.get('kept'):
            print('kksbot: scene kept from the last script (reuse %s, %s s since its load%s)' % (
                result.get('keptTimes'), result.get('keptAge'),
                ('; changed and put back since: ' + ', '.join(result.get('keptAfter') or [])) if result.get('keptAfter') else ''), flush=True)
        elif result.get('keptRefused'):
            print('kksbot: kept scene not reused (%s): loaded anew' % result['keptRefused'], flush=True)
    return result

class Bot:
    """A script's handle on a serving game, for everything that is not H.

    session: a Session to use (default: one started for this script and ended with it); caps: what the script will
    change, declared up front: 'config' (bridge settings, put back when it ends); name: how the bot's logs name it (default
    the script's file name); script: the script's file (default the caller's), its SHA-256 goes into the audit; native / dlss: for the
    session it starts itself (no session given), as Session's: native by default, DLSS quality with dlss=True or --dlss.

        with Bot(caps=['config']) as bot:
            bot.set('Unified lighting', 'Hair strands in depth', 'false')
            bot.job('hair_front', mode='action', map=4, mapmatch='Beach', member=[(card, 1)], shots='group')
    """

    MODULES = ('core',)

    def __init__(self, session=None, caps=(), name=None, script=None, native=None, dlss=None, dirty='stop'):
        self._own = session is None
        self.session = session or Session(native=native, dlss=dlss).start()
        self.script = script or _caller_script()
        self.name = name or (os.path.splitext(os.path.basename(self.script))[0] + '_' + uuid.uuid4().hex[:6])
        self.caps = tuple(caps)
        # 2026-11-17: a kept scene is reused only for a script that asks - the 'keep' capability, added for
        # sessions the standalone renderer leaves serving (KKSBOT_INSTANCE_KEEP=1); every other script gets a fresh load from
        # a scene command, as before (regress_slots_ab.py reloads the same scene on purpose)
        if getattr(self.session, 'keep', False) and 'keep' not in self.caps:
            self.caps = self.caps + ('keep',)
        # 2026-12-11 (WP9 9D, the standalone line): KKSBOT_INSTANCE_KEEPMAP=1 - a main-game scene that differs from the kept one
        # only in its members keeps the map and swaps the group (the bot's 'keepmap'; implies 'keep')
        if os.environ.get('KKSBOT_INSTANCE_KEEPMAP') == '1' and os.environ.get('KKSBOT_INSTANCE') == '1':
            self.caps = self.caps + tuple(c for c in ('keep', 'keepmap') if c not in self.caps)
        try:
            self.hello = self.call('hello', script=self.script, sha256=_sha256(self.script), modules=list(self.MODULES),
                                   caps=list(self.caps))
            self._check_render_settings(dirty)
        except BaseException:
            # 2026-11-13 (the review of that day's work): a run refused here used to leave the game running and the render
            # lock held until the idle timeout (10 min, or 2 with someone queued), because close() never ran
            try:
                self.close()
            except Exception:
                pass
            raise

    def _check_render_settings(self, dirty):
        """2026-11-13: the settings that decide which renderer draws the picture and its whole brightness, as the game has
        them now (the bot's hello reads them). A run of a killed script once left the reference path tracer on and Exposure 4
        behind, and three lines judged path-traced, over-exposed pictures before anyone noticed.
        dirty: 'stop' (default) raise, 'clean' put them back (needs caps=['config']), 'warn' print, 'ignore' say nothing."""
        # an older bot DLL does not send the field at all: nothing to say, and the protection starts when it is rebuilt
        off = self.hello.get('renderSettingsDirty') or []
        if not off or dirty == 'ignore':
            return
        lines = ['  %s | %s = %s (clean: %s)' % tuple(one.split('|')) for one in off]
        what = 'the game\'s render settings are not clean:\n' + '\n'.join(lines)
        if dirty == 'clean':
            try:
                done = self.call('renderclean')
            except BotError as e:  # an older bot DLL has no such command
                print('WARNING ' + what + '\n  (renderclean is not in this bot: %s)' % e, flush=True)
                return
            print(what + '\n  -> put back: %d' % len(done.get('restored', [])), flush=True)
            return
        if dirty == 'warn':
            print('WARNING ' + what, flush=True)
            return
        raise BotError(what + '\n  A killed run leaves these behind and every picture after it is of something else.\n'
                                '  Fix: run with Bot(..., dirty="clean") once, or set them in this run, or pass dirty="warn"\n'
                                '  if this script means to use them.')

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()

    def close(self):
        """The script is done: the settings it changed put back (and the game ended if this script started it)."""
        try:
            if self.session.alive():
                self.call('bye')
        finally:
            if self._own:
                self.session.close()

    def call(self, command, **args):
        """Any command by its name (the reference: docs/bot/API.md); returns its result."""
        return self.session.call(self.name, command, args)

    @property
    def folder(self):
        """The session's folder: the pictures, run.log, audit.jsonl."""
        return self.session.folder

    def ping(self):
        """The bot's version and where the game is."""
        return self.call('ping')

    def api(self):
        """Every command the bot has (its module, capabilities, parameters)."""
        return self.call('api')['commands']

    def wait(self, seconds):
        """Waits (real time; the game runs on)."""
        return self.call('wait', seconds=seconds)

    def title(self):
        """Back to the title."""
        return self.call('title')

    def set(self, section, key, value):
        """A bridge setting changed until the script ends (needs caps=['config']). Body-fluid settings are H's."""
        return self.call('set', section=section, key=key, value=str(value))

    def camera_pan(self, rate=20.0, seconds=3.0, distance=0.0):
        """2026-11-13: the camera the last shots() left, turned at a steady rate for some seconds of game time, in the
        background (returns at once: start a burst next). distance 0 turns it in place, more orbits it about the point that
        far ahead. For the upscalers' motion checks (a still scene hides what only shows in motion)."""
        return self.call('camera_pan', rate=rate, seconds=seconds, distance=distance)

    def camera_effects(self):
        """What draws on the main camera's picture: {'camera', 'rect', 'components': [{'type', 'enabled', 'settings'}] (its
        components with an OnRenderImage), 'stack': [{'volume', 'type', 'active', 'settings'}] (the post-processing stack's)}."""
        return self.call('camera_effects')

    def camera_effect(self, type_name, enabled):
        """A test tool (needs caps=['config']): every main-camera component and post-processing effect of this full type name on
        or off until the script ends. Returns {'components', 'stack'}: how many it changed."""
        return self.call('camera_effect', type=type_name, enabled=bool(enabled))

    def body_shader(self, shader='Koikano/main_skin', seconds=4.0):
        """A test tool (needs caps=['config']): the women's body materials put on this shader as another plugin would, then left
        for some seconds. Returns {'before', 'given', 'after'}: each material's shader and skin class."""
        return self.call('body_shader', shader=shader, seconds=seconds)

    def keep_card_textures(self, cards):
        """Cards whose textures stay in video memory after their character is removed (needs caps=['config']; the bridge's
        [Performance] Card textures kept after their character, full-test 09bc65e and later). Every other card's Material
        Editor textures are freed with her character. cards: card files (paths or names: only the file name counts, the
        folder not); [] keeps none (the default). Declare only for a test that switches back to the same card again and
        again in one session and cares about the load time (the kept card's textures are reused, no PNG decoded again);
        what is not declared is freed. Put back when the script ends, like set()."""
        names = [os.path.basename(str(c)) for c in cards]
        return self.set('Performance', 'Card textures kept after their character', ';'.join(n for n in names if n))

    def restore(self):
        """Every setting this script changed, back as it was."""
        return self.call('restore')

    def record(self, frames=8, fps=30, timeout=900):
        """Records with VideoExport (needs caps=['config']): this many frames at this frame rate, no video made. Returns
        {'folder': the frames' folder, 'frames': how many, 'capture': VideoExport's capture plugin, 'seconds': ...}."""
        return self.session.call(self.name, 'record', {'frames': frames, 'fps': fps, 'timeout': timeout}, timeout=timeout + 60)

    def _check(self, text):
        if is_h_job(text):
            raise BotError('this job holds H keys: use kksbot.h.HBot (docs/bot_h)')

    def job(self, name, **keys):
        """Runs one job (the job file format's keys, docs/bot/使用手册.md) from the title: loads its scene, takes its
        shots. Returns {'ran': bool, 'jobs': [...], 'pictures': [file names in the session folder]}."""
        return self.job_text(job_text(name, **keys))

    def job_text(self, text):
        """Runs one job block given as text."""
        self._check(text)
        return self.call('job', text=text)

    def scene(self, name, **keys):
        """Loads a main-game scene and keeps it for shots(): the scene keys of the job format (mode=action is implied: map
        / mapmatch, cycle (one time of day), member=[(card, outfit), ...], place / door / near, facelight, settle, mouth,
        sweat). A setting changed between two shots() is compared on the very same scene, without a reload."""
        keys.setdefault('mode', 'action')
        text = job_text(name, **keys)
        self._check(text)
        return _kept_note(self.call('scene', text=text))

    def comparable(self, exposure=None):
        """Pictures meant to be compared across loads, builds or lines (2026-12-14; needs caps=['config']): the
        eye's dead zone 0 (the exposure goes all the way to its target - three loads of one studio scene 0.057 stop apart with
        the dead zone, 0.002 without), and every later shots() of this script asks for a camera cut before each picture
        (eyecut=1: the exposure set at once to its target and the characters' highlight protection counted from zero - one load
        of a scene had kept -0.4 stop of it, the next none). exposure: the adapted exposure every picture is held at (the
        exposure command: a reference picture's json 'exposure' divided by [Unified lighting] Exposure), for pixel A/B where the
        exposure must not be part of the difference; it also holds what the meter would decide, so leave it out when the meter
        is what is compared. Everything goes back at bye. Returns the exposure command's result, or None."""
        self.set('Eye adaptation', 'Dead zone (stops)', '0')
        self._comparable = True
        if exposure is not None:
            return self.call('exposure', value=exposure)
        return None

    def shots(self, name, **keys):
        """Pictures of the kept scene: the shot keys of the job format (shots, groupviews, views, faceviews / facedist,
        bodyviews, cameraviews, portraits, sweep (needs caps=['config']), debugshot / debugviews, burst..., holdeye, eyecut,
        settle). name is the pictures' prefix. After comparable(), eyecut=1 unless given. Returns {'pictures': [file names in
        the session folder]}."""
        if getattr(self, '_comparable', False) and 'eyecut' not in keys:
            keys['eyecut'] = 1
        text = job_text(name, **keys)
        self._check(text)
        return self.call('shots', text=text)

    def studio_scene(self, path, settle=10):
        """The studio only (Session(studio=True)): loads a scene file (relative to UserData/Studio/scene, or a full path) and
        keeps it for shots(shots='default', ...): the studio's camera as the scene left it. Returns {'scene', 'characters', 'people':
        [{'name', 'shown'}]}: who= of locate() and the other per-character commands counts them in that order, the shown first."""
        return self.call('studioscene', path=path, settle=settle)

    def panel_list(self):
        """The players' settings panel (F7) as it stands in the rendering style in force. Returns {'controls': [{'category',
        'kind', 'label', 'section', 'key', 'value', 'default', 'shown', 'movable', 'control', 'min', 'max', 'step', ...}],
        'web': the web panel's address with its token}."""
        return self.call('panellist')

    def panel_set(self, label, value):
        """A setting changed through the players' settings panel as a hand on its control changes it (needs caps=['config']):
        found by its label among what the style in force shows, the slider's range and step applied. Raises with the reason
        when the panel shows no such control, it is greyed, or it is text only. Returns {'section', 'key', 'asked', 'value'}."""
        return self.call('panelset', label=label, value=str(value))

    def studio_card(self, card=None, who=0, anime=None, settle=6, outfit=None):
        """The studio only, after studio_scene(): one of the scene's characters becomes another card (relative to
        UserData/chara/female, or a full path; the pose, the place and the scene stay) and / or takes one of the studio's poses
        (anime='group,category,no'). Returns {'name', 'anime'}."""
        args = {'who': who, 'settle': settle}
        if card:
            args['card'] = card
        if anime:
            args['anime'] = anime
        if outfit is not None:  # the coordinate, 0 - 6
            args['outfit'] = int(outfit)
        return self.call('studiocard', **args)

    def studio_save(self):
        """The studio only: saves the open scene the studio's way, moved into UserData/Studio/scene/_kksrt_test. Returns {'file'}."""
        return self.call('studiosave')

    def screencap(self, name, width=None, height=None, rate=None):
        """Screencap's supersampled screenshot of what the camera sees now (rendered at size x rate, scaled down), saved as
        <name>.png with <name>.json in the session folder. Without width / height / rate: Screencap's own settings. Returns
        {'picture', 'size', 'rendered', 'seconds', 'mean', 'superResolutionBefore', 'superResolutionAfter', ...}."""
        args = {'name': name}
        for key, value in (('width', width), ('height', height), ('rate', rate)):
            if value is not None:
                args[key] = value
        return self.call('screencap', **args)

    def capture_fps(self, fps):
        """Unity's fixed capture frame rate, as a frame-by-frame recorder (VideoExport) sets it while it records; 0 ends it.
        The bridge renders at full quality meanwhile ([Performance] Full quality while recording)."""
        return self.call('capturefps', fps=fps)

    def cycle(self, cycle, settle=2):
        """Another time of day for the kept scene ('Daytime', 'Evening', 'Night', ...): its map loaded again at that time, the
        group where it stood; about 10 s instead of 30 for leave() and scene(). Returns {'cycle', 'seconds'}."""
        return self.call('cycle', cycle=cycle, settle=settle)

    def gomap(self, mapmatch='', map=-1, settle=0):
        """The kept scene's player goes to another map as through a door (the game's additive map change, the time of day
        kept; the group stays behind): what the eye and the white balance meet walking around (2026-11-14). Returns
        {'map', 'name', 'seconds'}."""
        return self.call('gomap', mapmatch=mapmatch, map=map, settle=settle)

    def record_start(self, name, seconds=30, every=0.25, width=480):
        """Records the screen as the player sees it (fades and interface included) in the background, every `every` s of
        real time for `seconds` - through map loads too (2026-11-14). Returns at once; record_wait() gives the record."""
        return self.call('record_start', name=name, seconds=seconds, every=every, width=width)

    def record_wait(self, stop=False):
        """Waits for record_start's recording (stop=True: ends it now): {'frames': count, 'record': '<name>_rec.json'}
        (each frame's time, frame number, the bridge's exposure, loading or not, the map)."""
        return self.call('record_wait', stop=1 if stop else 0)

    def outfit(self, outfit, who=-1, gameway=False):
        """Another outfit of the card (0 plain, 1 swimsuit, 2 pajamas, 3 bath, more with MoreOutfits) for one member of the kept
        scene (who: the place in the group) or every member (-1). Returns {'changed': ['name: outfit', ...], 'naked': [...],
        'unloadOnReload': the game's flag as found}. gameway: as the main game re-dresses an NPC on a location change, with the
        reload's unload of unused assets switched off around it. Raises when the outfit left someone naked (an empty outfit of
        the card): nude is H - pick another outfit."""
        args = {'outfit': outfit, 'who': who}
        if gameway:
            args['gameway'] = 1
        return self._dressed(self.call('outfit', **args), outfit)

    def _dressed(self, result, outfit):
        if result.get('naked') and 'h' not in self.MODULES:
            raise BotError('outfit %s left %s naked (the card has nothing in it): nude is H - pick another outfit (bot.outfit)'
                           % (outfit, ', '.join(result['naked'])))
        return result

    def member(self, who, card, outfit=None):
        """Another card in member who's place of the kept scene, standing where she stood (outfit: the card's, default the
        one the member wore). Returns {'name', 'outfit', 'seconds', 'naked'}; raises as outfit() does when she stands naked."""
        args = {'who': who, 'card': card}
        if outfit is not None:
            args['outfit'] = outfit
        return self._dressed(self.call('member', **args), outfit)

    def burst_start(self, name, times='0-3/0.1', size='960x540'):
        """Starts a burst from the camera as the last shots() left it, in the background: returns at once ({'frame',
        'gameTime'}), so what the script does next happens during it. burst_wait() gives the frames."""
        return self.call('burst_start', name=name, times=times, size=size)

    def burst_wait(self):
        """The burst burst_start() began, finished: {'frames': [file names], 'record': the json with each frame's number,
        game time and statistics}."""
        return self.call('burst_wait')

    def move(self, who=0, dx=0.0, dy=0.0, dz=0.0, turn=0.0):
        """A member of the kept scene moved at once (metres in the world, degrees about the vertical); returns the {'frame',
        'gameTime'} it happened at."""
        return self.call('move', who=who, dx=dx, dy=dy, dz=dz, turn=turn)

    def locate(self, who=0, bones=()):
        """Where a kept scene's character is, read at the frame's end: {'name', 'eyes': [x, y, z], 'front': level unit vector
        the face looks along, 'root', 'forward', 'bones': {name: [x, y, z] or None}}. For a script's own views."""
        return self.call('locate', who=who, bones='|'.join(bones))

    @staticmethod
    def view(name, eyes, front, distance=0.6, yaw=0.0, rise=0.02):
        """A views= entry looking at eyes from distance metres along front turned yaw degrees about the vertical (as Unity's
        Quaternion.AngleAxis turns it, the face views' way: 70 their left, -70 their right) and rise metres up:
        'name:x,y,z>tx,ty,tz'."""
        import math
        a = math.radians(yaw)
        fx, fz = front[0], front[2]
        dx, dz = fx * math.cos(a) + fz * math.sin(a), -fx * math.sin(a) + fz * math.cos(a)
        frm = (eyes[0] + dx * distance, eyes[1] + rise, eyes[2] + dz * distance)
        return '%s:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % ((name,) + frm + tuple(eyes))

    def list_entries(self, category):
        """A game list (with the mods'): [{'id', 'name'}]; category e.g. 'mt_nip', 'mt_underhair'. Mods' ids change every
        start: match by name."""
        return self.call('list', category=category)['entries']

    def chara_type(self, category, value):
        """A body type (mt_nip, mt_underhair) on every woman of the kept scene, by id or name; theirs back on leave()."""
        return self.call('chara_type', category=category, value=str(value))

    def export_texture(self, prop, renderer='body', who=0, file=None):
        """A texture of a kept scene's character's renderer as PNG in the session folder (e.g. '_overtex1', the nipple
        overlay). Returns {'file', 'texture', 'size'}."""
        args = {'property': prop, 'renderer': renderer, 'who': who}
        if file:
            args['file'] = file
        return self.call('export_texture', **args)

    def export_mesh(self, channel='b', threshold=0.01, renderer='body', who=0, file=None):
        """A mesh region by vertex colour (bind pose, mesh space; "v ..." and "t ..." lines). Returns {'file', 'vertices',
        'triangles'}."""
        args = {'channel': channel, 'threshold': threshold, 'renderer': renderer, 'who': who}
        if file:
            args['file'] = file
        return self.call('export_mesh', **args)

    def shader_census(self, list_file, out='shaders.jsonl', unload_every=20, stop_mb=0):
        """The zipmod shader census's game side (tools/rtbot/scripts/zipmod_shader_census.py drives it): every shader of the
        asset bundles listed in list_file (one a line: the extracted file, a tab, its zipmod, a tab, its entry), each asked of
        the bridge what its unified shading would do with it; one JSON line a shader into out in the session folder. Returns
        {'bundles', 'listed', 'shaders', 'asked', 'own', 'held', 'notLoaded', 'seconds', 'out', 'stopped', 'bridge'}."""
        return self.call('shadercensus', list=list_file, out=out, unloadevery=unload_every, stopmb=stop_mb)

    def scene_materials(self, file='scene_materials.jsonl', hidden=False):
        """Every renderer of the open scene (map, studio items, characters, particles) with its materials as they are now and the
        shader each had before the bridge took it over, one JSON line a material slot. Returns {'file', 'renderers', 'materials'}."""
        return self.call('scenematerials', file=file, hidden=1 if hidden else 0)

    def studio_items(self, match='', file='studio_items.jsonl'):
        """The studio only: the items that can be added (the game's and the mods'), one JSON line each into file; match: a regular
        expression on the item's, category's, file's or bundle's name. Returns {'file', 'items' (all), 'written'}."""
        return self.call('studioitems', match=match, file=file)

    def studio_item(self, group, category, no, pos=None, rot=None, scale=None, keep=True, materials=None):
        """The studio only: adds an item to the open scene (pos / rot / scale: three numbers each). materials: a file its
        materials are appended to as the game made them. keep=False: taken away again. Returns {'key', 'renderers', 'center', 'size'}."""
        args = {'group': group, 'category': category, 'no': no, 'keep': 1 if keep else 0}
        for name, value in (('pos', pos), ('rot', rot), ('scale', scale)):
            if value is not None:
                args[name] = ','.join('%g' % v for v in value)
        if materials:
            args['materials'] = materials
        return self.call('studioitem', **args)

    def material_probe(self, material, set='', light=1, backdrop=0, save='', textures=False):
        """A material of the open scene drawn alone before a camera, with properties set on a copy (set='_Color=1,0,0,1;_Mask=white'):
        what its own shader does with them. Returns {'mean' (linear rgba), 'found', 'shader', 'textures' (textures=True: each saved)}."""
        return self.call('materialprobe', material=material, set=set, light=light, backdrop=backdrop, save=save, textures=1 if textures else 0)

    def leave(self):
        """Leaves the kept scene and goes back to the title."""
        return self.call('leave')

    def job_file(self, path):
        """Runs every job of a job file (a name in tools/rtbot/jobs, or a path); returns their results in order."""
        if not os.path.isabs(path) and not os.path.exists(path):
            path = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'jobs', path if path.endswith('.txt') else path + '.txt')
        with open(path, encoding='utf-8-sig') as f:
            blocks = split_jobs(_expand_job(f.read()))  # 2026-12-16: %CARDS% and the like (tools/kks_paths.py)
        return [self.job_text(b) for b in blocks]


def _expand_job(text):
    """a job file's placeholders (%CARDS%, %GAME%, %USERCARDS%, %USERGAME%) as this machine's paths"""
    if '%' not in text:
        return text
    import sys
    sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..'))
    import kks_paths
    return kks_paths.expand_job(text)
