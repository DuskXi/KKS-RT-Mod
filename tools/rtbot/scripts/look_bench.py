"""The look bench (2026-11-12: trying switches one at a time on the look line is not enough - a fixed set of cards x
scenes x views, re-shot as a whole after every picture change, with numbers). Reads tools/rtbot/look_bench.yaml, shoots every
view with the bridge (ours) and without it (vanilla: the game's own picture, Session(vanilla=True)), puts ours | vanilla |
the card author's picture side by side, measures each picture (kksbot/look.py) and writes a report: the metrics against the
target ranges (look_bench_targets.json) and against the previous run, the ones that got worse listed apart.
Docs: docs/bot/观感基准集.md.

    python tools/rtbot/scripts/look_bench.py [run] [--install] [--build <checkout>] [--scenes main_day,studio_room]
        [--cards vulpis,shu] [--sides ours,vanilla] [--full] [--out <history folder>] [--note "what changed"]
        [--into <run folder>]   (re-shoot the --scenes / --sides into that run, theirs replaced; the rest stays)
        [--set "Style|Rendering style|Photoreal;..."]   (ours: these settings for the run, put back after; the previous run
                                                          compared is the latest one with the same settings)
        [--pin <settings.json>] (bridge settings held for the run: {"Section|Key": "value"}, as the pictures' records name them;
                                 set before --set's)
    python tools/rtbot/scripts/look_bench.py report <run folder> [--against <run folder>]   (again from the pictures, no game)
    python tools/rtbot/scripts/look_bench.py targets                                         (target ranges from the references)

run: one game start per side and kind (main game, studio): ours_main, vanilla_main, ours_studio, vanilla_studio, each its own
session folder inside the run folder; shots.json lists every picture with the character's bones (bot.locate) at the shot.
--install puts the build of --build (default: the main checkout, whose bin is the current build) in before each session.
--full: 4K with MSAA (default the bot's fast look test, 1920 x 1080).
Super resolution (2026-11-12, docs/bot/超分默认.md): the bench runs native, explicitly (the bot's default is DLSS quality; the
history is native and must not mix). --dlss: ours with DLSS quality, recorded in run.json and the report; a report against a
previous run of the other mode says so at the top.
--pin (2026-11-13: an A/B pins every setting the measurement depends on in the job itself, both arms, instead of
relying on the test copy's file - vertical sync had been turned on in between): each ours session sets them (bot.set)
before its first shot; run.json, the log and the report name them. BepInEx writes a set value into the config file at once and
the bot puts the old one back when the bench's script ends: a run killed before that (TaskStop) leaves the pinned values there.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import math
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
RTBOT = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(RTBOT))
sys.path.insert(0, RTBOT)
import numpy as np  # noqa: E402
import yaml  # noqa: E402
from PIL import Image, ImageDraw, ImageFont  # noqa: E402

from kksbot import Bot, BotError, Session  # noqa: E402
from kksbot import look  # noqa: E402
from kksbot.look import METRICS  # noqa: E402

BENCH = os.path.join(RTBOT, 'look_bench.yaml')
TARGETS = os.path.join(RTBOT, 'look_bench_targets.json')
CHARA = kks_paths.card()
LOCATE_BONES = sorted(set(look.BONES) | {'cf_J_Nose_tip', 'cf_j_waist01'})
SIDES = ('ours', 'vanilla')
SIDE_NAMES = {'ours': '我们', 'vanilla': '原版', 'ref': '作者'}


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def load_bench(path=BENCH):
    with open(path, encoding='utf-8') as f:
        return yaml.safe_load(kks_paths.expand_job(f.read()).replace('\\', '/'))  # %NOTES% / %HOME%: reference pictures outside the repository


def main_checkout():
    """The main worktree (its bin is the current build; its renders/look_bench keeps every line's runs together)."""
    try:
        out = subprocess.run(['git', '-C', ROOT, 'rev-parse', '--path-format=absolute', '--git-common-dir'], capture_output=True,
                             text=True, timeout=20)
        common = out.stdout.strip()
        if out.returncode == 0 and common:
            return os.path.dirname(os.path.normpath(common))
    except (OSError, subprocess.SubprocessError):
        pass
    return ROOT


def git_state(checkout):
    def run(*a):
        try:
            r = subprocess.run(['git', '-C', checkout] + list(a), capture_output=True, text=True, timeout=20, encoding='utf-8')
            return r.stdout.strip() if r.returncode == 0 else ''
        except (OSError, subprocess.SubprocessError):
            return ''
    return dict(checkout=checkout, commit=run('rev-parse', '--short', 'HEAD'), branch=run('rev-parse', '--abbrev-ref', 'HEAD'),
                changed=len([l for l in run('status', '--porcelain', '--untracked-files=no').splitlines() if l.strip()]))


def card_path(card):
    return card['card'] if os.path.isabs(card['card']) else os.path.join(CHARA, card['card'].replace('/', os.sep))


# ---- shooting -------------------------------------------------------------------------------------------------------------------

def _picture(result, prefer='_body_'):
    """The shot's picture: a kept scene's shots take the game camera's default view too (<name>_default.png) beside the body
    view; the body view is the one (the list comes sorted by name)."""
    pics = [p for p in result.get('pictures', []) if p.endswith('.png') and '_dbg_' not in p]
    preferred = [p for p in pics if prefer and prefer in p]
    return (preferred or pics or [None])[0]


def shoot_main(bot, bench, scenes, cards_only, side, folder, run_dir, log, shots):
    """The main-game scenes of one map in one kept scene: cards swapped in place, the time of day changed in place. Each shot
    goes into shots as it is taken (a session that fails half way keeps what it took)."""
    cards, views = bench['cards'], bench['views']
    current, loaded = None, False
    for key, sc in scenes:
        order = [c for c in sc['cards'] if not cards_only or c in cards_only]
        if not order:
            continue
        if current in order:  # the card already standing first: one swap fewer
            order.remove(current)
            order.insert(0, current)
        if not loaded:
            first = cards[order[0]]
            log('%s: loading %s (%s) with %s' % (side, sc['mapmatch'], sc['cycle'], first['name']))
            bot.scene('lb', member=[(card_path(first), first.get('outfit', 1))], settle=8, map=sc['map'], mapmatch=sc['mapmatch'],
                      spawn=sc['spawn'], door=sc['door'], cycle=sc['cycle'])
            current, loaded = order[0], True
        else:
            log('%s: time of day -> %s' % (side, sc['cycle']))
            bot.cycle(sc['cycle'])
        for ck in order:
            card = cards[ck]
            if ck != current:
                log('%s: card -> %s' % (side, card['name']))
                bot.member(0, card_path(card), outfit=card.get('outfit', 1))
                bot.wait(3)
                current = ck
            for vk in sc['views']:
                entry = dict(id='%s.%s.%s' % (key, ck, vk), scene=key, card=ck, view=vk, side=side)
                try:
                    r = bot.shots('%s_%s_%s' % (key, ck, vk), shots='bodyonly', bodyviews=views[vk]['bodyview'], portraits='',
                                  holdeye=0, steady=10)
                    pic = _picture(r)
                    entry['locate'] = bot.locate(0, bones=LOCATE_BONES)
                    if pic:
                        entry['picture'] = os.path.relpath(os.path.join(folder, pic), run_dir)
                        _exposure_of(entry, folder, pic)
                    else:
                        entry['error'] = 'no picture: %s' % r.get('pictures')
                except BotError as e:
                    entry['error'] = str(e)
                log('  %s %s' % (entry['id'], entry.get('picture') or entry.get('error')))
                shots.append(entry)
    return shots


def pick_character(bot, count, record, log):
    """The studio scene's character the picture is of: each one located (bot.locate), the one whose eyes the camera sees inside
    the frame, shown (not hidden by the scene), largest and nearest the middle. The bot lists the studio's characters since
    2026-11-12 (before, locate knew only the first FindObjectsOfType gave: in cs0000916 one lying in the dark house, not the
    girl the picture is of). Returns (who, locate) or (None, None)."""
    camera = look.camera_of(record) if record else None
    if camera is None:
        return None, None
    W, H = camera['size']
    best = None
    for who in range(min(int(count or 1), 16)):
        try:
            loc = bot.locate(who, bones=LOCATE_BONES)
        except BotError:
            continue
        if not loc.get('eyes') or loc.get('shown') is False:
            continue
        xy, z = look.project([loc['eyes']], camera)
        x, y = xy[0]
        if z[0] <= 0.1 or not (0 <= x < W and 0 <= y < H):
            continue
        off = math.hypot(x / W - 0.5, y / H - 0.5)
        score = look.pixels_per_metre(camera, z[0]) * (1.0 - min(off, 0.7))
        if best is None or score > best[0]:
            best = (score, who, loc)
    if best is None:
        log('  no character has her eyes in the frame')
        return None, None
    log('  measured on character %d (%s)' % (best[1], best[2].get('name')))
    return best[1], best[2]


def shoot_studio(bot, scenes, side, folder, run_dir, log, shots):
    for key, sc in scenes:
        entry = dict(id='%s.scene.default' % key, scene=key, card='scene', view='default', side=side)
        try:
            log('%s: studio scene %s' % (side, sc['scene']))
            loaded = bot.studio_scene(sc['scene'], settle=20)
            r = bot.shots(key, shots='default', portraits='', holdeye=0, steady=10)
            pic = _picture(r, prefer='_default')
            record = _load_json(os.path.join(folder, os.path.splitext(pic)[0] + '.json'), {}) if pic else {}
            # character: false in the yaml = the whole picture only (when the character the camera sees best is not the subject)
            who, loc = pick_character(bot, loaded.get('characters', 1), record, log) if sc.get('character', True) else (None, None)
            if loc:
                entry['locate'], entry['who'] = loc, who
            if pic:
                entry['picture'] = os.path.relpath(os.path.join(folder, pic), run_dir)
                _exposure_of(entry, folder, pic)
            else:
                entry['error'] = 'no picture: %s' % r.get('pictures')
        except BotError as e:
            entry['error'] = str(e)
        log('  %s %s' % (entry['id'], entry.get('picture') or entry.get('error')))
        shots.append(entry)
    return shots


def _exposure_of(entry, folder, pic):
    """2026-11-13 (the photoreal meter does not settle within 30 s in some scenes): the camera's exposure at the
    shot and whether the eye was held, from the picture's record, so a metric's drift that is the exposure's shows."""
    record = _load_json(os.path.join(folder, os.path.splitext(pic)[0] + '.json'), {}) or {}
    if record.get('exposure') is not None:
        entry['exposure'] = record['exposure']
    if record.get('eyeHeld') is not None:
        entry['eye_held'] = record['eyeHeld']


# 2026-11-13 (the look line: the test copy's config drifted - film curve AgX, meter the characters first, depth of field off -
# and a run against the last one mixed that with the rendering's own changes): the settings at the shot, against the code's
# defaults and the previous run, listed in the report
SKIP_SECTIONS = ('General', 'Web control', 'Dumps', 'Creator', 'Materials', 'Debug')


def _shot_settings(run_dir, shots=None):
    shots = shots if shots is not None else _load_json(os.path.join(run_dir, 'shots.json'), [])
    for s in shots:
        if s.get('side') == 'ours' and s.get('picture'):
            rec = _load_json(os.path.splitext(os.path.join(run_dir, s['picture']))[0] + '.json', {}) or {}
            if rec.get('settings'):
                return rec['settings']
    return {}


def _code_defaults():
    rows = _load_json(os.path.join(ROOT, 'docs', 'release', 'settings_layers.json'), []) or []
    return {'%s|%s' % (r['section'], r['key']): r.get('default') for r in rows if 'section' in r and 'key' in r}


def _same_value(a, b):
    if isinstance(b, bool):
        return str(a).lower() == str(b).lower()
    try:
        return abs(float(a) - float(b)) < 1e-6
    except (TypeError, ValueError):
        return str(a) == str(b)


def _settings_lines(run_dir, shots, prev_dir):
    now = _shot_settings(run_dir, shots)
    if not now:
        return []
    keep = lambda k, v: k.split('|')[0] not in SKIP_SECTIONS and '+' not in str(v)  # noqa: E731 (hotkeys out)
    defaults = _code_defaults()
    off_default = ['%s = %s（默认 %s）' % (k, v, defaults[k]) for k, v in sorted(now.items())
                   if k in defaults and keep(k, v) and not _same_value(v, defaults[k])]
    lines = ['- 和代码默认不同的设置（拍摄时，%d 项）：%s' % (len(off_default), '；'.join(off_default) if off_default else '无')]
    if prev_dir:
        before = _shot_settings(prev_dir)
        changed = ['%s：%s → %s' % (k, before.get(k, '—'), now.get(k, '—')) for k in sorted(set(now) | set(before))
                   if keep(k, now.get(k, before.get(k))) and not _same_value(now.get(k), before.get(k))
                   and k in set(now) & set(before)]
        lines.append('- 和上一次不同的设置（%d 项，指标的变化可能来自它们）：%s' % (len(changed), '；'.join(changed) if changed else '无'))
    return lines


def run(bench):
    into = arg('--into')  # re-shoot some scenes into an existing run (theirs replaced), e.g. one that failed or was changed
    if into:
        run_dir = os.path.abspath(into)
        stamp = os.path.basename(run_dir)
    else:
        history = os.path.abspath(arg('--out') or os.path.join(main_checkout(), 'renders', 'look_bench'))
        stamp = time.strftime('%Y%m%d_%H%M%S')
        run_dir = os.path.join(history, stamp)
    os.makedirs(run_dir, exist_ok=True)
    build = os.path.abspath(arg('--build') or main_checkout())
    install = '--install' in sys.argv
    only_scenes = [s for s in (arg('--scenes') or '').split(',') if s]
    cards_only = [c for c in (arg('--cards') or '').split(',') if c]
    sides = [s for s in (arg('--sides') or 'ours,vanilla').split(',') if s]
    logf = open(os.path.join(run_dir, 'look_bench.log'), 'a', encoding='utf-8')

    def log(text):
        line = time.strftime('%H:%M:%S ') + text
        print(line, flush=True)
        logf.write(line + '\n')
        logf.flush()

    pins = _load_json(arg('--pin'), None) if arg('--pin') else {}
    if pins is None or not isinstance(pins, dict) or any('|' not in k for k in pins):
        raise SystemExit('--pin %s: a JSON object of "Section|Key": "value" expected' % arg('--pin'))
    pins = {k: str(v).lower() if isinstance(v, bool) else str(v) for k, v in pins.items()}
    info = dict(stamp=stamp, build=git_state(build), tools=git_state(ROOT), installed=install, fast='--full' not in sys.argv,
                note=arg('--note', ''), bench=os.path.relpath(BENCH, ROOT), sides=sides,
                upscale='Dlss Quality' if '--dlss' in sys.argv else 'native',  # 2026-11-12: explicit, never the bot's default
                set=run_settings(),  # 2026-11-13 (the look line): e.g. the rendering style, ours only
                pinned=pins)
    if into:  # the run's own info stays; the re-shoot is added to it
        first = _load_json(os.path.join(run_dir, 'run.json'), {})
        first.setdefault('reshot', []).append(dict(info, scenes=only_scenes, time=time.strftime('%Y-%m-%d %H:%M:%S')))
        info = first
    with open(os.path.join(run_dir, 'run.json'), 'w', encoding='utf-8') as f:
        json.dump(info, f, ensure_ascii=False, indent=1)
    scenes = [(k, v) for k, v in bench['scenes'].items() if not only_scenes or k in only_scenes]
    groups = []  # (kind, [(key, scene)]): the main-game scenes by map, in the file's order; the studio scenes together
    for key, sc in scenes:
        if sc['kind'] == 'main':
            g = next((g for g in groups if g[0] == 'main' and g[1][0][1]['mapmatch'] == sc['mapmatch']), None)
            if g:
                g[1].append((key, sc))
            else:
                groups.append(('main', [(key, sc)]))
        else:
            g = next((g for g in groups if g[0] == 'studio'), None)
            if g:
                g[1].append((key, sc))
            else:
                groups.append(('studio', [(key, sc)]))
    shots_path = os.path.join(run_dir, 'shots.json')
    shots = []
    if into:  # the shots of the scenes and sides shot again go
        keys = {k for k, _ in scenes}
        shots = [x for x in _load_json(shots_path, []) if not (x['scene'] in keys and x['side'] in sides and
                                                                 (not cards_only or x['card'] in cards_only))]
    log('look bench %s: %d scenes, sides %s, build %s @ %s%s' % (stamp, len(scenes), ','.join(sides), build,
                                                                   info['build']['commit'], ' (installed)' if install else ''))
    for side in sides:
        for gi, (kind, members) in enumerate(groups):
            folder = os.path.join(run_dir, '%s_%s%s' % (side, kind, '' if gi == 0 or kind == 'studio' else gi))
            n = 2
            base = folder
            while os.path.exists(folder):  # a re-shoot: a fresh session folder (an old ready.json would pass for a serving game)
                folder = '%s_%d' % (base, n)
                n += 1
            # every session installs (a no-op when the files match): another line may install its build between two runs, and
            # the vanilla side needs the same bot (run_jobs.ps1 sets only the bridge and the Graphics port aside)
            # 2026-11-12: native unless --dlss (the vanilla side has no bridge: always the game's own picture)
            session = Session(folder=folder, idle=600, install=install, vanilla=side == 'vanilla',
                              studio=kind == 'studio', fast='--full' not in sys.argv, checkout=build,
                              native=side == 'vanilla' or '--dlss' not in sys.argv)
            log('%s %s: starting the game (%s)' % (side, kind, folder))
            try:
                session.start()
                # 2026-11-13: --pin first, then --set (the look line: the style under test); both only on the
                # ours side (the vanilla side has no bridge to set), put back at the end even when a shot fails
                ours_pins = pins if side == 'ours' else {}
                settings = run_settings() if side == 'ours' else []
                with Bot(session=session, name='look_bench', caps=('config',) if ours_pins or settings else (),
                          dirty='clean' if ours_pins or settings else 'stop') as bot:  # 2026-11-13 (review): clean first, then the pins
                    try:
                        for k, v in ours_pins.items():
                            section, key = k.split('|', 1)
                            bot.set(section, key, v)
                            log('  pinned %s = %s' % (k, v))
                        for section, key, value in settings:
                            bot.set(section, key, value)
                            log('  set %s|%s = %s' % (section, key, value))
                        if kind == 'main':
                            shoot_main(bot, bench, members, cards_only, side, folder, run_dir, log, shots)
                        else:
                            shoot_studio(bot, members, side, folder, run_dir, log, shots)
                    finally:
                        if ours_pins or settings:
                            bot.restore()  # the test copy's config as it was for the next line's run
            except BotError as e:
                log('%s %s: FAILED: %s' % (side, kind, e))
            finally:
                session.close()
            with open(shots_path, 'w', encoding='utf-8') as f:
                json.dump(shots, f, ensure_ascii=False, indent=1)
    log('shots done: %d pictures, %d failed' % (sum(1 for s in shots if s.get('picture')), sum(1 for s in shots if s.get('error'))))
    report(run_dir, bench)
    return run_dir


# ---- targets ----------------------------------------------------------------------------------------------------------------------

def face_refs(bench):
    out = []
    for ck, card in bench['cards'].items():
        for vk, ref in (card.get('refs') or {}).items():
            if ref.get('face_box') and os.path.exists(ref['file']):
                out.append((ref['file'], ref['face_box']))
    return out


def targets(bench):
    refs = bench['references']
    q = refs.get('percentiles', [20, 80])
    out = dict(made=time.strftime('%Y-%m-%d %H:%M'), percentiles=q, sets={})
    whole_keys = [k for k in METRICS if not k.startswith(('face_', 'skin_')) and k != 'subject_bg']
    faces = [look.saved(look.measure(f, face_box=b)) for f, b in face_refs(bench)]
    fq = refs.get('face_percentiles', [0, 100])  # few author faces: their whole spread
    face_ranges = {k: look.percentiles([m.get(k) for m in faces], fq) for k in METRICS if k.startswith('face_')}
    for name in ('lowkey', 'daylight'):
        files = [f for pattern in refs[name] for f in sorted(glob.glob(pattern))]
        rows = []
        for f in files:
            m = look.saved(look.measure(f))
            if m['p50'] > 0.005 or m['p95'] > 0.05:  # a black frame (a video's fade) is not a reference
                rows.append(m)
        ranges = {k: look.percentiles([m.get(k) for m in rows], q) for k in whole_keys}
        # subject_bg has no target: the references have no mask, and their centre vs surround is another quantity in a face
        # close-up (the face fills the centre and most of the surround); it is compared with the last run and vanilla only
        ranges.update(face_ranges)
        medians = {k: float(np.median([m[k] for m in rows if m.get(k) is not None])) for k in whole_keys}
        out['sets'][name] = dict(pictures=len(rows), ranges=ranges, medians=medians)
        print('%s: %d pictures' % (name, len(rows)))
        for k in METRICS:
            r = ranges.get(k)
            print('  %-16s %s' % (k, '—' if not r else '%s .. %s' % (look.fmt(k, r[0]), look.fmt(k, r[1]))))
    out['faces'] = dict(pictures=len(faces), percentiles=fq, ranges=face_ranges)
    with open(TARGETS, 'w', encoding='utf-8') as f:
        json.dump(out, f, ensure_ascii=False, indent=1)
    print(TARGETS)


# ---- sheets -----------------------------------------------------------------------------------------------------------------------

def _font(size):
    for name in ('msyh.ttc', 'simhei.ttf', 'arial.ttf'):
        try:
            return ImageFont.truetype(name, size)
        except OSError:
            continue
    return ImageFont.load_default()


def _fit(im, cell):
    """im scaled to fit inside cell (w, h), centred on dark grey."""
    canvas = Image.new('RGB', cell, (24, 24, 24))
    if im is None:
        return canvas
    s = min(cell[0] / im.width, cell[1] / im.height)
    small = im.resize((max(1, round(im.width * s)), max(1, round(im.height * s))), Image.LANCZOS)
    canvas.paste(small, ((cell[0] - small.width) // 2, (cell[1] - small.height) // 2))
    return canvas


def _face_crop(im, polygons, box=None, aspect=16 / 9):
    """A face close-up out of a picture: around the cheek patches (bot pictures) or the face box (an author's)."""
    if im is None:
        return None
    W, H = im.size
    if polygons:
        pts = np.concatenate([np.array(p) for p in polygons])
        x0, y0 = pts.min(axis=0)
        x1, y1 = pts.max(axis=0)
        span = max(x1 - x0, 1.0)  # the two cheeks: about 9 cm
        cx, cy = (x0 + x1) / 2, (y0 + y1) / 2 - 0.35 * span
        w = 4.0 * span
    elif box:
        bx0, by0, bx1, by1 = box[0] * W, box[1] * H, box[2] * W, box[3] * H
        span = max(bx1 - bx0, 1.0)
        cx, cy = (bx0 + bx1) / 2, (by0 + by1) / 2 - 0.5 * span
        w = 5.0 * span
    else:
        return None
    h = w / aspect
    left, top = max(0, cx - w / 2), max(0, cy - h / 2)
    right, bottom = min(W, left + w), min(H, top + h)
    if right - left < 8 or bottom - top < 8:
        return None
    return im.crop((int(left), int(top), int(right), int(bottom)))


def make_sheet(out, title, cells, cell=(640, 360)):
    """Two rows: the pictures (ours | vanilla | author) and their faces, each labelled."""
    font, small = _font(18), _font(15)
    head = 30
    canvas = Image.new('RGB', (cell[0] * 3, head + 2 * (cell[1] + 22)), (12, 12, 12))
    draw = ImageDraw.Draw(canvas)
    draw.text((6, 5), title, fill=(255, 220, 0), font=font)
    for i, (label, pic, face) in enumerate(cells):
        for row, im in enumerate((pic, face)):
            y = head + row * (cell[1] + 22)
            canvas.paste(_fit(im, cell), (i * cell[0], y + 22))
            draw.text((i * cell[0] + 6, y + 3), label + ('' if row == 0 else ' · 脸'), fill=(230, 230, 230), font=small)
    canvas.save(out, quality=88)
    return out


def faces_sheet(out, rows, cell=(426, 240)):
    """Every shot's faces in one picture: a row per shot, ours | vanilla | author."""
    font = _font(15)
    head = 20
    canvas = Image.new('RGB', (cell[0] * 3, len(rows) * (cell[1] + head)), (12, 12, 12))
    draw = ImageDraw.Draw(canvas)
    for r, (title, crops) in enumerate(rows):
        y = r * (cell[1] + head)
        draw.text((6, y + 2), title + '    我们 | 原版 | 作者', fill=(255, 220, 0), font=font)
        for c, im in enumerate(crops):
            canvas.paste(_fit(im, cell), (c * cell[0], y + head))
    canvas.save(out, quality=88)
    return out


# ---- the report --------------------------------------------------------------------------------------------------------------------

def signed(k, x):
    f = METRICS[k]['fmt']
    return (f if '%+' in f else f.replace('%', '%+', 1)) % x


def run_settings():
    """--set "Section|Key|Value;...": [(section, key, value)] (2026-11-13)."""
    out = []
    for part in (arg('--set') or '').split(';'):
        bits = [b.strip() for b in part.split('|')]
        if len(bits) == 3 and all(bits):
            out.append(tuple(bits))
    return out


def _settings_of(run_dir):
    return [list(s) for s in ((_load_json(os.path.join(run_dir, 'run.json'), {}) or {}).get('set') or [])]


def previous_run(run_dir, against=None):
    if against:
        return os.path.abspath(against)
    history = os.path.dirname(os.path.abspath(run_dir))
    me = os.path.basename(os.path.abspath(run_dir))
    older = sorted(d for d in os.listdir(history) if d < me and os.path.exists(os.path.join(history, d, 'metrics.json'))
                   and not (_load_json(os.path.join(history, d, 'run.json'), {}) or {}).get('not_comparable'))
    # 2026-11-13: the latest run with the same --set (a photoreal run against the last photoreal one); none: the latest
    mine = _settings_of(run_dir)
    same = [d for d in older if _settings_of(os.path.join(history, d)) == mine]
    if same:
        return os.path.join(history, same[-1])
    return os.path.join(history, older[-1]) if older else None


def _load_json(path, default=None):
    try:
        with open(path, encoding='utf-8') as f:
            return json.load(f)
    except (OSError, ValueError):
        return default


def _versions(run_dir, shots):
    for s in shots:
        if s.get('side') == 'ours' and s.get('picture'):
            rec = _load_json(os.path.splitext(os.path.join(run_dir, s['picture']))[0] + '.json', {})
            if rec:
                return rec.get('bridge'), rec.get('bot')
    return None, None


def report(run_dir, bench=None):
    """Measures the run's pictures and the authors' (metrics.json), lays out the sheets (sheets/) and writes report.md."""
    bench = bench or load_bench()
    run_dir = os.path.abspath(run_dir)
    shots = _load_json(os.path.join(run_dir, 'shots.json'), [])
    info = _load_json(os.path.join(run_dir, 'run.json'), {})
    tg = _load_json(TARGETS, {}).get('sets', {})
    sheets = os.path.join(run_dir, 'sheets')
    os.makedirs(sheets, exist_ok=True)
    metrics = {'shots': {}, 'refs': {}}
    measured = {}  # (id, side) -> measure() with the mask, for the overlays
    for s in shots:
        if not s.get('picture'):
            continue
        path = os.path.join(run_dir, s['picture'])
        if not os.path.exists(path):
            continue
        use_bones = bench['scenes'].get(s['scene'], {}).get('character', True)
        # skin: false on the card (an outfit that covers it) or the scene (a studio scene's own clothes): no body skin
        body_skin = bench['cards'].get(s['card'], {}).get('skin', True) and bench['scenes'].get(s['scene'], {}).get('skin', True)
        m = look.measure(path, locate=s.get('locate') if use_bones else None, body_skin=body_skin)
        measured[(s['id'], s['side'])] = (path, m)
        metrics['shots'].setdefault(s['id'], {})[s['side']] = look.saved(m)
    ref_measured = {}
    for ck, card in bench['cards'].items():
        for vk, ref in (card.get('refs') or {}).items():
            if os.path.exists(ref['file']):
                m = look.measure(ref['file'], face_box=ref.get('face_box'))
                ref_measured[(ck, vk)] = (ref['file'], m)
                metrics['refs'].setdefault(ck, {})[vk] = dict(look.saved(m), file=ref['file'])
    with open(os.path.join(run_dir, 'metrics.json'), 'w', encoding='utf-8') as f:
        json.dump(metrics, f, ensure_ascii=False, indent=1)

    prev_dir = previous_run(run_dir, arg('--against'))
    prev = (_load_json(os.path.join(prev_dir, 'metrics.json'), {}) or {}).get('shots', {}) if prev_dir else {}
    prev_exposure = {s['id']: s['exposure'] for s in (_load_json(os.path.join(prev_dir, 'shots.json'), []) if prev_dir else [])
                     if s.get('side') == 'ours' and s.get('exposure') is not None}
    ids = []
    for s in shots:
        if s['id'] not in ids:
            ids.append(s['id'])
    scene_order = list(bench['scenes'])

    def order(i):  # the bench's order (scene, card, view), whatever order they were shot in (a re-shoot comes last)
        sc_key, ck, vk = i.split('.')
        sc = bench['scenes'].get(sc_key, {})
        cards_in, views_in = sc.get('cards') or [], sc.get('views') or []
        return (scene_order.index(sc_key) if sc_key in scene_order else 99, cards_in.index(ck) if ck in cards_in else 99,
                views_in.index(vk) if vk in views_in else 99, i)
    ids.sort(key=order)
    errors = [s for s in shots if s.get('error')]

    def scene_of(i):
        return i.split('.')[0]

    def target(i, k):
        sc = bench['scenes'].get(scene_of(i), {})
        return (tg.get(sc.get('targets', ''), {}).get('ranges') or {}).get(k)

    # sheets and overlays
    faces = []  # (title, [face crops: ours, vanilla, author]) for the faces overview
    for i in ids:
        sc_key, ck, vk = i.split('.')
        sc = bench['scenes'].get(sc_key, {})
        cells = []
        for side in SIDES:
            pm = measured.get((i, side))
            im = Image.open(pm[0]).convert('RGB') if pm else None
            cells.append((SIDE_NAMES[side], im, _face_crop(im, pm[1]['polygons']['face']) if pm else None))
        rm = ref_measured.get((ck, vk))
        rim = Image.open(rm[0]).convert('RGB') if rm else None
        box = bench['cards'].get(ck, {}).get('refs', {}).get(vk, {}).get('face_box') if ck in bench['cards'] else None
        cells.append(('作者原图' + (' ' + os.path.basename(rm[0]) if rm else '（没有）'), rim, _face_crop(rim, None, box) if rim else None))
        card_name = bench['cards'][ck]['name'] if ck in bench['cards'] else '场景自带角色'
        view_name = bench['views'][vk]['name'] if vk in bench['views'] else '场景相机'
        make_sheet(os.path.join(sheets, i + '.jpg'), '%s · %s · %s' % (sc.get('name', sc_key), card_name, view_name), cells)
        if any(c[2] is not None for c in cells[:2]):
            faces.append(('%s · %s · %s' % (sc_key, card_name, view_name), [c[2] for c in cells]))
        for side in SIDES:
            pm = measured.get((i, side))
            if pm:
                look.overlay(pm[0], pm[1]).save(os.path.join(sheets, '%s_%s_where.jpg' % (i, side)), quality=85)

    if faces:
        faces_sheet(os.path.join(sheets, '_faces.jpg'), faces)

    # the tables
    def cell(k, v, rng):
        if v is None:
            return '—'
        d = look.distance(v, rng)
        mark = ''
        if d:
            mark = ' ↓' if v < rng[0] else ' ↑'
        return look.fmt(k, v) + mark

    worse, outside, changed = [], {}, []
    for i in ids:
        ours = metrics['shots'].get(i, {}).get('ours')
        if not ours:
            continue
        p = prev.get(i, {}).get('ours')
        for k in METRICS:
            rng = target(i, k)
            v = ours.get(k)
            d = look.distance(v, rng)
            if d:
                outside.setdefault(k, []).append((i, v, rng))
            if p:
                vd = look.verdict(k, v, p.get(k), rng)
                if vd == 'worse':
                    worse.append((i, k, p.get(k), v, rng))
                elif vd == 'changed':
                    changed.append((i, k, p.get(k), v))

    def label(i):
        sc_key, ck, vk = i.split('.')
        card = bench['cards'][ck]['name'] if ck in bench['cards'] else '场景角色'
        view = bench['views'][vk]['name'] if vk in bench['views'] else '场景相机'
        return '%s · %s · %s' % (sc_key, card, view)

    def rng_text(k, rng):
        return '—' if not rng else '%s .. %s' % (look.fmt(k, rng[0]), look.fmt(k, rng[1]))

    bridge, botv = _versions(run_dir, shots)
    lines = ['# 观感基准 %s' % os.path.basename(run_dir), '']
    b = info.get('build', {})
    lines += ['- 构建：桥 %s，bot %s；装的是 `%s` 的 %s @ %s%s%s' % (
        bridge or '?', botv or '?', b.get('checkout', '?'), b.get('branch', '?'), b.get('commit', '?'),
        '（另有 %d 个未提交的改动）' % b['changed'] if b.get('changed') else '', '，跑前装过' if info.get('installed') else '，没装（测试副本上原有的）'),
              '- 画面：%s；每个机位都拍了原版（不加载桥）对照' % ('快速模式 1920×1080、无 MSAA' if info.get('fast', True) else '4K、MSAA'),
              '- 超分：%s（2026-11-12 起显式记录；之前的运行都是原生）' % ('DLSS 质量档（--dlss）' if info.get('upscale', 'native') != 'native' else '原生，不开超分'),
              '- 上一次：%s' % (os.path.basename(prev_dir) if prev_dir else '没有（这是第一次）'),
              '- 镜头：%d 个，图 %d 张，失败 %d 个' % (len(ids), sum(1 for s in shots if s.get('picture')), len(errors))]
    if info.get('note'):
        lines.append('- 说明：' + info['note'])
    if info.get('pinned'):  # 2026-11-13: --pin
        lines.append('- 钉住的设置（本次运行内，结束时放回）：' + '；'.join('%s = %s' % kv for kv in sorted(info['pinned'].items())))
    if info.get('set') or (prev_dir and _settings_of(prev_dir)):
        lines.append('- 设置（--set，只对我们）：%s' % ('; '.join('|'.join(s) for s in info.get('set') or []) or '无（测试副本的配置原样）'))
        if prev_dir and _settings_of(prev_dir) != [list(s) for s in info.get('set') or []]:
            lines.append('- **注意：上一次的设置是 %s，和这次不同（没有同设置的上一次）**' %
                         ('; '.join('|'.join(s) for s in _settings_of(prev_dir)) or '无'))
    if info.get('not_comparable'):  # 2026-11-13: a run marked not comparable (the test copy's config had drifted)
        lines.append('- **不可比：%s**' % info['not_comparable'])
    lines += _settings_lines(run_dir, shots, prev_dir)
    prev_upscale = (_load_json(os.path.join(prev_dir, 'run.json'), {}) or {}).get('upscale', 'native') if prev_dir else None
    if prev_dir and prev_upscale != info.get('upscale', 'native'):
        lines.append('- **注意：上一次是 %s，这一次是 %s，两者的差别里混着超分本身的影响**' % (prev_upscale, info.get('upscale', 'native')))
    lines += ['- 目标区间：`tools/rtbot/look_bench_targets.json`（参考图逐张指标的 %s %% 分位，见 docs/bot/观感基准集.md）；↓ / ↑ = 低于 / 高于目标' %
              '–'.join(str(x) for x in _load_json(TARGETS, {}).get('percentiles', [20, 80])), '']
    if faces:
        lines += ['脸部一览（看塑料感、廉价感、有没有肉感）：[sheets/_faces.jpg](sheets/_faces.jpg)', '']
    if errors:
        lines += ['## 没拍成的', ''] + ['- `%s` %s：%s' % (s['id'], SIDE_NAMES.get(s['side'], s['side']), s['error']) for s in errors] + ['']
    lines += ['## 比上一次变差的项', '']
    if not prev_dir:
        lines += ['（没有上一次）', '']
    elif not worse:
        lines += ['没有：每项离目标区间都没有比上一次更远（超出噪声 tol）。', '']
    else:
        lines += ['| 镜头 | 指标 | 上一次 | 这次 | 目标 |', '|---|---|---|---|---|']
        for i, k, pv, v, rng in worse:
            lines.append('| %s | %s | %s | %s | %s |' % (label(i), METRICS[k]['name'], look.fmt(k, pv), look.fmt(k, v), rng_text(k, rng)))
        lines.append('')
    if changed:
        lines += ['没有目标区间、但比上一次变了的：' + '；'.join('%s %s %s→%s' % (label(i), METRICS[k]['name'], look.fmt(k, pv), look.fmt(k, v))
                                               for i, k, pv, v in changed[:40]), '']
    lines += ['## 不在目标区间里的项（这次，我们）', '', '| 指标 | 偏低 | 偏高 | 共 | 目标（按场景组） |', '|---|---|---|---|---|']
    for k in METRICS:
        items = outside.get(k, [])
        n = sum(1 for i in ids if metrics['shots'].get(i, {}).get('ours', {}).get(k) is not None)
        if not n:
            continue
        low = sum(1 for _, v, r in items if v < r[0])
        sets = sorted({bench['scenes'][scene_of(i)].get('targets') for i in ids if scene_of(i) in bench['scenes']})
        tt = '；'.join('%s %s' % (sname, rng_text(k, (tg.get(sname, {}).get('ranges') or {}).get(k))) for sname in sets)
        lines.append('| %s | %d | %d | %d | %s |' % (METRICS[k]['name'], low, len(items) - low, n, tt))
    lines.append('')

    # per scene medians
    lines += ['## 各场景中位数（我们 / 原版 / 作者原图）', '']
    for sc_key, sc in bench['scenes'].items():
        sids = [i for i in ids if scene_of(i) == sc_key]
        if not sids:
            continue
        rngs = (tg.get(sc.get('targets', ''), {}).get('ranges') or {})
        lines += ['### %s（目标组 %s）' % (sc.get('name', sc_key), sc.get('targets', '—')), '',
                  '| 指标 | 我们 | 原版 | 作者 | 目标 |', '|---|---|---|---|---|']
        for k in METRICS:
            col = []
            for side in SIDES:
                vals = [metrics['shots'][i][side].get(k) for i in sids if side in metrics['shots'].get(i, {})]
                vals = [v for v in vals if v is not None]
                col.append(float(np.median(vals)) if vals else None)
            rv = [metrics['refs'].get(i.split('.')[1], {}).get(i.split('.')[2], {}).get(k) for i in sids]
            rv = [v for v in rv if v is not None]
            col.append(float(np.median(rv)) if rv else None)
            if all(v is None for v in col):
                continue
            lines.append('| %s | %s | %s | %s | %s |' % (METRICS[k]['name'], cell(k, col[0], rngs.get(k)), look.fmt(k, col[1]),
                                                       look.fmt(k, col[2]), rng_text(k, rngs.get(k))))
        lines.append('')

    # every shot
    # 2026-11-13 (the metering stays on the whole picture, as a real camera's - so the wide shot is the honest
    # measure of what a player sees; the face can only be helped physically, by the near key light and the first bounce)
    views = [v for v in bench['views']]
    face_tables = []
    for sc_key, sc in bench['scenes'].items():   # per scene: day and night are not one median
        rows = []
        for ck in bench['cards']:
            row = []
            for vk in views:
                i = '%s.%s.%s' % (sc_key, ck, vk)
                now = metrics['shots'].get(i, {}).get('ours', {}).get('face_L')
                before = prev.get(i, {}).get('ours', {}).get('face_L')
                row.append((now, before))
            if any(v[0] is not None for v in row):
                rows.append((bench['cards'][ck].get('name', ck), row))
        if rows:
            face_tables.append((sc.get('name', sc_key), rows))
    if face_tables:
        lines += ['## 脸的亮度按取景（L*，我们；越往右角色在画面里越小）', '',
                  '2026-11-13：测光保持按整幅画面（真实相机就是这样），不给脸加权。所以**全身带环境这一列才是玩家实际看到的**；'
                  '脸只能靠物理手段提亮：近处主光，和第一次反弹的能量。', '']
        for sc_name, rows in face_tables:
            lines += ['**%s**' % sc_name, '',
                      '| 卡 | ' + ' | '.join(bench['views'][v].get('name', v) for v in views) + ' |',
                      '|' + '---|' * (len(views) + 1)]
            for name, row in rows:
                cells = []
                for now, before in row:
                    if now is None:
                        cells.append('—')
                    elif before is None:
                        cells.append('%.1f' % now)
                    else:
                        cells.append('%.1f（%+.1f）' % (now, now - before))
                lines.append('| %s | %s |' % (name, ' | '.join(cells)))
            lines.append('')
    lines += ['## 逐个镜头', '', '每张并排图：上排 我们 | 原版 | 作者原图，下排三者的脸部局部（按骨骼 / 标注框裁）。“量在哪”= 指标量的位置：'
              '青色轮廓是主体遮罩，黄框脸颊，绿框身体皮肤。', '']
    for i in ids:
        lines += ['### %s' % label(i), '', '![%s](sheets/%s.jpg)' % (i, i), '']
        wh = ['[%s](sheets/%s_%s_where.jpg)' % (SIDE_NAMES[s], i, s) for s in SIDES if (i, s) in measured]
        if wh:
            lines += ['量在哪：' + ' · '.join(wh), '']
        e_now = next((s.get('exposure') for s in shots if s['id'] == i and s['side'] == 'ours' and s.get('exposure') is not None), None)
        e_prev = prev_exposure.get(i)
        if e_now is not None:  # 2026-11-13: the camera's exposure at the shot (a metric's drift may be the meter's)
            lines += ['相机曝光（我们）：%.4g%s' % (e_now, '，上一次 %.4g（%+.2f 档）' % (e_prev, math.log2(e_now / e_prev))
                                                  if e_prev and e_now > 0 else ''), '']
        ours = metrics['shots'].get(i, {}).get('ours', {})
        van = metrics['shots'].get(i, {}).get('vanilla', {})
        sc_key, ck, vk = i.split('.')
        ref = metrics['refs'].get(ck, {}).get(vk, {})
        p = prev.get(i, {}).get('ours', {})
        lines += ['| 指标 | 我们 | 原版 | 作者 | 目标 | 上一次 | 比上一次 |', '|---|---|---|---|---|---|---|']
        for k in METRICS:
            rng = target(i, k)
            v = ours.get(k)
            if v is None and van.get(k) is None and ref.get(k) is None:
                continue
            vd = look.verdict(k, v, p.get(k), rng) if p else ''
            vd = {'worse': '**变差**', 'better': '变好', 'changed': '变了', '': ''}[vd]
            delta = '' if (v is None or p.get(k) is None) else signed(k, v - p[k])
            lines.append('| %s | %s | %s | %s | %s | %s | %s %s |' % (
                METRICS[k]['name'], cell(k, v, rng), look.fmt(k, van.get(k)), look.fmt(k, ref.get(k)), rng_text(k, rng),
                look.fmt(k, p.get(k)), delta, vd))
        lines.append('')
    lines += ['## 指标定义', ''] + ['- **%s**（`%s`%s，噪声 tol %s）：%s' % (
        v['name'], k, '，' + v['unit'] if v['unit'] else '', v['tol'], v['desc']) for k, v in METRICS.items()] + ['']
    out = os.path.join(run_dir, 'report.md')
    with open(out, 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines))
    print(out)
    return out


def main():
    bench = load_bench(arg('--bench', BENCH))
    command = sys.argv[1] if len(sys.argv) > 1 and not sys.argv[1].startswith('--') else 'run'
    if command == 'targets':
        targets(bench)
    elif command == 'report':
        report(sys.argv[2], bench)
    else:
        print(run(bench))


if __name__ == '__main__':
    main()
