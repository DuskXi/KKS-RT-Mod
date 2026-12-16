"""Parity checks for the standalone renderer (docs/standalone/系统设计.md 8.2, pass marks in 设计.md section 6).

    python parity.py l1 <dumpA> <dumpB> [--allow parity_allow.json] [--out report.json]
        two KKSR Probe dumps (folders of <section>.json): every difference, grouped by part (camera, light, renderer, material,
        texture, character, setting ...). L0 is the same check over the engine / plugins / configs sections only (--l0).
    python parity.py l2 <a.png> <b.png> [--floor floor.json] [--skin-box x0,y0,x1,y1] [--out report.json]
        pixel difference (mean, p99, max on 8-bit levels), skin CIEDE2000 (the picture records' camera + locate when present,
        else --skin-box), the display exposure apart in stops (from the picture records). With --floor: pass / fail.
    python parity.py floor <a.png> <b.png> --out floor.json
        the game-vs-game noise floor from two shots of the same job.
    python parity.py l3 <beforeA> <afterA> <beforeB> <afterB> --floor floor.json
        a setting's change in the renderer (A) against the same change in the game (B): their per-pixel changes compared.
    python parity.py selftest
        the instrument checked: a changed setting, a changed texture, a moved light, a brighter picture are each caught,
        and identical inputs pass.

Exit code 0 = parity (or selftest passed), 1 = differences, 2 = usage / input error.
"""
import argparse
import json
import math
import os
import re
import sys
import tempfile

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(HERE)), 'rtbot'))

FLOAT_ABS = 1e-4
FLOAT_REL = 1e-4

# pass marks (设计.md section 6). Floors this small mean a deterministic converged still: the absolute minimums keep a
# zero floor from demanding bit-identical pictures through 8-bit quantisation.
MEAN_FACTOR, P99_FACTOR = 1.5, 1.5
MEAN_MIN, P99_MIN = 0.3, 2.0
SKIN_DE_MAX = 0.5  # CIEDE2000 between the skin region's mean colours
EXPOSURE_STOPS_MAX = 0.02

# never compared: when and where the dump was taken
BUILTIN_IGNORE = [
    (r'^header\.', 'when and by whom the dump was taken'),
    (r'^engine\.commandLine', 'the process arguments (session folders differ by design)'),
    (r'^plugins\.(plugins|assemblies)\[[^\]]*\]\.(loaded|enabled)$', 'checked through configs and scripts'),
]


# ------------------------------------------------------------------------------------------------- dumps

def load_dump(folder):
    out = {}
    for name in sorted(os.listdir(folder)):
        if not name.endswith('.json') or name.startswith('done_'):
            continue
        with open(os.path.join(folder, name), encoding='utf-8') as f:
            data = json.load(f)
        section = os.path.splitext(name)[0]
        out['header'] = data.get('header', {})
        out[section] = data.get(section)
    return out


def _character_names(dump):
    """character root path -> 'chara:<card or name>[#n]': the same character under a different chaF_00n in the two programs."""
    names, seen = {}, {}
    for c in dump.get('characters') or []:
        if not isinstance(c, dict) or 'path' not in c:
            continue
        label = c.get('card') or c.get('name') or 'unnamed'
        n = seen.get(label, 0)
        seen[label] = n + 1
        names[c['path']] = 'chara:%s%s' % (label, '#%d' % n if n else '')
    return names


def _canon_path(path, names):
    if not isinstance(path, str):
        return path
    best = None
    for root in names:
        if path == root or path.startswith(root + '/'):
            if best is None or len(root) > len(best):
                best = root
    if best is None:
        return path
    return names[best] + path[len(best):]


TEMP_RT = re.compile(r'^TempBuffer \d+ ')


def _transient_rt(tid):
    """Unity's temporary buffers (named 'TempBuffer <n> WxH', the number differs every run) and unnamed screen-shaped render
    targets (16:9: frame scratch of the camera's chain) hold one frame's work, not scene content"""
    if not isinstance(tid, str) or '#RT-' not in tid:
        return False
    if TEMP_RT.match(tid):
        return True
    m = re.search(r'#(\d+)x(\d+)#RT-', tid)
    return bool(m and int(m.group(2)) and abs(int(m.group(1)) / int(m.group(2)) - 16 / 9) < 0.01)


