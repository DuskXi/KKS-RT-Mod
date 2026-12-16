<!-- 由 tools/rtbot/gen_api.py 从代码生成（命令的 [BotCommand] / [BotParam] 标注和 Python 文档字符串），不要手改 -->

# 渲染 bot API（非 H）

脚本写法、会话、审计见 [使用手册.md](使用手册.md)。H（彻底脱光、H 场景、体位、H 动作、抽插、射精和体液）不在这里，在独立目录 docs/bot_h/，普通脚本不用看。

## Python：`kksbot.core.Bot`

A script's handle on a serving game, for everything that is not H.

session: a Session to use (default: one started for this script and ended with it); caps: what the script will
change, declared up front: 'config' (bridge settings, put back when it ends); name: how the bot's logs name it (default
the script's file name); script: the script's file (default the caller's), its SHA-256 goes into the audit; native / dlss: for the
session it starts itself (no session given), as Session's: native by default, DLSS quality with dlss=True or --dlss.

    with Bot(caps=['config']) as bot:
        bot.set('Unified lighting', 'Hair strands in depth', 'false')
        bot.job('hair_front', mode='action', map=4, mapmatch='Beach', member=[(card, 1)], shots='group')

### `api()`

Every command the bot has (its module, capabilities, parameters).

### `body_shader(shader='Koikano/main_skin', seconds=4.0)`

A test tool (needs caps=['config']): the women's body materials put on this shader as another plugin would, then left
for some seconds. Returns {'before', 'given', 'after'}: each material's shader and skin class.

### `burst_start(name, times='0-3/0.1', size='960x540')`

Starts a burst from the camera as the last shots() left it, in the background: returns at once ({'frame',
'gameTime'}), so what the script does next happens during it. burst_wait() gives the frames.

### `burst_wait()`

The burst burst_start() began, finished: {'frames': [file names], 'record': the json with each frame's number,
game time and statistics}.

### `call(command, **args)`

Any command by its name (the reference: docs/bot/API.md); returns its result.

### `camera_effect(type_name, enabled)`

A test tool (needs caps=['config']): every main-camera component and post-processing effect of this full type name on
or off until the script ends. Returns {'components', 'stack'}: how many it changed.

### `camera_effects()`

What draws on the main camera's picture: {'camera', 'rect', 'components': [{'type', 'enabled', 'settings'}] (its
components with an OnRenderImage), 'stack': [{'volume', 'type', 'active', 'settings'}] (the post-processing stack's)}.

### `camera_pan(rate=20.0, seconds=3.0, distance=0.0)`

2026-11-13: the camera the last shots() left, turned at a steady rate for some seconds of game time, in the
background (returns at once: start a burst next). distance 0 turns it in place, more orbits it about the point that
far ahead. For the upscalers' motion checks (a still scene hides what only shows in motion).

### `capture_fps(fps)`

Unity's fixed capture frame rate, as a frame-by-frame recorder (VideoExport) sets it while it records; 0 ends it.
The bridge renders at full quality meanwhile ([Performance] Full quality while recording).

### `chara_type(category, value)`

A body type (mt_nip, mt_underhair) on every woman of the kept scene, by id or name; theirs back on leave().

### `close()`

The script is done: the settings it changed put back (and the game ended if this script started it).

### `comparable(exposure=None)`

Pictures meant to be compared across loads, builds or lines (2026-12-14; needs caps=['config']): the
eye's dead zone 0 (the exposure goes all the way to its target - three loads of one studio scene 0.057 stop apart with
the dead zone, 0.002 without), and every later shots() of this script asks for a camera cut before each picture
(eyecut=1: the exposure set at once to its target and the characters' highlight protection counted from zero - one load
of a scene had kept -0.4 stop of it, the next none). exposure: the adapted exposure every picture is held at (the
exposure command: a reference picture's json 'exposure' divided by [Unified lighting] Exposure), for pixel A/B where the
exposure must not be part of the difference; it also holds what the meter would decide, so leave it out when the meter
is what is compared. Everything goes back at bye. Returns the exposure command's result, or None.

### `cycle(cycle, settle=2)`

Another time of day for the kept scene ('Daytime', 'Evening', 'Night', ...): its map loaded again at that time, the
group where it stood; about 10 s instead of 30 for leave() and scene(). Returns {'cycle', 'seconds'}.

### `export_mesh(channel='b', threshold=0.01, renderer='body', who=0, file=None)`

A mesh region by vertex colour (bind pose, mesh space; "v ..." and "t ..." lines). Returns {'file', 'vertices',
'triangles'}.

### `export_texture(prop, renderer='body', who=0, file=None)`

A texture of a kept scene's character's renderer as PNG in the session folder (e.g. '_overtex1', the nipple
overlay). Returns {'file', 'texture', 'size'}.

### `folder`

The session's folder: the pictures, run.log, audit.jsonl.

### `gomap(mapmatch='', map=-1, settle=0)`

The kept scene's player goes to another map as through a door (the game's additive map change, the time of day
kept; the group stays behind): what the eye and the white balance meet walking around (2026-11-14). Returns
{'map', 'name', 'seconds'}.

### `job(name, **keys)`

