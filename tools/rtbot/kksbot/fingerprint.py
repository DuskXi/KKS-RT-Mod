"""The conditions a picture was taken under, and a loud warning when two pictures set side by side were not taken under the same
ones (2026-12-12: each line's pictures were good one time and bad the next). Read from the picture's record
(<picture>.json); no game needed. What the record lacks (older bots) is left out, never guessed.

    from kksbot.fingerprint import of, apart, warn
    print(of('a.png')['id'])             # short id: the same id = the same builds, settings, style and place
    warn(['before.png', 'after.png'])    # prints every condition that differs; returns them

    python -m kksbot.fingerprint a.png [b.png ...]      # one: its conditions; more: what differs from the first

The comparing tools call warn() themselves (kksbot.sheets compare / sheet, kksr parity l2 / l3). A setting the script itself set
(the point of an A/B) is listed apart from one nobody asked for. Bringing a session to the user's settings is
kksbot.user_look.apply's job; this only records and warns.
"""
import hashlib
import json
import os
import sys

STOPS = 0.15            # exposure apart by more (stops)
LIGHT = 0.12            # the scene's own light apart by more (relative): exposure taken out
DRIFT = 50.0            # cloud shadows drifted apart by more (m)
KEYS_OFF = ('General|Toggle preview', 'General|Log alignment', 'General|Show badge', 'General|Show preview at start')


def _record(picture):
    path = picture if picture.lower().endswith('.json') else os.path.splitext(picture)[0] + '.json'
    try:
        with open(path, encoding='utf-8') as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def _stats(record):
    s = (record.get('stats') or {}).get('KKS_RTBridge')
    return s if isinstance(s, dict) else {}


def _short(values):
    return hashlib.sha256(json.dumps(values, sort_keys=True, ensure_ascii=False).encode('utf-8')).hexdigest()[:10]


def _user_apart(settings):
    """The picture settings that are not the user's own game's ({} where user_look is not in this checkout, or the file is not there)."""
    try:
        from . import user_look
        want = user_look.picture()
    except Exception:  # noqa: BLE001 - only a note: no user file on this machine, or a checkout before user_look
        return None
    out = {}
    for (section, key), value in want.items():
        have = settings.get(section + '|' + key)
        if have is not None and str(have).strip().lower() != value.strip().lower():
            out[section + '|' + key] = '%s (user %s)' % (have, value)
    return out


def of(picture, user=True):
    """A picture's conditions as one flat dictionary; {} when it has no record."""
    r = _record(picture)
    if not r:
        return {}
    s, settings = _stats(r), {k: v for k, v in (r.get('settings') or {}).items() if k not in KEYS_OFF and 'shortcut' not in k.lower()}
    settle, meter = r.get('settle') or {}, (r.get('lighting') or {}).get('_KKSU_Meter') or []
    lamps = s.get('lamps') or {}
    out = {
        'bridge': r.get('bridge'), 'builds': r.get('builds'), 'bridge on': str(settings.get('General|Enabled', '')).lower() != 'false' and bool(r.get('bridge')),
        'ray tracing': r.get('rayTracing'), 'style': settings.get('Style|Rendering style'), 'settings': _short(settings) if settings else None,
        'not default': r.get('settingsNotDefault'),
        'map': r.get('map'), 'cycle': r.get('cycle'), 'size': r.get('size'), 'super resolution': (r.get('superResolution') or {}).get('mode'),
        'exposure': r.get('exposure'), 'scene light': meter[2] if len(meter) > 2 else None,
        'rays built': settle.get('raysBuilt') if settle.get('label') == r.get('label') else None,
        'eye settled': settle.get('eyeStill') if settle.get('label') == r.get('label') else None,
        'incident lux': s.get('incidentLux'), 'bounce light': s.get('bounceLight'), 'room meshes': s.get('roomMeshes'),
        'lamps': lamps or None, 'down only lamps': sorted(k for k, v in lamps.items() if 'a spot (0.0, -1.0, 0.0) cos 0.00' in str(v)) if lamps else None,
        'clouds': s.get('clouds'), 'cloud shadows': s.get('cloudShadows'), 'under roof': s.get('underRoof'),
        'load': r.get('loads'), 'kept map swaps': r.get('keptMap'), 'scene reuses': r.get('sceneReuses'),
    }
    if user:
        out['not the user\'s'] = _user_apart(settings)
    # the id: what should be the same for two pictures to be compared; not what the run made of it (exposure, light, lamps)
    out['id'] = _short([out[k] for k in ('builds', 'bridge', 'settings', 'map', 'cycle', 'size', 'super resolution')] + [bool(out['kept map swaps'])])
    return out


