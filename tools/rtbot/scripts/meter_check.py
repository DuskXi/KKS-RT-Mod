"""Does the eye meter every scene? (2026-11-13: studio scene cs0007330 never gave the eye a reading, so it kept
whatever exposure it came in with). Visits scenes, holds in each, shoots one picture, then reads the game log per scene: how
many readings the eye took, why it took none when it did not (the bridge logs "Eye adaptation: no reading for ..." after
5 s without one), the exposure it aimed at and the matrix line.

    python tools/rtbot/scripts/meter_check.py [--install] [--build <checkout>] [--hold 40] [--scenes a.png,b.png]
    python tools/rtbot/scripts/meter_check.py exterior [--install] [--build <checkout>] [--hold 40] [--seconds 15]
    python tools/rtbot/scripts/meter_check.py report <session folder>      (again from its game.log, no game)

exterior: the cost on a crowded main-game exterior (the minshuku street, 15 cards, as perf_m1's minshuku15), the overlays'
share on and off: each held --hold seconds (the bridge logs "Eye meter cost: ..." every 10 s while the performance probe is
not recording), then frame times for --seconds. The report lists the cost lines per arm and the frame times.

Default scenes: the one that never metered (cs0007330), the census's black silhouette (cs0002750), and the calibration's
four moderate ones (they must read as before). The first scene is visited once more first with [Eye adaptation] Overlays
leave the meter by their share off (the old all-or-nothing exclusion), to show what it did there (--no-binary: skip;
--binary all: every scene both ways, back to back).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.machine import load_line, load_now  # noqa: E402

PINS = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'pins', 'picture_defaults.json')
SCENES = ['Official/koikatu_cs0007330.png', 'Official/koikatu_cs0002750.png', 'Official/koikatu_cs0001376.png',
          'Official/koikatu_cs0004124.png', 'Official/koikatu_cs0003208.png', 'Official/koikatu_cs0003666.png']
SCENE = re.compile(r'from meter_check: studioscene \{"path":"([^"]+)"')
SHARE_SET = re.compile(r'from meter_check: set \{"section":"Eye adaptation","key":"Overlays leave the meter by their share","value":"(\w+)"')
OVERLAYS = re.compile(r'Eye adaptation: (\d+ overlay parts left out of the meter.*)$')
SHARE_KEY = ('Eye adaptation', 'Overlays leave the meter by their share')
AVERAGE = re.compile(r'Eye adaptation: scene average ([\d.eE+-]+) .*?exposure aims ([+-]?[\d.]+) stops \(now ([+-]?[\d.]+)')
NONE = re.compile(r'Eye adaptation: no reading for (\d+) s: (.*)$')
MATRIX = re.compile(r'Matrix metering: .*?this frame matrix ([\d.eE+-]+) against bright part ([\d.eE+-]+) \(([+-][\d.]+) stops apart')
WHOLE = re.compile(r'Eye adaptation: (.*whole frame.*)$')
COST = re.compile(r'Eye meter cost: GPU copy before the see-through parts ([\d.]+ ms|-), overlays\' share copies ([\d.]+ ms|-), '
                  r'overlay marks ([\d.]+ ms|-) \((\d+) overlay parts, ([^)]*)\); main thread ([\d.]+) ms a reading')
EXTERIOR = re.compile(r'from meter_check: shots \{"text":"name=(ext_\w+)')
LOAD = re.compile(r'from meter_check: scene \{')
FRAMES = re.compile(r'(frametimes \[.*)$')


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def read_log(log):
    out, current, mode = {}, None, 'share'
    with open(log, encoding='utf-8', errors='replace') as f:
        for line in f:
            m = SHARE_SET.search(line)
            if m:
                mode = 'share' if m.group(1).lower() == 'true' else 'all-or-nothing'
                if current is not None and current.startswith('ext_'):
                    current = None   # the switch moved: what follows belongs to the next arm (its hold shot names it)
                continue
            m = SCENE.search(line)
            if m:
                current = '%s (%s)' % (m.group(1), mode)
                out[current] = {'readings': 0, 'none': [], 'aims': [], 'matrix': [], 'whole': [], 'overlays': [], 'cost': [],
                                'frames': []}
                continue
            if LOAD.search(line):
                current = None       # a new place: its loading readings belong to no arm
                continue
            m = EXTERIOR.search(line)
            if m and m.group(1).endswith('_hold'):
                current = '%s (%s)' % (m.group(1)[:-5], mode)
                out.setdefault(current, {'readings': 0, 'none': [], 'aims': [], 'matrix': [], 'whole': [], 'overlays': [],
                                         'cost': [], 'frames': []})
                continue
            if current is None:
                continue
            s = out[current]
            m = COST.search(line)
            if m:
                s['cost'].append({'opaque': m.group(1), 'share': m.group(2), 'marks': m.group(3), 'overlays': int(m.group(4)),
                                  'mode': m.group(5), 'cpu': float(m.group(6))})
                continue
            m = FRAMES.search(line)
            if m:
                s['frames'].append(m.group(1)[:220])
                continue
            m = OVERLAYS.search(line)
            if m:
                s['overlays'].append(m.group(1).strip())
                continue
            m = AVERAGE.search(line)
            if m:
                s['readings'] += 1
                s['aims'].append((float(m.group(2)), float(m.group(3))))
                continue
            m = NONE.search(line)
            if m:
                s['none'].append(m.group(2).strip())
                continue
            m = MATRIX.search(line)
            if m:
                s['matrix'].append(float(m.group(3)))
                continue
            m = WHOLE.search(line)
            if m:
                s['whole'].append(m.group(1).strip())
    return out


def report(folder, machine_line):
    data = read_log(os.path.join(folder, 'game.log'))
    with open(os.path.join(folder, 'meter_check.json'), 'w', encoding='utf-8') as f:
        json.dump(data, f, ensure_ascii=False, indent=1)
    lines = ['# 每个场景眼睛都测光了吗（%s）' % os.path.basename(folder), '', machine_line, '',
             '| 场景（叠加层排除方式） | 读数（日志条数） | 最后瞄准 / 当前（档） | 矩阵比亮部（档） | 叠加层 | 没有读数的原因 | 整幅兜底 |',
             '|---|---|---|---|---|---|---|']
    for scene, s in data.items():
        last = s['aims'][-1] if s['aims'] else None
        lines.append('| %s | %d | %s | %s | %s | %s | %s |' % (
            os.path.basename(scene), s['readings'], '%+.2f / %+.2f' % last if last else '—',
            ' '.join('%+.2f' % x for x in s['matrix'][-3:]) or '—', '；'.join(s['overlays'][-1:]) or '—',
            '；'.join(sorted(set(s['none'])))[:300] or '—', '；'.join(sorted(set(s['whole'])))[:200] or '—'))
    # the same place by share and all or nothing: the aims side by side (beach and aquarium must not move)
    pairs = {}
    for scene, s in data.items():
        base = re.sub(r'(_share|_allornothing)? \((share|all-or-nothing)\)$', '', scene)
        mode = 'share' if scene.endswith('(share)') else 'old'
        if s['aims']:
            pairs.setdefault(base, {})[mode] = s['aims'][-1][0]
    both = {k: v for k, v in pairs.items() if len(v) == 2}
    if both:
        lines += ['', '## 新旧排除方式下的曝光目标', '', '| 场景 | 整块排除 | 按占比 | 相差（档） |', '|---|---|---|---|']
        for k, v in both.items():
            lines.append('| %s | %+.2f | %+.2f | %+.2f |' % (os.path.basename(k), v['old'], v['share'], v['share'] - v['old']))
    costs = [(scene, s) for scene, s in data.items() if s.get('cost') or s.get('frames')]
    if costs:
        lines += ['', '## 开销（桥的 D3D11 时间戳；每 10 s 一条，性能探针录制时不出）', '',
                  '| 场景（方式） | 透明前小图拷贝 | 叠加层占比小图 | 叠加层标记 | 叠加层数 | 主线程每次读数 | 条数 |', '|---|---|---|---|---|---|---|']
        for scene, s in costs:
            c = s['cost']
            if c:
                last = c[len(c) // 2:] or c   # the later half: settled
                def med(key):
                    vals = sorted(float(x[key].split()[0]) for x in last if x[key] != '-')
                    return '%.3f ms' % vals[len(vals) // 2] if vals else '—'
                cpu = sorted(x['cpu'] for x in last)
                lines.append('| %s | %s | %s | %s | %d | %.3f ms | %d |' % (
                    os.path.basename(scene), med('opaque'), med('share'), med('marks'), last[-1]['overlays'],
                    cpu[len(cpu) // 2], len(c)))
            for fr in s.get('frames', []):
                lines.append('| %s | 帧时间：%s | | | | | |' % (os.path.basename(scene), fr.replace('|', '/')))
    path = os.path.join(folder, 'meter_check.md')
    with open(path, 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')
    print(path)


# (name, scene arguments, cards, frame times too): the crowded exterior for the cost; the beach with the sea in frame and the
# aquarium's glass and water inside, which must meter as before (what is drawn between the two small pictures is
# not only overlays - the share grades only the pixels the overlays' own renderers cover, so these must not move)
PLACES = [
    ('minshuku15', dict(map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18', cycle='Daytime'), 15, True),
    ('beach', dict(map=4, mapmatch='Beach', door='', cycle='Daytime'), 1, False),
    ('aquarium', dict(map=29, mapmatch='', door='0', cycle='Daytime'), 1, False),
]


def exterior():
    """Main-game places, the overlays' share on and off in each (see PLACES)."""
    import glob
    hold = float(arg('--hold', '40'))
    seconds = int(arg('--seconds', '15'))
    build = arg('--build', '')
    cards = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
    if len(cards) < 15:
        cards = sorted(glob.glob(kks_paths.card(r'2026-10新增\**\*.png'), recursive=True))
    machine_before = load_now()
    session = Session(idle=1800, install='--install' in sys.argv, native=True,
                      checkout=os.path.abspath(build) if build else None).start()
    pins = {}
    if os.path.exists(PINS):
        with open(PINS, encoding='utf-8') as f:
            pins = json.load(f)
    try:
        with Bot(session=session, name='meter_check', caps=['config'], dirty='clean') as bot:
            try:
                for k, v in pins.items():
                    section, key = k.split('|', 1)
                    bot.set(section, key, str(v).lower() if isinstance(v, bool) else str(v))
                only = [p for p in (arg('--places') or '').split(',') if p]
                for place, where, count, timed in PLACES:
                    if only and place not in only:
                        continue
                    members = [(cards[(1 + i) % len(cards)], 4 if count > 1 else 1) for i in range(count)]
                    bot.scene('ext_' + place, member=members, settle=12, staybefore=4, **where)
                    bot.shots('ext_%s_place' % place, shots='group', groupviews='front', portraits='', steady=8)
                    for share in ('true', 'false'):
                        bot.set(SHARE_KEY[0], SHARE_KEY[1], share)
                        name = 'ext_%s_%s' % (place, 'share' if share == 'true' else 'allornothing')
                        bot.shots(name + '_hold', shots='group', groupviews='front', portraits='', steady=3)
                        bot.wait(seconds=hold)
                        bot.shots(name, shots='group', groupviews='front', portraits='', steady=5,
                                  **({'frametimes': seconds} if timed else {}))
                        print(name, 'done', flush=True)
                bot.leave()
            finally:
                bot.restore()
    finally:
        session.close()
    report(session.folder, load_line(machine_before, load_now()))