def _canon_tex(tid):
    if isinstance(tid, str) and TEMP_RT.match(tid):
        return TEMP_RT.sub('TempBuffer ', tid)
    return tid


def _canon_values(value):
    """texture references inside materials and globals: a temporary buffer's run-specific number dropped"""
    if isinstance(value, dict):
        return {k: _canon_values(v) for k, v in value.items()}
    if isinstance(value, list):
        return [_canon_values(v) for v in value]
    return _canon_tex(value)


def flatten(dump):
    """{key path: scalar}. Lists of parts are keyed by their path / id / guid / name, renderers carry their materials inline,
    character roots are renamed by card so chaF_001 / chaF_002 numbering does not count."""
    names = _character_names(dump)
    flat = {}

    def put(prefix, value):
        if isinstance(value, dict):
            if not value:
                flat[prefix] = '{}'
            for k, v in value.items():
                put('%s.%s' % (prefix, k) if prefix else k, v)
        elif isinstance(value, list):
            keyed = _keyed(value)
            if keyed is not None:
                for k, v in keyed:
                    put('%s[%s]' % (prefix, k), v)
            else:
                flat[prefix + '#len'] = len(value)
                for i, v in enumerate(value):
                    put('%s[%d]' % (prefix, i), v)
        else:
            flat[prefix] = value

    def _keyed(items):
        if not items or not all(isinstance(x, dict) for x in items):
            return None
        for key in ('path', 'id', 'guid', 'name'):
            if all(key in x for x in items):
                keys = [_canon_path(x[key], names) for x in items]
                if len(set(keys)) != len(keys):
                    # repeated names (assemblies loaded twice, dynamic ones): name#n in order of appearance
                    seen, numbered = {}, []
                    for k in keys:
                        n = seen.get(k, 0)
                        seen[k] = n + 1
                        numbered.append(k if n == 0 else '%s#%d' % (k, n))
                    keys = numbered
                return [(k, {kk: vv for kk, vv in x.items() if kk != key}) for k, x in zip(keys, items)]
        return None

    for section, value in dump.items():
        if section == 'textures' and isinstance(value, list):
            keep = []
            for t in value:
                if not isinstance(t, dict):
                    continue
                if _transient_rt(t.get('id')):
                    continue  # frame scratch: its contents are one frame's, its numbered name the run's
                keep.append(t)
            put('textures', keep)
            continue
        value = _canon_values(value)
        if section == 'renderers' and isinstance(value, dict):
            mats = {m.get('index'): {k: v for k, v in m.items() if k != 'index'} for m in value.get('materials', [])}
            rs = []
            for r in value.get('renderers', []):
                r = dict(r)
                r['materials'] = [mats.get(i) if isinstance(i, int) else None for i in r.get('materials', [])]
                if r.get('character'):
                    r['character'] = _canon_path(r['character'], names)
                rs.append(r)
            put('renderers', rs)
        elif section == 'cameras' and isinstance(value, list):
            put('cameras', value)
        else:
            put(section, value)
    return flat


BONE_ABS = 5e-4  # a bone's local position (m) or rotation component: the eyes' and neck's look moves faces by tenths of a mm


def _same(a, b, key=''):
    if isinstance(a, bool) or isinstance(b, bool):
        return a == b
    if isinstance(a, (int, float)) and isinstance(b, (int, float)):
        if a == b:
            return True
        tol = BONE_ABS if '.bones.' in key else FLOAT_ABS
        return abs(a - b) <= tol + FLOAT_REL * max(abs(a), abs(b))
    return a == b


def load_allow(path):
    rules = [(re.compile(p), why, 'builtin') for p, why in BUILTIN_IGNORE]
    if path and os.path.exists(path):
        with open(path, encoding='utf-8') as f:
            for r in json.load(f):
                if not r.get('reason'):
                    raise ValueError('allow rule without a reason: %r' % r)
                rules.append((re.compile(r['pattern']), r['reason'], r.get('date', '')))
    return rules


def _part(key):
    """the part a difference belongs to: 'renderers[scene:/a/b]', 'configs.kks.rtbridge', 'engine.quality' ..."""
    if key.startswith('configs.') and '|' in key:
        return key[:key.rfind('.', 0, key.find('|'))]
    m = re.match(r'^([a-z]+)(\[[^\]]*\])?', key)
    if not m:
        return key
    if m.group(2):
        return m.group(1) + m.group(2)
    rest = key[len(m.group(1)):].lstrip('.')
    first = re.split(r'[.\[]', rest, 1)[0]
    return m.group(1) + ('.' + first if first else '')