def _ratio(x, y):
    if not isinstance(x, (int, float)) or not isinstance(y, (int, float)) or x <= 0 or y <= 0:
        return None
    return max(x, y) / min(x, y)


def _same_view(ra, rb):
    """The same camera (5 mm, 0.1 degree): only then do the picture's own light and exposure compare."""
    ca, cb = ra.get('camera') or {}, rb.get('camera') or {}
    if not ca or not cb:
        return False
    near = all(abs(x - y) < 0.005 for x, y in zip(ca.get('position', []), cb.get('position', [])))
    return near and all(abs(x - y) < 0.002 for x, y in zip(ca.get('forward', []), cb.get('forward', []))) and abs(ca.get('fov', 0) - cb.get('fov', 0)) < 0.1


def _asked(record):
    """The settings a script set itself ('Section|Key = value' of every client)."""
    return {c.split(' = ', 1)[0] for client in record.get('clients') or [] for c in client.get('changed') or []}


def apart(a, b):
    """What differs between two pictures' conditions: [(kind, text)], kind 'warn' (nobody asked for it, the pair does not
    compare) or 'note' (set by a script, or a different place or build: the comparison's own point)."""
    ra, rb = _record(a), _record(b)
    if not ra or not rb:
        return [('warn', '没有条件记录（json）：%s' % ', '.join(os.path.basename(p) for p, r in ((a, ra), (b, rb)) if not r))]
    fa, fb, out = of(a, user=False), of(b, user=False), []

    def say(kind, text):
        out.append((kind, text))

    for key, name in (('map', '地图'), ('cycle', '时段'), ('size', '尺寸'), ('super resolution', '超分')):
        if fa[key] != fb[key]:
            say('note', '%s不同：%s / %s' % (name, fa[key], fb[key]))
    if fa['bridge on'] != fb['bridge on']:
        say('note', '一张是原版（桥没开），其余条件不比')
        return out
    if not fa['bridge on']:
        return out
    same_place = fa['map'] == fb['map'] and fa['cycle'] == fb['cycle']
    for f, p in ((fa, a), (fb, b)):
        if f['ray tracing'] not in (None, 'ready'):
            say('warn', '%s 出图时光追没就绪：%s' % (os.path.basename(p), f['ray tracing']))
        if f['rays built'] is False:
            say('warn', '%s 出图时光追场景还没建完（缺网格：少影子、少光）' % os.path.basename(p))
        if f['eye settled'] is False:
            say('warn', '%s 出图时曝光还没收敛' % os.path.basename(p))
    if fa['bridge'] != fb['bridge']:
        say('note', '桥版本不同：%s / %s' % (fa['bridge'], fb['bridge']))
    if fa['builds'] and fb['builds']:
        for name in sorted(set(fa['builds']) | set(fb['builds'])):
            if fa['builds'].get(name) != fb['builds'].get(name):
                say('note', '构建不同：%s %s / %s' % (name, fa['builds'].get(name), fb['builds'].get(name)))
    sa, sb, asked = ra.get('settings') or {}, rb.get('settings') or {}, _asked(ra) | _asked(rb)
    for k in sorted(set(sa) | set(sb)):
        if k not in KEYS_OFF and sa.get(k) != sb.get(k):
            say('note' if k in asked else 'warn', '设置%s：%s = %s / %s' % ('（脚本设的）' if k in asked else '不同，没有脚本设过', k, sa.get(k), sb.get(k)))
    if not same_place:
        return out  # another place or time: its light, lamps and meshes are its own
    if fa['room meshes'] is not None and fb['room meshes'] is not None and fa['room meshes'] != fb['room meshes']:
        say('warn', '房间网格数不同：%s / %s' % (fa['room meshes'], fb['room meshes']))
    if fa['lamps'] and fb['lamps']:
        for name in sorted(set(fa['lamps']) | set(fb['lamps'])):
            if fa['lamps'].get(name) != fb['lamps'].get(name):
                say('warn', '灯 %s 的状态不同：%s / %s' % (name, fa['lamps'].get(name), fb['lamps'].get(name)))
    view = _same_view(ra, rb)
    if not view:
        say('note', '机位不同：画面里的光和曝光不比')
    r = _ratio(fa['scene light'], fb['scene light']) if view else None
    if r and r > 1 + LIGHT:
        say('warn', '画面里的光（已除去曝光）差 %.0f %%：%.4f / %.4f' % ((r - 1) * 100, fa['scene light'], fb['scene light']))
    r = _ratio(fa['incident lux'], fb['incident lux'])
    if r and r > 1 + 2 * LIGHT:
        say('warn', '人物处照度差 %.1f 倍：%.0f / %.0f lx' % (r, fa['incident lux'], fb['incident lux']))
    r = _ratio(fa['exposure'], fb['exposure']) if view else None
    if r and r > 2 ** STOPS:
        say('warn', '曝光不同：x%.2f / x%.2f' % (fa['exposure'], fb['exposure']))
    ca, cb = fa['clouds'], fb['clouds']
    if ca and cb and fa['cloud shadows'] and not (fa['under roof'] and fb['under roof']) and str(fa['cycle']).lower() not in ('night', 'midnight'):
        drift = ((ca[1] - cb[1]) ** 2 + (ca[2] - cb[2]) ** 2) ** 0.5
        if ca[0] != cb[0] or (ca[0] > 0 and drift > DRIFT):
            say('warn', '云影不同：云量 %.2f / %.2f，漂移相差 %.0f m（白天街上曝光会差两档）' % (ca[0], cb[0], drift))
    if fa['load'] and fb['load'] and fa['load'] != fb['load']:
        say('note', '进程里第 %s 次 / 第 %s 次载入' % (fa['load'], fb['load']))
    if bool(fa['kept map swaps']) != bool(fb['kept map swaps']):
        say('warn', '一张是保留地图换人（keepmap）拍的，一张不是')
    return out