def main():
    hold = float(arg('--hold', '40'))
    scenes = [s for s in (arg('--scenes') or '').split(',') if s] or SCENES
    build = arg('--build', '')
    machine_before = load_now()
    session = Session(idle=1800, install='--install' in sys.argv, studio=True, fast=True, native=True,
                      checkout=os.path.abspath(build) if build else None).start()
    pins = {}
    if os.path.exists(PINS):
        with open(PINS, encoding='utf-8') as f:
            pins = json.load(f)
    try:
        with Bot(session=session, name='meter_check', caps=['config'], dirty='clean') as bot:
            try:
                for k, v in pins.items():
                    section, key = k.split('|', 1)
                    bot.set(section, key, str(v).lower() if isinstance(v, bool) else str(v))
                if arg('--binary') == 'all':   # every scene both ways, back to back (an A/B in one session)
                    visits = [(s, v) for s in scenes for v in ('false', 'true')]
                else:
                    visits = ([(scenes[0], 'false')] if '--no-binary' not in sys.argv else []) + [(s, 'true') for s in scenes]
                for scene, share in visits:
                    bot.set(SHARE_KEY[0], SHARE_KEY[1], share)
                    bot.studio_scene(scene, settle=10)
                    bot.wait(seconds=hold)
                    tag = os.path.splitext(os.path.basename(scene))[0] + ('' if share == 'true' else '_allornothing')
                    bot.shots(tag, shots='default', portraits='', holdeye=0, steady=4)
                    print(scene, share, 'held', flush=True)
            finally:
                bot.restore()
    finally:
        session.close()
    report(session.folder, load_line(machine_before, load_now()))


if __name__ == '__main__':
    if len(sys.argv) > 2 and sys.argv[1] == 'report':
        report(os.path.abspath(sys.argv[2]), '（离线重算）')
    elif len(sys.argv) > 1 and sys.argv[1] == 'exterior':
        exterior()
    else:
        main()