def compare_dumps(a, b, rules, sections=None):
    fa, fb = flatten(a), flatten(b)
    if sections:
        keep = lambda k: k.split('.', 1)[0].split('[', 1)[0] in sections
        fa = {k: v for k, v in fa.items() if keep(k)}
        fb = {k: v for k, v in fb.items() if keep(k)}
    diffs, allowed = [], []
    for key in sorted(set(fa) | set(fb)):
        va, vb = fa.get(key, '<missing>'), fb.get(key, '<missing>')
        if _same(va, vb, key):
            continue
        rule = next(((why, date) for rx, why, date in rules if rx.search(key)), None)
        item = dict(key=key, part=_part(key), a=va, b=vb)
        if rule:
            item['reason'], item['date'] = rule
            allowed.append(item)
        else:
            diffs.append(item)
    parts = {}
    for d in diffs:
        parts.setdefault(d['part'], []).append(d)
    return dict(differences=len(diffs), allowed=len(allowed), parts={p: len(v) for p, v in sorted(parts.items())},
                items=diffs, allowed_items=allowed, keys_a=len(fa), keys_b=len(fb))


# ------------------------------------------------------------------------------------------------- pictures

def load_rgb(path):
    from PIL import Image
    with Image.open(path) as im:
        return np.asarray(im.convert('RGB'), dtype=np.float32)


def _record(path):
    try:
        with open(os.path.splitext(path)[0] + '.json', encoding='utf-8') as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def _locate(path):
    for suffix in ('_locate.json', '.locate.json'):
        p = os.path.splitext(path)[0] + suffix
        if os.path.exists(p):
            with open(p, encoding='utf-8') as f:
                return json.load(f)
    return None


def srgb_to_lab(rgb8):
    c = rgb8 / 255.0
    lin = np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)
    m = np.array([[0.4124564, 0.3575761, 0.1804375], [0.2126729, 0.7151522, 0.0721750], [0.0193339, 0.1191920, 0.9503041]])
    xyz = lin @ m.T / np.array([0.95047, 1.0, 1.08883])
    f = np.where(xyz > (6 / 29) ** 3, np.cbrt(xyz), xyz / (3 * (6 / 29) ** 2) + 4 / 29)
    return np.stack([116 * f[..., 1] - 16, 500 * (f[..., 0] - f[..., 1]), 200 * (f[..., 1] - f[..., 2])], -1)


def ciede2000(lab1, lab2):
    """CIEDE2000 per pixel (Sharma, Wu, Dalal 2005), arrays of shape (..., 3)."""
    L1, a1, b1 = lab1[..., 0], lab1[..., 1], lab1[..., 2]
    L2, a2, b2 = lab2[..., 0], lab2[..., 1], lab2[..., 2]
    C1, C2 = np.hypot(a1, b1), np.hypot(a2, b2)
    Cm = (C1 + C2) / 2
    G = 0.5 * (1 - np.sqrt(Cm ** 7 / (Cm ** 7 + 25.0 ** 7)))
    a1p, a2p = (1 + G) * a1, (1 + G) * a2
    C1p, C2p = np.hypot(a1p, b1), np.hypot(a2p, b2)
    h1p = np.degrees(np.arctan2(b1, a1p)) % 360
    h2p = np.degrees(np.arctan2(b2, a2p)) % 360
    dLp = L2 - L1
    dCp = C2p - C1p
    dh = h2p - h1p
    dh = np.where(dh > 180, dh - 360, np.where(dh < -180, dh + 360, dh))
    dh = np.where(C1p * C2p == 0, 0, dh)
    dHp = 2 * np.sqrt(C1p * C2p) * np.sin(np.radians(dh / 2))
    Lpm = (L1 + L2) / 2
    Cpm = (C1p + C2p) / 2
    hsum = h1p + h2p
    hpm = np.where(C1p * C2p == 0, hsum, np.where(np.abs(h1p - h2p) <= 180, hsum / 2, np.where(hsum < 360, (hsum + 360) / 2, (hsum - 360) / 2)))
    T = (1 - 0.17 * np.cos(np.radians(hpm - 30)) + 0.24 * np.cos(np.radians(2 * hpm)) + 0.32 * np.cos(np.radians(3 * hpm + 6))
         - 0.20 * np.cos(np.radians(4 * hpm - 63)))
    dtheta = 30 * np.exp(-((hpm - 275) / 25) ** 2)
    Rc = 2 * np.sqrt(Cpm ** 7 / (Cpm ** 7 + 25.0 ** 7))
    Sl = 1 + 0.015 * (Lpm - 50) ** 2 / np.sqrt(20 + (Lpm - 50) ** 2)
    Sc = 1 + 0.045 * Cpm
    Sh = 1 + 0.015 * Cpm * T
    Rt = -np.sin(np.radians(2 * dtheta)) * Rc
    return np.sqrt((dLp / Sl) ** 2 + (dCp / Sc) ** 2 + (dHp / Sh) ** 2 + Rt * (dCp / Sc) * (dHp / Sh))