Runs one job (the job file format's keys, docs/bot/使用手册.md) from the title: loads its scene, takes its
shots. Returns {'ran': bool, 'jobs': [...], 'pictures': [file names in the session folder]}.

### `job_file(path)`

Runs every job of a job file (a name in tools/rtbot/jobs, or a path); returns their results in order.

### `job_text(text)`

Runs one job block given as text.

### `keep_card_textures(cards)`

Cards whose textures stay in video memory after their character is removed (needs caps=['config']; the bridge's
[Performance] Card textures kept after their character, full-test 09bc65e and later). Every other card's Material
Editor textures are freed with her character. cards: card files (paths or names: only the file name counts, the
folder not); [] keeps none (the default). Declare only for a test that switches back to the same card again and
again in one session and cares about the load time (the kept card's textures are reused, no PNG decoded again);
what is not declared is freed. Put back when the script ends, like set().

### `leave()`

Leaves the kept scene and goes back to the title.

### `list_entries(category)`

A game list (with the mods'): [{'id', 'name'}]; category e.g. 'mt_nip', 'mt_underhair'. Mods' ids change every
start: match by name.

### `locate(who=0, bones=())`

Where a kept scene's character is, read at the frame's end: {'name', 'eyes': [x, y, z], 'front': level unit vector
the face looks along, 'root', 'forward', 'bones': {name: [x, y, z] or None}}. For a script's own views.

### `material_probe(material, set='', light=1, backdrop=0, save='', textures=False)`

A material of the open scene drawn alone before a camera, with properties set on a copy (set='_Color=1,0,0,1;_Mask=white'):
what its own shader does with them. Returns {'mean' (linear rgba), 'found', 'shader', 'textures' (textures=True: each saved)}.

### `member(who, card, outfit=None)`

Another card in member who's place of the kept scene, standing where she stood (outfit: the card's, default the
one the member wore). Returns {'name', 'outfit', 'seconds', 'naked'}; raises as outfit() does when she stands naked.

### `move(who=0, dx=0.0, dy=0.0, dz=0.0, turn=0.0)`

A member of the kept scene moved at once (metres in the world, degrees about the vertical); returns the {'frame',
'gameTime'} it happened at.

### `outfit(outfit, who=-1, gameway=False)`

Another outfit of the card (0 plain, 1 swimsuit, 2 pajamas, 3 bath, more with MoreOutfits) for one member of the kept
scene (who: the place in the group) or every member (-1). Returns {'changed': ['name: outfit', ...], 'naked': [...],
'unloadOnReload': the game's flag as found}. gameway: as the main game re-dresses an NPC on a location change, with the
reload's unload of unused assets switched off around it. Raises when the outfit left someone naked (an empty outfit of
the card): nude is H - pick another outfit.

### `panel_list()`

The players' settings panel (F7) as it stands in the rendering style in force. Returns {'controls': [{'category',
'kind', 'label', 'section', 'key', 'value', 'default', 'shown', 'movable', 'control', 'min', 'max', 'step', ...}],
'web': the web panel's address with its token}.

### `panel_set(label, value)`

A setting changed through the players' settings panel as a hand on its control changes it (needs caps=['config']):
found by its label among what the style in force shows, the slider's range and step applied. Raises with the reason
when the panel shows no such control, it is greyed, or it is text only. Returns {'section', 'key', 'asked', 'value'}.

### `ping()`

The bot's version and where the game is.

### `record(frames=8, fps=30, timeout=900)`

Records with VideoExport (needs caps=['config']): this many frames at this frame rate, no video made. Returns
{'folder': the frames' folder, 'frames': how many, 'capture': VideoExport's capture plugin, 'seconds': ...}.

### `record_start(name, seconds=30, every=0.25, width=480)`

Records the screen as the player sees it (fades and interface included) in the background, every `every` s of
real time for `seconds` - through map loads too (2026-11-14). Returns at once; record_wait() gives the record.

### `record_wait(stop=False)`

Waits for record_start's recording (stop=True: ends it now): {'frames': count, 'record': '<name>_rec.json'}
(each frame's time, frame number, the bridge's exposure, loading or not, the map).

### `restore()`

Every setting this script changed, back as it was.

### `scene(name, **keys)`

Loads a main-game scene and keeps it for shots(): the scene keys of the job format (mode=action is implied: map
/ mapmatch, cycle (one time of day), member=[(card, outfit), ...], place / door / near, facelight, settle, mouth,
sweat). A setting changed between two shots() is compared on the very same scene, without a reload.

### `scene_materials(file='scene_materials.jsonl', hidden=False)`

Every renderer of the open scene (map, studio items, characters, particles) with its materials as they are now and the
shader each had before the bridge took it over, one JSON line a material slot. Returns {'file', 'renderers', 'materials'}.

### `screencap(name, width=None, height=None, rate=None)`

Screencap's supersampled screenshot of what the camera sees now (rendered at size x rate, scaled down), saved as
<name>.png with <name>.json in the session folder. Without width / height / rate: Screencap's own settings. Returns
{'picture', 'size', 'rendered', 'seconds', 'mean', 'superResolutionBefore', 'superResolutionAfter', ...}.

### `set(section, key, value)`

A bridge setting changed until the script ends (needs caps=['config']). Body-fluid settings are H's.

### `shader_census(list_file, out='shaders.jsonl', unload_every=20, stop_mb=0)`

The zipmod shader census's game side (tools/rtbot/scripts/zipmod_shader_census.py drives it): every shader of the
asset bundles listed in list_file (one a line: the extracted file, a tab, its zipmod, a tab, its entry), each asked of
the bridge what its unified shading would do with it; one JSON line a shader into out in the session folder. Returns
{'bundles', 'listed', 'shaders', 'asked', 'own', 'held', 'notLoaded', 'seconds', 'out', 'stopped', 'bridge'}.

### `shots(name, **keys)`

Pictures of the kept scene: the shot keys of the job format (shots, groupviews, views, faceviews / facedist,
bodyviews, cameraviews, portraits, sweep (needs caps=['config']), debugshot / debugviews, burst..., holdeye, eyecut,
settle). name is the pictures' prefix. After comparable(), eyecut=1 unless given. Returns {'pictures': [file names in
the session folder]}.

### `studio_card(card=None, who=0, anime=None, settle=6, outfit=None)`

The studio only, after studio_scene(): one of the scene's characters becomes another card (relative to
UserData/chara/female, or a full path; the pose, the place and the scene stay) and / or takes one of the studio's poses
(anime='group,category,no'). Returns {'name', 'anime'}.

### `studio_item(group, category, no, pos=None, rot=None, scale=None, keep=True, materials=None)`