def warn(pictures, quiet_notes=False, out=None):
    """Every later picture against the first; printed as a banner when something nobody asked for differs.
    Returns {picture: [(kind, text), ...]} of those with differences."""
    out = out or sys.stdout
    found = {}
    if len(pictures) < 2:
        return found
    first = pictures[0]
    for p in pictures[1:]:
        d = apart(first, p)
        if d:
            found[p] = d
    bad = {p: [t for k, t in d if k == 'warn'] for p, d in found.items() if any(k == 'warn' for k, _ in d)}
    if bad:
        bar = '!' * 78
        print(bar, file=out)
        print('!!  条件不同：下面的图不能和 %s 直接比' % os.path.basename(first), file=out)
        for p, texts in bad.items():
            print('!!  %s' % p, file=out)
            for t in texts:
                print('!!      ' + t, file=out)
        print(bar, file=out, flush=True)
    if not quiet_notes:
        for p, d in found.items():
            for k, t in d:
                if k == 'note':
                    print('    （%s：%s）' % (os.path.basename(p), t), file=out, flush=True)
    return found


def main(argv):
    if len(argv) == 1:
        for k, v in of(argv[0]).items():
            if isinstance(v, dict):
                print('%s：%s' % (k, '无' if not v else ''))
                for n in sorted(v):
                    print('    %s = %s' % (n, v[n]))
            else:
                print('%s：%s' % (k, v))
        return 0
    found = warn(argv)
    if not found:
        print('条件相同（%d 张）' % len(argv))
    return 1 if any(k == 'warn' for d in found.values() for k, _ in d) else 0


if __name__ == '__main__':
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    sys.exit(main(sys.argv[1:]))