def _poly_mask(polys, shape):
    from PIL import Image, ImageDraw
    img = Image.new('L', (shape[1], shape[0]), 0)
    draw = ImageDraw.Draw(img)
    for p in polys:
        draw.polygon([tuple(map(float, xy)) for xy in p], fill=255)
    return np.asarray(img) > 0


def skin_mask(path, shape, skin_box=None):
    """where to measure skin: the record's camera + the saved locate (kksbot.look's patches), else a box; None when neither."""
    if skin_box:
        x0, y0, x1, y1 = skin_box
        m = np.zeros(shape[:2], bool)
        m[int(y0 * shape[0]):int(y1 * shape[0]), int(x0 * shape[1]):int(x1 * shape[1])] = True
        return m, 'box'
    record, locate = _record(path), _locate(path)
    if record and locate:
        try:
            from kksbot import look
            camera = look.camera_of(record)
            camera['size'] = (shape[1], shape[0])
            polys = look.face_patches(camera, locate) + look.skin_patches(camera, locate)
            if polys:
                return _poly_mask(polys, shape), 'locate'
        except Exception as e:  # noqa: BLE001 - say why and fall through
            print('skin mask from the record failed: %s' % e, file=sys.stderr)
    return None, None


_warned = set()


def _conditions(*pictures):
    """2026-12-12: pictures not taken under the same conditions, said loudly (kksbot.fingerprint), once a pair; on stderr:
    the command line's output is JSON"""
    if pictures in _warned:
        return
    _warned.add(pictures)
    try:
        sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(HERE)), 'rtbot'))
        from kksbot import fingerprint
        fingerprint.warn(list(pictures), out=sys.stderr)
    except Exception as e:  # noqa: BLE001 - a warning must not stop the comparison
        print('conditions not compared: %s' % e, file=sys.stderr)
    finally:
        sys.path.pop(0)


def picture_diff(a_path, b_path, skin_box=None):
    _conditions(a_path, b_path)
    a, b = load_rgb(a_path), load_rgb(b_path)
    if a.shape != b.shape:
        raise ValueError('sizes differ: %s %s' % (a.shape, b.shape))
    d = np.abs(a - b).max(-1)
    out = dict(a=a_path, b=b_path, size=[a.shape[1], a.shape[0]], mean=float(d.mean()), p99=float(np.percentile(d, 99)),
               max=float(d.max()), changed_share=float((d > 2).mean()))
    mask, source = skin_mask(a_path, a.shape, skin_box)
    if mask is not None and mask.any():
        # the skin's colour: CIEDE2000 between the region's mean L*a*b* (a shift of the colour; per-pixel noise averages out),
        # and per pixel for information (noise counts there)
        lab_a, lab_b = srgb_to_lab(a[mask]), srgb_to_lab(b[mask])
        la, lb = lab_a.mean(0), lab_b.mean(0)
        de_px = ciede2000(lab_a, lab_b)
        out.update(skin_de=float(ciede2000(la[None], lb[None])[0]), skin_de_pixel_mean=float(de_px.mean()),
                   skin_de_pixel_p95=float(np.percentile(de_px, 95)), skin_pixels=int(mask.sum()), skin_source=source,
                   skin_lab_a=[float(x) for x in la], skin_lab_b=[float(x) for x in lb])
    ea, eb = _record(a_path).get('exposure'), _record(b_path).get('exposure')
    if ea and eb:
        out['exposure_stops'] = float(math.log2(eb / ea))
    return out