The studio only: adds an item to the open scene (pos / rot / scale: three numbers each). materials: a file its
materials are appended to as the game made them. keep=False: taken away again. Returns {'key', 'renderers', 'center', 'size'}.

### `studio_items(match='', file='studio_items.jsonl')`

The studio only: the items that can be added (the game's and the mods'), one JSON line each into file; match: a regular
expression on the item's, category's, file's or bundle's name. Returns {'file', 'items' (all), 'written'}.

### `studio_save()`

The studio only: saves the open scene the studio's way, moved into UserData/Studio/scene/_kksrt_test. Returns {'file'}.

### `studio_scene(path, settle=10)`

The studio only (Session(studio=True)): loads a scene file (relative to UserData/Studio/scene, or a full path) and
keeps it for shots(shots='default', ...): the studio's camera as the scene left it. Returns {'scene', 'characters', 'people':
[{'name', 'shown'}]}: who= of locate() and the other per-character commands counts them in that order, the shown first.

### `title()`

Back to the title.

### `view(name, eyes, front, distance=0.6, yaw=0.0, rise=0.02)`

A views= entry looking at eyes from distance metres along front turned yaw degrees about the vertical (as Unity's
Quaternion.AngleAxis turns it, the face views' way: 70 their left, -70 their right) and rise metres up:
'name:x,y,z>tx,ty,tz'.

### `wait(seconds)`

Waits (real time; the game runs on).

## Python：`kksbot.sheets`（比较和排图，不用游戏）

Pictures compared and laid out (no game needed): side by side with their difference, contact sheets, the region two
frames differ in. Each picture's record (<picture>.json, bot 0.7.0) says what differs between two pictures' settings.

    from kksbot.sheets import compare, sheet, changed_region
    r = compare('a.png', 'b.png', 'a_vs_b.png')       # r['mean'], r['p99'], r['settings'] (what differs)

### `changed_region(a, b, threshold=12, pad=0.05)`

The box (left, top, right, bottom) where two frames differ by more than threshold (0-255, any channel), grown by pad
of the picture's size; None when they do not differ.

### `compare(a, b, out=None, box=None, width=1280, gain=4.0)`

a | b | |a - b| x gain, one row, each scaled to width / 3; box crops both first (e.g. changed_region). Returns the
mean and 99th-percentile difference (0-255), the share of pixels apart by more than 24, the differing settings, out.

### `lighting_apart(a, b, tolerance=0.02)`

What lit two pictures differently, from their records' 'lighting' part (bot 0.7.0: the bridge's shader values for its
lights, sky, glow and meter; Unity's lights on; the render settings): {'name': (a's, b's)} for each value apart by more
than tolerance (relative).

### `record(picture)`

A picture's record (<picture>.json), or {} when it has none.

### `settings_apart(a, b)`

The bridge settings two pictures were taken with that differ: {'Section|Key': (a's, b's)}.

### `sheet(pictures, out, columns=2, width=480, labels=None)`

The pictures in a grid, columns wide, each width pixels, labelled (default: their file names).

## Python：`kksbot.checks`（自动判定通过 / 不通过，不用游戏）

Automatic pass / fail for a script's pictures (no game needed): each check measures, compares with a limit and is kept;
report() prints the table, writes checks.json beside the pictures and says whether everything passed.

    from kksbot.checks import Checks
    ck = Checks(bot.folder)
    ck.picture(p)                                   # healthy: not black / blown, no missing-shader magenta, no fireflies, record
    ck.same(a, b, mean=3)                           # a setting that must not show: the two pictures alike
    ck.differs(a, b, mean=0.5)                      # a change that must show
    ck.not_noisier(a, b, by=1.25)                   # b's grain on flat surfaces not above a's by more than 25 %
    ck.stat(p, 'KKS_RTBridge.unifiedLive', equal=True)
    ok = ck.report()                                # or sys.exit(ck.exit_code())

The default limits come from measured bot pictures (2026-11-04, 36 pictures of 12 jobs, day and night, rooms and outside):
mean luminance 41 - 123 (0 - 255; a moonlit night, as 0.10.83 draws it: 2.7 - 3.1, three quarters of it below 4), the share
below 4 up to 0.35 in the others (the minshuku at night), above 251 up to 0.016, magenta (the
error shader's 255, 0, 255) none, fireflies 0 - 6.6 per megapixel (85 on the beach by day: the sky through the leaves, single
bright pixels among dark ones - a broken ray tracer's sparkles run to thousands), the flat-surface grain (10th percentile of
32 x 32 blocks) 0.05 - 0.63. Each limit sits well outside what was seen, so a check fails on a broken picture, not on a dark scene.

### `grain(picture, block=32, percentile=10)`

The grain on the picture's flattest surfaces (0 - 255 of luminance): Immerkaer's estimate of the noise's sigma in each
block x block block, the given percentile of the blocks (low: the flat ones, where grain shows; edges and texture raise
the others).

### `health(picture)`

A picture's health measures: mean luminance, the shares black (< 4) and blown (> 251), the share of the error
shader's magenta, fireflies (pixels 60 above all 8 neighbours) per megapixel, the flat-surface grain.

### `Checks(self, folder)`

The checks of one script's run; folder: where checks.json goes (the session folder) and where bare picture names are
looked for.

### `Checks.differs(self, a, b, mean=0.5)`

Two pictures apart: their mean difference at least mean (a change that must show).

### `Checks.exit_code(self)`



### `Checks.not_noisier(self, a, b, by=1.25)`

b's grain on flat surfaces at most by times a's (grain is worse than mild softness).

### `Checks.passed`



### `Checks.picture(self, picture, mean=(0.5, 250.0), black=0.95, blown=0.5, magenta=0.0005, fireflies=300.0, grain=1.5, live=True)`

A healthy picture: its mean luminance inside mean, at most black / blown of it black / blown, no more than
magenta of the error shader's colour, fireflies per megapixel and grain at most these; with live, the record says the
unified lighting was running. Each measure a check of its own; True when all passed.

### `Checks.report(self, quiet_passed=False)`

The table printed (failures first), checks.json written; True when every check passed.

### `Checks.same(self, a, b, mean=3.0, p99=None)`

Two pictures alike: their mean difference (0 - 255) at most mean (and its 99th percentile at most p99). The bot's
people breathe and sway between shots: 3 - 9 seen for the same view seconds apart; a held pose is far closer.

### `Checks.stat(self, picture, path, most=None, least=None, equal=None)`

A number of the picture's record: 'KKS_RTBridge.rayTracingGpuMs' (a plugin's statistic) or a record field
('exposure', 'camera.fov'); at most most, at least least, or equal to equal.