def judge(diff, floor):
    """pass / fail of a picture difference against the game-vs-game floor (设计.md section 6)."""
    checks = []
    mean_mark = max(MEAN_FACTOR * floor['mean'], MEAN_MIN)
    p99_mark = max(P99_FACTOR * floor['p99'], P99_MIN)
    checks.append(('mean', diff['mean'], mean_mark, diff['mean'] <= mean_mark))
    checks.append(('p99', diff['p99'], p99_mark, diff['p99'] <= p99_mark))
    # the skin's colour and the exposure: the absolute marks, or 1.5 x what the game differs from itself when that is more
    # (2026-11-17: two runs of the game with the eye adapting differed by 0.55 dE and 0.025 stops, over both absolute marks)
    skin_mark = max(SKIN_DE_MAX, MEAN_FACTOR * floor['skin_de']) if floor.get('skin_de') is not None else SKIN_DE_MAX
    if 'skin_de' in diff:
        checks.append(('skin_de', diff['skin_de'], skin_mark, diff['skin_de'] <= skin_mark))
    else:
        checks.append(('skin_de', None, skin_mark, False))
    if 'exposure_stops' in diff:
        exp_mark = max(EXPOSURE_STOPS_MAX, MEAN_FACTOR * abs(floor.get('exposure_stops') or 0.0))
        checks.append(('exposure_stops', diff['exposure_stops'], exp_mark, abs(diff['exposure_stops']) <= exp_mark))
    return dict(passed=all(c[3] for c in checks), checks=[dict(name=n, value=v, mark=m, ok=ok) for n, v, m, ok in checks])


def change_transfer(before_a, after_a, before_b, after_b, floor):
    """L3: the renderer's change (after_a - before_a) against the game's (after_b - before_b), per pixel."""
    _conditions(before_a, before_b)
    _conditions(after_a, after_b)
    ca = load_rgb(after_a) - load_rgb(before_a)
    cb = load_rgb(after_b) - load_rgb(before_b)
    d = np.abs(ca - cb).max(-1)
    size_a = float(np.abs(ca).max(-1).mean())
    size_b = float(np.abs(cb).max(-1).mean())
    out = dict(change_mean_a=size_a, change_mean_b=size_b, apart_mean=float(d.mean()), apart_p99=float(np.percentile(d, 99)))
    mean_mark = max(MEAN_FACTOR * floor['mean'], MEAN_MIN)
    p99_mark = max(P99_FACTOR * floor['p99'], P99_MIN)
    out['passed'] = out['apart_mean'] <= mean_mark and out['apart_p99'] <= p99_mark
    out['marks'] = dict(mean=mean_mark, p99=p99_mark)
    return out


# ------------------------------------------------------------------------------------------------- self test

def selftest():
    failures = []

    def expect(cond, what):
        print(('  ok    ' if cond else '  FAIL  ') + what)
        if not cond:
            failures.append(what)

    base = {
        'header': {'probe': '0.1.0', 'time': 'x'},
        'engine': {'colorSpace': 'Linear', 'quality': {'antiAliasing': 8, 'shadowDistance': 200.0}, 'layers': {'10': 'Chara'}},
        'configs': {'kks.rtbridge': {'Style|Rendering style': 'Photoreal', 'Skin|Peach fuzz': '0.26'}},
        'lights': [{'path': 'H:/CameraBase/Camera/Directional Light', 'intensity': 1.0, 'position': [0.1, 1.2, -0.3]},
                   {'path': 'MinsyukuMyroom:/Map/light_sun', 'intensity': 1.3, 'position': [1.0, 2.0, 3.0]}],
        'renderers': {'renderers': [{'path': 'H:/chaF_001/BodyTop/o_body_a', 'character': 'H:/chaF_001', 'materials': [0]},
                                    {'path': 'MinsyukuMyroom:/Map/floor', 'character': None, 'materials': [1]}],
                      'materials': [{'index': 0, 'name': 'cf_m_body', 'shader': 'KKSUnified/SkinPlus', 'properties': {'_MainTex': {'tex': 'body#4096x4096#BC7'}}},
                                    {'index': 1, 'name': 'floor', 'shader': 'KKSUnified/RoomStandard', 'properties': {'_Glossiness': 0.2}}]},
        'textures': [{'id': 'body#4096x4096#BC7', 'hash': 'aaaa', 'mean': [0.8, 0.6, 0.5, 1.0]}],
        'characters': [{'path': 'H:/chaF_001', 'card': 'Vulpisfoglia.png', 'bones': {'cf_j_hips': [[0, 1, 0], [0, 0, 0, 1], [1, 1, 1]]}}],
    }
    other = json.loads(json.dumps(base))
    other['header']['time'] = 'y'
    # the same character under another number in the other program
    other['characters'][0]['path'] = 'H:/chaF_002'
    other['renderers']['renderers'][0]['path'] = 'H:/chaF_002/BodyTop/o_body_a'
    other['renderers']['renderers'][0]['character'] = 'H:/chaF_002'
    rules = load_allow(None)
    r = compare_dumps(base, other, rules)
    expect(r['differences'] == 0, 'identical scenes (character renumbered, header differs) -> no differences (got %d)' % r['differences'])

    changed = json.loads(json.dumps(other))
    changed['configs']['kks.rtbridge']['Skin|Peach fuzz'] = '0.4'
    r = compare_dumps(base, changed, rules)
    expect(r['differences'] == 1 and list(r['parts']) == ['configs.kks.rtbridge'], 'a changed setting -> one difference in configs (got %s)' % r['parts'])

    changed = json.loads(json.dumps(other))
    changed['textures'][0]['hash'] = 'bbbb'
    r = compare_dumps(base, changed, rules)
    expect(r['differences'] == 1 and any(p.startswith('textures[') for p in r['parts']), 'a changed texture -> one difference in textures (got %s)' % r['parts'])

    changed = json.loads(json.dumps(other))
    changed['lights'][1]['position'] = [1.0, 2.05, 3.0]
    r = compare_dumps(base, changed, rules)
    expect(r['differences'] == 1 and 'lights[MinsyukuMyroom:/Map/light_sun]' in r['parts'], 'a moved light -> one difference on that light (got %s)' % r['parts'])

    changed = json.loads(json.dumps(other))
    changed['lights'][1]['position'] = [1.0, 2.00001, 3.0]
    r = compare_dumps(base, changed, rules)
    expect(r['differences'] == 0, 'a light moved by 10 um (float noise) -> no difference (got %d)' % r['differences'])

    changed = json.loads(json.dumps(other))
    changed['renderers']['materials'][0]['shader'] = 'Shader Forge/main_skin'
    r = compare_dumps(base, changed, rules)
    expect(r['differences'] == 1 and 'renderers[chara:Vulpisfoglia.png/BodyTop/o_body_a]' in r['parts'],
           'a material left on the game shader -> one difference on that renderer (got %s)' % r['parts'])

    changed = json.loads(json.dumps(other))
    changed['characters'][0]['bones']['cf_j_hips'][0] = [0, 1.01, 0]
    r = compare_dumps(base, changed, rules)
    expect(r['differences'] == 1, 'a bone 1 cm off -> one difference (got %d)' % r['differences'])

    changed = json.loads(json.dumps(other))
    del changed['lights'][0]
    r = compare_dumps(base, changed, rules)
    expect(r['differences'] > 0 and 'lights[H:/CameraBase/Camera/Directional Light]' in r['parts'], 'a missing light -> reported (got %s)' % r['parts'])

    # pictures
    from PIL import Image
    tmp = tempfile.mkdtemp(prefix='kksr_parity_')
    rng = np.random.default_rng(1)
    img = (rng.random((180, 320, 3)) * 160 + 40).astype(np.float32)
    img[60:120, 100:220] = [230, 180, 160]  # a skin-like patch

    def save(name, arr):
        p = os.path.join(tmp, name)
        Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8)).save(p)
        return p

    a = save('a.png', img)
    b = save('b.png', img + rng.normal(0, 0.6, img.shape))
    c = save('c.png', img + rng.normal(0, 0.6, img.shape))
    brighter = save('bright.png', img * 1.05)
    skin_shift = img.copy()
    skin_shift[60:120, 100:220] = [236, 176, 160]
    tinted = save('tint.png', skin_shift)
    floor = picture_diff(a, b)
    box = (100 / 320, 60 / 180, 220 / 320, 120 / 180)
    same = judge(picture_diff(a, c, box), floor)
    expect(same['passed'], 'noise like the floor -> pass (%s)' % [(x['name'], round(x['value'], 3) if x['value'] is not None else None) for x in same['checks']])
    br = judge(picture_diff(a, brighter, box), floor)
    expect(not br['passed'], 'a picture 5 %% brighter -> fail (%s)' % [(x['name'], round(x['value'], 3) if x['value'] is not None else None) for x in br['checks']])
    tn = picture_diff(a, tinted, box)
    expect(tn['skin_de'] > SKIN_DE_MAX, 'skin 6 levels redder -> skin dE2000 %.2f over %.1f' % (tn['skin_de'], SKIN_DE_MAX))
    # CIEDE2000 against Sharma's published test pair 1 (dE 2.0425)
    de = ciede2000(np.array([[50.0, 2.6772, -79.7751]]), np.array([[50.0, 0.0, -82.7485]]))[0]
    expect(abs(de - 2.0425) < 1e-3, 'CIEDE2000 test pair 1 = %.4f (2.0425)' % de)
    tr = change_transfer(a, brighter, c, save('bright_c.png', load_rgb(c) * 1.05), floor)
    expect(tr['passed'], 'the same change on both sides -> L3 pass (apart %.2f)' % tr['apart_mean'])
    tr = change_transfer(a, brighter, c, c, floor)
    expect(not tr['passed'], 'a change on one side only -> L3 fail (apart %.2f)' % tr['apart_mean'])
    print('selftest: %s' % ('passed' if not failures else '%d failed' % len(failures)))
    return 0 if not failures else 1