## Python：`kksbot.look`（观感指标，不用游戏；观感基准集见 [观感基准集.md](观感基准集.md)）

Look metrics of a picture (no game needed): the numbers the look bench (scripts/look_bench.py, docs/bot/观感基准集.md) puts
side by side for our render, the game's own picture (vanilla), the card author's pictures and the reference videos.

    from kksbot.look import measure, METRICS
    m = measure('a.png')                                     # the whole picture's metrics
    m = measure('a.png', record=rec, locate=loc)             # + subject vs background and face / body skin, placed by the bot's
                                                             #   camera (the picture's record) and the character's bones (bot.locate)
    m = measure('ref.png', face_box=(x0, y0, x1, y1))        # + face skin inside a box (0 - 1 of the picture), for pictures the
                                                             #   bot did not take (an author's render, a video frame)

Definitions (2026-11-12, from the wallpaper comparison's statistics, docs/release/观感对比_壁纸视频.md, now reusable): the whole
picture is measured 960 pixels wide on its display values (sRGB 0 - 1); luma = Rec. 709 weights on the display values, luminance
Y = the same weights on linear values; Lab is CIE L*a*b* (D65) from sRGB. Faces and skin are measured at full size.

### `measure(path, record=None, locate=None, face_box=None, skin_box=None, body_skin=True)`

Every metric of one picture: {key: value or None} (METRICS' keys) plus where face / skin / subject came from.

record: the picture's bot record (default: <picture>.json when it is there); locate: bot.locate()'s answer for the character
in it (eyes, front, bones; BONES are the ones used) - with both, subject_bg, face_* and skin_* are measured where the camera
saw her. face_box / skin_box: boxes (x0, y0, x1, y1, 0 - 1) for pictures without them (an author's render). body_skin=False:
no body skin (an outfit that covers the belly and thighs: cloth would be measured as skin).

### `whole_picture(rgb, subject=None)`

The whole-picture metrics of rgb (display values, measured as given: pass it WIDTH wide); subject: a bool mask of the same
size for subject_bg.

### `skin_stats(rgb, polygons)`

Skin inside the polygons (pixels of rgb), patch by patch: a patch counts when MIN_SKIN_SHARE of it looks like skin, or
when it is too dark to tell (median L* < 20 with skin's hue or no colour: a face the light left dark must read dark -
2026-11-12: filtering by L* first kept a dark face's few lit hair strands and read it bright); a patch on cloth (a
one-piece swimsuit over the belly) does not. L = the median L* of every pixel of the patches that count; a, b, hue, C = medians over their skin-like pixels, when
those are MIN_SKIN_SHARE of them. None when no patch counts.

### `subject_mask(camera, locate, size)`

The character as capsules on her bones plus a head sphere, drawn into a mask of size (W, H) (bool, H x W); None without
bones.

### `face_patches(camera, locate)`

Two cheek patches (3 x 2.4 cm, 3 cm beside and below the eyes' midpoint) as pixel polygons of the full picture.

### `skin_patches(camera, locate)`

Body skin patches as pixel polygons: the belly (between cf_j_spine01 and cf_j_waist01 or the hips) and the middle of each
thigh, 6 x 6 cm facing the camera (in a swimsuit these are bare).

### `camera_of(record)`

The camera of a bot picture's record (<picture>.json): position, forward, vertical fov (degrees), picture size.

### `project(points, camera, size=None)`

World points (N x 3) to pixels (N x 2, from the top left) of a picture size (W, H) (default the camera's) and their depth
(N); depth <= 0 is behind the camera.

### `overlay(path, m, width=960)`

The picture (width wide) with where it was measured: the subject's outline (cyan, its mask from the bones), the face and
skin patches (yellow, green). For checking that the numbers measured the right place.

### `distance(value, rng)`

How far value lies outside the range [lo, hi] (0 inside; None when either is missing).

### `verdict(key, now, prev, rng)`

'worse' / 'better' / 'changed' / '' for one metric between the previous run and now: with a target range, worse when now
lies further outside it by more than the metric's tol; without one, changed when it moved by more than tol.

### `percentiles(values, q=(20, 80))`

The q percentiles [lo, hi] of the values that are there (None, NaN left out); None when none are: a target range.

## 游戏里的命令（core 模块）

脚本用 `bot.call(名字, 参数=...)` 也能直接调用。

### `api`

Every command: its module, capabilities, parameters (the reference gen_api.py writes as documents).

### `body_shader`

需要的能力：`config`

A TEST TOOL: every woman's body material put on this shader, as another plugin would, then left for seconds. Result: each material's shader and skin class before, right after and at the end.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `shader` | string |  |  | the shader's full name, e.g. Koikano/main_skin |
| `seconds` | float |  |  | how long to wait for the bridge (default 4) |

### `burst_start`

Starts a burst of the kept scene from the camera as the last shots left it, in the background: the command returns at once (its frame and game time), so the next commands happen during the burst. burst_wait gives the frames. One burst at a time.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `name` | string |  |  | the frames' prefix (<name>_burst_burst_<s>s.png, and <name>_burst_burst.json with each frame's number) |
| `times` | string | `0-3/0.1` |  | the moments in game time, the bursttimes= format (from-to/step, commas) |
| `size` | string | `960x540` |  | the frames' size, WxH |

### `burst_wait`

Waits for the burst burst_start began; its frames (file names) and the record with each frame's number, game time and statistics.

### `bye`

The script is done: the settings it changed put back. The session goes on for the next script.

### `camera_effect`

需要的能力：`config`

A TEST TOOL: every main-camera component of this type (its full type name, as camera_effects lists it) enabled or not, and every post-processing effect of this type in the volumes active or not, until the script says bye. Result: how many of each.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `type` | string |  |  | the full type name, e.g. UnityStandardAssets.ImageEffects.DepthOfField |
| `enabled` | bool |  |  | on (true) or off (false) |

### `camera_effects`

What draws on the main camera's picture: its components with an OnRenderImage (enabled or not, their numeric settings) and the post-processing stack's effects in the volumes (active or not). Result: camera, rect, components [{type, enabled, settings}], stack [{volume, type, active, settings}].

### `camera_pan`

Moves the camera the last shots left (pinned) at a steady rate for some seconds of game time, in the background (returns at once: start a burst next): turned about the vertical where it stands (distance 0) or orbited about the point that far ahead. For the upscalers' motion checks.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `rate` | number | `20` | deg/s | the turn's speed (negative: the other way) |
| `seconds` | number | `3` | s | how long (game time) |
| `distance` | number | `0` | m | 0 turns in place; more orbits about the point this far ahead |

### `capturefps`

Unity's fixed capture frame rate (Time.captureFramerate), as a frame-by-frame recorder such as VideoExport sets it while it records; 0 ends it (and the session's end).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `fps` | number |  |  | frames per second, 0 off |

### `chara_type`

A body type set on every woman of the kept scene as the maker sets it (mt_nip: nipple type, mt_underhair: pubic hair type), by id or by name; their own put back when the scene is left.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `category` | string |  |  | mt_nip or mt_underhair |
| `value` | string |  |  | the entry's id or name (list gives them) |

### `cycle`

Another time of day for the kept main-game scene: the map loaded again at that time (its sun, sky and lamps), the group back where it stood. About 10 s. Result: the time now and the seconds it took.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `cycle` | string |  |  | ActionGame.Cycle.Type: Daytime, Evening, Night, ... (the job key cycle=) |
| `settle` | number | `2` | s | after the reload (shots' steady= waits for the eye) |

### `export_mesh`

A region of a kept scene's character's mesh (its vertices whose colour channel is above a threshold, and the triangles with one of them), bind pose, mesh space: "v i x y z nx ny nz u0 v0 u2 v2 r g b a" and "t a b c" lines (0.6.56's underhair_mesh.txt, for any channel and renderer).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `channel` | string | `b` |  | the vertex colour's r, g, b or a |
| `threshold` | number | `0.01` |  |  |
| `renderer` | string | `body` |  | a part of the renderer's name; body: the body |
| `who` | int | `0` |  |  |
| `file` | string |  |  | the file's name (default <character>_<renderer>_<channel>.txt) |

### `export_texture`

A texture of a kept scene's character's renderer saved as PNG in the session folder (as the material holds it now: overlays composited by the game, cards' own textures).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `property` | string |  |  | the material's texture property, e.g. _MainTex, _overtex1 (nipple overlay), _overtex2 (pubic hair) |
| `renderer` | string | `body` |  | a part of the renderer's name; body: the body |
| `who` | int | `0` |  | the character: 0 the heroine (or the group's first), 1 ... the group's next |
| `file` | string |  |  | the PNG's name (default <character>_<renderer>_<property>.png) |
| `slot` | int | `0` |  | the renderer's material slot (2026-11-13; beyond the submeshes: layers drawn again) |

### `exposure`

需要的能力：`config`

The eye's exposure forced to this value (the bridge's adapted exposure before its own Exposure factor; 0: the eye adapts again), until the script says bye. For repeatable stills.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `value` | number |  |  | the adapted exposure to hold (> 0), or 0 to let go |

### `gomap`

The kept main-game scene's player goes to another map as through a door (the game's additive map change, the time of day kept); the group stays behind. Result: the map now and the seconds it took.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `mapmatch` | string |  |  | a part of the map's name (as scene's mapmatch=) |
| `map` | int | `-1` |  | the map's number (when no mapmatch) |
| `settle` | number | `0` | s | after the load |

### `greycard`

A matte grey card in the scene (a quad, Unity's Standard shader: albedo as given, no gloss, no metal; lit and shadowed as any prop): what a known reflectance reads beside the character. One card: a second call moves it; remove=1 takes it away. Result: its renderer's bounds and the shader its material has now.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `pos` | string |  |  | x,y,z of its centre in the scene (m) |
| `rot` | string | `0,0,0` |  | x,y,z degrees; at 0 its lit face looks along -z |
| `size` | number | `0.2` | m | its side |
| `albedo` | number | `0.18` |  | linear reflectance |
| `colour` | string |  |  | r,g,b linear reflectance instead of albedo (a card of a known colour, a skin tone) |
| `remove` | int | `0` |  |  |

### `hello`

A script's first command: who it is, and what it will use. Commands of a module it did not open, or needing a capability it did not declare, are refused. The Python classes send it themselves.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `script` | string |  |  | the script's file |
| `sha256` | string |  |  | the script file's SHA-256, for the audit |
| `modules` | list of string | `["core"]` |  | core (everything not H); h (fully undressing, H scenes, positions, motions, body fluids) |
| `caps` | list of string | `[]` |  | config (bridge settings changed for the script, put back after); fluids (body fluids fired, h only) |

### `job`

Runs one block of the job file format (docs/bot/浣跨敤鎵嬪唽.md; the keys in RtBot.cs's Job) from the title: the scene loaded, its shots taken, back to the title. Its H keys (mode=freeh, pose, hmotion, nude, siru, malesilhouette) need the h module; set / sweep / timingsweep the config capability; a fluid setting in them the fluids capability. Result: whether it ran through and the pictures it wrote.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `text` | string |  |  | the job block's lines (name=... first) |

### `leave`

Leaves the kept scene (its characters let go) and goes back to the title.

### `list`

A list of the game's (with the mods'): every entry's id and name. Mods' ids are given out anew each start: match by name.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `category` | string |  |  | ChaListDefine.CategoryNo, e.g. mt_nip (nipple types), mt_underhair (pubic hair types) |

### `locate`

Where a kept scene's character is, read at the frame's end (the pose as drawn): her eyes (the two eye transforms the game turns), where her face looks (level), her root's position and forward, and the bones asked for. For a script's own views (views=name:x,y,z>tx,ty,tz) and bursts.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `who` | int | `0` |  | the member's place in the group (an H scene: 0 = the heroine; the studio: the scene's characters as studioscene lists them, the shown ones first) |
| `bones` | string |  |  | bone names, | between (e.g. cf_j_head|cf_j_spine03) |

### `maker`

From the title into the character maker with a new woman (the title's female maker button) and keeps it for shots (shots=default: the maker's camera). Result: the character's name and how long it took.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `settle` | number |  |  | the most s to wait once the maker is up (default 15): it ends sooner once the bridge has taken the character's materials over and taken nothing more for 2 s (at least 3 s) |

### `makercard`

In the kept maker (maker first): loads a card onto the character as the maker's load window does. Result: her name and seconds.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `card` | string |  |  | the card's full path |

### `makercopy`

In the kept maker: copies every clothes part of one coordinate onto another with the maker's own copy (CvsClothesCopy.CopyClothes) and puts that coordinate on. Result: the parts' ids before and after.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `from` | int |  |  | the coordinate copied |
| `to` | int |  |  | the coordinate written |

### `makeroutfit`

In the kept maker (maker first): switches the character to another of her coordinates (0-3, more with MoreOutfits) the way the maker's coordinate buttons do. Result: the coordinate now and seconds.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `outfit` | int |  |  | the coordinate to switch to |

### `materialprobe`

Draws a material of the open scene alone on a quad facing a camera (one white light from the camera, intensity light) and returns the picture's mean colour (linear), with properties set on a copy of it: what its shader does with them. textures=1 also saves every texture the material holds, as a shader samples it (sRGB-encoded PNG).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `material` | string |  |  | a part of the material's name (the first that has it) |
| `set` | string |  |  | name=value;... a number, r,g,b,a, or for a texture white / black / none / u / v (a ramp of that coordinate) / red / green / blue / alpha (that channel alone) |
| `light` | number | `1` |  |  |
| `who` | int | `-1` |  | 2026-12-15: a kept scene's character whose renderers are searched (0 the heroine ...); -1: every renderer of the scene, the first match (another character's material of the same name may come first) |
| `backdrop` | number | `0` |  | the grey behind it (linear) |
| `save` | string |  |  | a PNG of the picture, 256 x 256, in the session folder |
| `textures` | int | `0` |  |  |

### `materials`

Every renderer of a kept scene's character with its materials as they are now (shader, queue, keywords, every property the shader declares, textures with size and id, a property block's values) as a text file in the session folder.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `who` | int | `0` |  | the character: 0 the heroine (or the group's first), 1 ... the group's next |
| `file` | string |  |  | the file's name (default <character>_materials.txt) |

### `member`

Another card in a member's place in the kept main-game scene: the member removed, the card loaded, dressed and standing where she stood. Result: the name, outfit and seconds it took.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `who` | int |  |  | the member's place in the group (0 = the first) |
| `card` | string |  |  | the card's full path |
| `outfit` | int | `the member's` |  | the card's outfit |

### `mesh_census`

How many Mesh objects with a name are loaded (Resources.FindObjectsOfTypeAll: scene and asset copies alike), to see copies made at run time being destroyed; eyes=: the kept scene's character's eyes held at an opening (0 closed).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `name` | string | `cf_O_face` |  | the mesh's exact name |
| `eyes` | number | `-1` |  | 0..1: the eyes' largest opening, blinking off; below 0: left alone |
| `who` | int | `0` |  |  |

### `move`

Moves a member of the kept main-game scene at once (this frame): by dx, dy, dz metres in the world and turned by turn degrees about the vertical. Result: the frame and game time it happened at (to find it in a burst's record).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `who` | int | `0` |  | the member's place in the group |
| `dx` | number | `0` | m |  |
| `dy` | number | `0` | m |  |
| `dz` | number | `0` | m |  |
| `turn` | number | `0` | deg |  |

### `nextweek`

The game's next day of the week for the kept main-game scene (ActionGame.Cycle.NextWeek; no reload: for what watches the day, like the liquid's dry traces). Result: the day before and now.

### `outfit`

Another outfit of the card for members of the kept scene (dressed fully; the H scene's heroine needs the h module). Result: each one's name and outfit.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `outfit` | int |  |  | the card's outfit: 0 plain, 1 swimsuit, 2 pajamas, 3 bath, more with MoreOutfits |
| `who` | int | `-1` |  | the member's place in the group (0 = the first); -1 every member |
| `gameway` | int | `0` |  | 1: as the main game re-dresses an NPC on a location change (NPC.SynchroCoordinate): the reload's unload of unused assets switched off around it (VRAM line, 2026-11-13) |

### `panellist`

The players' settings panel (F7) as it stands in the rendering style in force: every control with its category, label, the config entry it writes (section, key), value, default, whether the style shows it (shown), whether a hand can move it (movable: not greyed), its kind of control and a slider's range and step. Result: controls (a list), web (the web panel's address with its token).

### `panelset`

需要的能力：`config`

A setting changed through the players' settings panel as a hand on its control changes it: found by its label among what the style in force shows, a slider's range and step applied; refused with the reason when the panel shows no such control, or it is greyed, or it is text only. Held until the script says bye. Result: section, key, asked, value.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `label` | string |  |  | the control's label as the panel shows it |
| `value` | string |  |  | the value (a number, true / false, a choice's English name) |

### `ping`

The bot's version, where the game is (title, or the scene's name) and the scripts said hello.

### `quit`

Ends the session: every script's settings put back, the game ended through its own way out.

### `rayframe`

需要的能力：`config`

The converged still's first frame traced at this ray frame number (the seed of the rays' random numbers; even, > 0; 0: as they come), until the script says bye. For stills compared run against run.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `value` | number |  |  | the frame number (even, > 0), or 0 to let go |

### `record`

需要的能力：`config`

Records with VideoExport (installed in the test copy): this many frames at this frame rate, no video made (the frames kept). Its own settings are put back after. Result: the frames' folder, how many, the capture plugin, the seconds it took.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `frames` | number |  |  | pictures to record |
| `fps` | number |  |  | the recording's frame rate |
| `timeout` | number |  | s | longest wait for the recording |

### `record_start`

Records the screen (as shown, the game's own fades and interface included) in the background every `every` seconds of real time for `seconds`; the command returns at once. record_wait gives the frames.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `name` | string |  |  | the frames' prefix (<name>_rec_000.jpg ..., <name>_rec.json) |
| `seconds` | number | `30` | s |  |
| `every` | number | `0.25` | s |  |
| `width` | int | `480` |  | the frames' width (the height as the screen's) |

### `record_wait`

Waits for the recording record_start began; its frames and record (<name>_rec.json: each frame's time from the start, frame number, exposure, loading and map).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `stop` | int | `0` |  | 1: end the recording now instead of at its seconds |

### `renderclean`

需要的能力：`config`

The settings that decide which renderer draws the picture and its whole brightness put back to their clean values (what hello reports as polluted). For a run that found a game left dirty by a killed run.

### `restore`

Every setting this script changed, back as it was (bye does it too).

### `savecard`

Saves a character's card into the session folder as the game does (ChaFileControl.SaveCharaFile, so every plugin writes its data) and reads it back into a new card. Result: per plugin, the bytes of its data in the live card and in the one read back.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `who` | int | `0` |  | the member's place in the group; in the maker, its character |
| `file` | string |  |  | the file's name |

### `scene`

Loads a main-game scene and keeps it (until leave, title, job or another scene): the scene keys of the job format (mode=action; map / mapmatch, cycle (one time of day), member=<card>|<outfit> lines, place / door / near / spawn / save, facelight, settle, and the held mouth / sweat). Then shots commands take its pictures; set changes between them. H scenes are the h module's.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `text` | string |  |  | the scene's keys, one per line (name= gives the pictures' prefix) |

### `scenematerials`

Every renderer of the open scene (map, studio items, characters, particles) with its materials as they are now, one JSON line a material slot: path, renderer type, layer, shown, bounds, the shader, the shader before the bridge took it over (own) and by what (by: room / water), queue, RenderType, light modes, keywords, every property the shader declares (textures as name, size and id; tilings), a property block's values.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `file` | string | `scene_materials.jsonl` |  | the file's name in the session folder |
| `hidden` | int | `0` |  | 1: the disabled and inactive renderers too |

### `screencap`

Screencap's supersampled screenshot of what the camera sees now (its Capture: rendered at size x rate, scaled down to size), saved as <name>.png with <name>.json (size, rate, seconds, the super resolution before and after, the exposure). Without width / height / rate: Screencap's own settings.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `name` | string |  |  | the picture's file name in the session folder, without .png |
| `width` | number | `Screencap's` | px | the picture's width |
| `height` | number | `Screencap's` | px | the picture's height |
| `rate` | number | `Screencap's` |  | the supersampling (Screencap's downscaling rate: 2 renders 2x each way) |

### `set`

需要的能力：`config`

A bridge setting (its BepInEx config) changed until the script says bye (or sets it again).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `section` | string |  |  | the config's section, e.g. Unified lighting |
| `key` | string |  |  | the setting's name as the config file has it |
| `value` | string |  |  | as the config file would have it |

### `shadercensus`

The zipmod shader census's game side: every shader of the asset bundles listed (files already extracted), one JSON line each in the session folder - its name, properties, passes, queue and what the bridge's unified shading would do with it for each part (KKSRTBridge.ShaderCensus.Ask). Each bundle loaded, read and unloaded at once; one the game already holds is read from the loaded one (by its name) and left loaded. Lines by their type: begin (a bundle about to be read: a crash names its bundle), shader (name, supported, queue, renderType, properties [name, type, flags, description, attributes, default, range, dimension], passes [name, lightMode], signature, bridge: the measured facts (lit, seeThrough, solid, additive, multiplies) and kinds - clothes, skin, hair, layer, faceLayer, faceMeshLayer, faceMeshPart, iris, sclera, room - each with target (null: left), route, left (why), notUnderstood, protocol, coverage, protocolNotUnderstood; room also way and withoutPlace; reused: a signature met earlier in the session, whose first line has the properties, passes and answer), bundle (loaded own / held / no, scene, shaders, ms, error), memory (every unloadevery bundles). Asked with the shader's own defaults (its queue, no textures set). tools/rtbot/scripts/zipmod_shader_census.py drives it.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `list` | string |  |  | a text file (UTF-8), one bundle a line: its file, a tab, the zipmod it came from, a tab, its entry in the zipmod (abdata/...) |
| `out` | string | `shaders.jsonl` |  | the JSON lines file in the session folder (appended) |
| `unloadevery` | int | `20` |  | Resources.UnloadUnusedAssets after this many bundles |
| `stopmb` | number | `0` | MB | stops early (stopped: memory) when Unity's reserved memory passes this after an unload; 0: never |

### `shots`

Takes pictures of the kept scene: the shot keys of the job format (shots, groupviews, views, faceviews / facedist, bodyviews, cameraviews, portraits, sweep (needs config), debugshot / debugviews, burst..., holdeye, settle (s before the first)). name= is the pictures' prefix. Result: the pictures written.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `text` | string |  |  | the shot keys, one per line |

### `studiobuild`

The studio only: an empty scene with one character in a pose under the studio's own light, saved into UserData/Studio/scene/_kksrt_test. Result: the file. Load it with studioscene.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `card` | string |  |  | the character's .png, relative to UserData/chara/female, or a full path |
| `outfit` | int |  |  | the coordinate, 0 - 6 |
| `pose` | string |  |  | group/category/number (studioposes) |
| `posetime` | number |  |  | where in the pose's clip it stands still, 0 - 1 (default 0) |
| `map` | int |  |  | the studio's map number (default -1: none) |
| `place` | string |  |  | where the character stands, x,y,z,yaw (default 0,0,0,0) |
| `light` | string |  |  | the studio's character light: X,Y,intensity,r,g,b - X and Y the panel's two sliders, written into the scene's data. Where the light points in the loaded scene: studioscene's lightForward / lightElevation (docs/bot/API.md: under the bridge the angles do not move it at present) |
| `background` | string |  |  | a picture of UserData/bg, or r,g,b |
| `effects` | string |  |  | SceneInfo fields name=value;... (enableBloom, bloomIntensity, enableVignette, enableDepth, aceNo, ...) |
| `bone` | string |  |  | what the camera looks at (default cf_J_Nose_tip) |
| `offset` | string |  |  | the point looked at moved by right,up (m, against the camera) |
| `camera` | string |  |  | distance,yaw about the character (0 from the front),pitch (down positive),roll,field of view |
| `more` | string |  |  | further characters: card|outfit|group/category/number|posetime|x,y,z,yaw; ... (2026-12-14, the skin line's stage-end scene) |
| `lights` | string |  |  | studio lights: kind (0 directional, 1 point, 2 spot)|x,y,z|rx,ry|intensity|r,g,b|range|spot angle; ... |

### `studiocard`

The studio only, after studioscene: one of the scene's characters becomes another card (the studio's own change of character: the pose, the place and the scene stay), and / or takes one of the studio's poses. Result: the character's name, the pose in force (group, category, no).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `who` | int |  |  | the character, as studioscene lists them (default 0) |
| `card` | string |  |  | the card's .png, relative to UserData/chara/female, or a full path; none: the card stays |
| `anime` | string |  |  | a pose of the studio's list as group,category,no; none: the pose stays |
| `outfit` | int |  |  | the coordinate the character wears, 0 - 6; none: as the card comes |
| `settle` | number |  |  | s to wait after the change (default 6) |

### `studiofind`

The studio only: the loaded scene's renderers whose name or parents' names hold one of the texts (comma separated), at most 80: name path, bounds centre x,y,z and size x,y,z (m), the object's yaw. Result: objects.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `match` | string |  |  | parts of names, comma separated (bench,chair,sofa,isu,bed) |

### `studioitem`

The studio only: adds an item to the open scene, as its add list does. Result: its key in the scene and its renderers' bounds; with materials=<file> its materials as the game made them (before the bridge takes them over) are appended to that JSON lines file. keep=0: taken away again in the same call.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `group` | int |  |  |  |
| `category` | int |  |  |  |
| `no` | int |  |  |  |
| `pos` | string |  |  | x,y,z in the scene (m); none: where the studio puts it |
| `rot` | string |  |  | x,y,z degrees |
| `scale` | string |  |  | x,y,z |
| `keep` | int | `1` |  |  |
| `materials` | string |  |  | a file in the session folder |

### `studioitems`

The studio only: the items that can be added (the game's and the mods'), one JSON line each: group, category and no (what studioitem takes), their names, the bundle and the file in it.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `match` | string |  |  | a regular expression the item's, category's, file's or bundle's name must match (no case); none: all |
| `file` | string | `studio_items.jsonl` |  | the file's name in the session folder |

### `studiomaps`

The studio only: its maps (number and name) whose name holds the text. Result: maps.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `match` | string |  |  | part of a name; empty: all |

### `studioposes`

The studio only: its poses (group/category/number and name) whose name, category or group holds the text, at most 200. Result: poses.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `match` | string |  |  | part of a name; empty: all |

### `studiosave`

The studio only: saves the open scene the studio's own way (a new file in UserData/Studio/scene), then moves it into UserData/Studio/scene/_kksrt_test. Result: the file.

### `studioscene`

The studio only (run_jobs.ps1 -Studio): loads a scene file and keeps it for shots (shots=default: the studio's camera as the scene left it). Result: the scene's name, how many characters it has and each one's name and whether it is shown (people), in the order who= counts them (locate and the other per-character commands): the shown ones first.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `path` | string |  |  | the scene's .png, relative to UserData/Studio/scene, or a full path |
| `settle` | number |  |  | the most s to wait after loading (default 10): it ends sooner once the bridge has taken the new scene's materials over and taken nothing more for 2 s (at least 3 s) |

### `test_freeze`

需要的能力：`config`

TESTING ONLY: holds the game's main thread (Thread.Sleep) for this many seconds - no frame, no heartbeat: the watchdog outside the game (run_jobs.ps1) must end the game after its allowed stall (180 s) and write hung.json.

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `seconds` | number |  | s | how long the main thread sleeps |

### `timescale`

Unity's Time.timeScale: 0 holds the game (animation, physics, the liquid) while pictures go on - the liquid line's stills of one state under several views; 1 as usual (and at the session's end).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `scale` | number |  |  | 0 - 1 |

### `title`

Back to the title (where every job starts), the scene's characters let go.

### `wait`

Waits this long (real time; the game runs on).

| 参数 | 类型 | 默认 | 单位 | 说明 |
|---|---|---|---|---|
| `seconds` | number |  | s |  |