# ------------------------------------------------------------------------------------------------- command line

def _print_l1(r, limit=60):
    print('keys: %d / %d; differences: %d; allowed: %d' % (r['keys_a'], r['keys_b'], r['differences'], r['allowed']))
    for part, n in r['parts'].items():
        print('  %-90s %d' % (part, n))
    for d in r['items'][:limit]:
        print('    %s\n        A: %s\n        B: %s' % (d['key'], json.dumps(d['a'], ensure_ascii=False)[:200], json.dumps(d['b'], ensure_ascii=False)[:200]))
    if len(r['items']) > limit:
        print('    ... %d more in the report' % (len(r['items']) - limit))


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('mode', choices=['l1', 'l2', 'floor', 'l3', 'selftest'])
    ap.add_argument('paths', nargs='*')
    ap.add_argument('--allow', default=os.path.join(HERE, 'parity_allow.json'))
    ap.add_argument('--floor')
    ap.add_argument('--skin-box')
    ap.add_argument('--l0', action='store_true', help='l1 over engine, plugins and configs only')
    ap.add_argument('--out')
    args = ap.parse_args(argv)
    if args.mode == 'selftest':
        return selftest()
    box = tuple(float(x) for x in args.skin_box.split(',')) if args.skin_box else None
    if args.mode == 'l1':
        if len(args.paths) != 2:
            ap.error('l1 needs two dump folders')
        r = compare_dumps(load_dump(args.paths[0]), load_dump(args.paths[1]), load_allow(args.allow),
                          sections={'engine', 'plugins', 'configs'} if args.l0 else None)
        _print_l1(r)
        result, code = r, (0 if r['differences'] == 0 else 1)
    elif args.mode in ('l2', 'floor'):
        if len(args.paths) != 2:
            ap.error('%s needs two pictures' % args.mode)
        d = picture_diff(args.paths[0], args.paths[1], box)
        if args.mode == 'floor':
            result, code = d, 0
        else:
            if args.floor:
                with open(args.floor, encoding='utf-8') as f:
                    d['judgement'] = judge(d, json.load(f))
            result = d
            code = 0 if d.get('judgement', {}).get('passed', True) else 1
        print(json.dumps(result, indent=1, ensure_ascii=False))
    else:
        if len(args.paths) != 4 or not args.floor:
            ap.error('l3 needs four pictures and --floor')
        with open(args.floor, encoding='utf-8') as f:
            result = change_transfer(*args.paths, json.load(f))
        print(json.dumps(result, indent=1))
        code = 0 if result['passed'] else 1
    if args.out:
        with open(args.out, 'w', encoding='utf-8') as f:
            json.dump(result, f, indent=1, ensure_ascii=False)
    return code


if __name__ == '__main__':
    sys.exit(main())
