"""Calibrate [Eye adaptation] Daylight reference for the matrix meter (2026-11-13; docs/release/测光_矩阵与曲线.md).

The two meters read the same bright window of the picture (80 - 98.3 %); the matrix meter only reweights its cells (by how
far each lies from the characters' brightness, the characters' own cells a little more). So the two references differ by
how far the reweighting moves the reading, and that is what this measures. The bridge logs both readings of one frame every
20 s:

    Matrix metering: reference ... ; this frame matrix 0.1234 against bright part 0.4567 (+1.89 stops apart; ...)

This visits a set of scenes and holds in each long enough for several of those lines, then reads them out of the log, each
attributed to the scene the bot had loaded (its "studioscene" command line). Rewritten after a review:
  - the regex follows the current log line (the old one matched a format no longer logged: the table came out empty),
  - per scene, the first reading is dropped (a scene's first can still be the takeover's transient: references 100 times
    apart were logged seconds apart), the rest give the scene's median,
  - scenes with large clipped or crushed areas are shown but left out of the proposal (the window ends at 98.3 %, so a
    picture whose top is clipped or whose bottom is black reads what the window cut, not the light),
  - the proposal is the median over the scenes' medians (each condition counts once, however many readings it gave).

More than one lighting condition (2026-11-13): sunny exteriors, daylight interiors, a shaded exterior, a
high-key and a dim interior - the extreme ones are shot and listed, only the moderate ones propose. Not between 15:45 and 17:00 or 07:45 and 09:00 machine time (other programs use the GPU then).

    python tools/rtbot/scripts/look_calibrate.py [--install] [--build <checkout>] [--hold 70]
    python tools/rtbot/scripts/look_calibrate.py report <session folder>      (again from its game.log, no game)
"""
import json
import os
import re
import statistics
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.machine import load_line, load_now  # noqa: E402

PINS = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'pins', 'picture_defaults.json')
BRIGHT_KEY = 'Eye adaptation|Daylight reference (bright part)'
MATRIX_KEY = 'Eye adaptation|Daylight reference for the matrix meter'
# studio scenes, so the camera and the light do not move while the readings settle
# (the first run's four were a sunny exterior and three with large black voids or blown areas; the census of 2026-11-12,
# renders/20261112_054040_session, gave the moderate ones added here - the run measures each again and decides)
SCENES = [
    ('sunny_exterior', 'Official/koikatu_cs0001376.png', '晴天外景（校门）'),
    ('open_ground', 'Official/koikatu_cs0004124.png', '晴天空地（远处地平线）'),
    ('classroom_window', 'Official/koikatu_cs0003208.png', '教室窗边（白天）'),
    ('classroom_bright', 'Official/koikatu_cs0003666.png', '明亮教室'),
    ('shaded_exterior', 'Official/koikatu_cs0000916.png', '阴影外景（门廊）'),
    ('bright_interior', 'Official/koikatu_cs0007330.png', '明亮室内（高调）'),
    ('dim_interior', 'Official/koikatu_cs0005956.png', '昏暗室内（台灯）'),
]
LINE = re.compile(r'this frame matrix ([\d.eE+-]+) against bright part ([\d.eE+-]+) \(([+-][\d.]+) stops apart')
REF = re.compile(r'Matrix metering: reference ([\d.eE+-]+)')
SCENE = re.compile(r'from look_calibrate: studioscene \{"path":"([^"]+)"')
# a picture with more than this share clipped (any channel at 250 or more, of 255) or dark (more than 5 stops below the
# picture's median, in display-linear luminance - so it does not hang on the exposure being calibrated: a fixed "at 4 or
# less" did, and the first run's pictures at the false 0.15 all read as crushed) is left out of the proposal. Chosen by eye
# on the census, not derived - the report shows every scene's shares so they can be questioned
CLIPPED_AT_MOST, DARK_AT_MOST, DARK_STOPS = 0.05, 0.20, 5


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def extremes(picture):
    import numpy as np
    from PIL import Image
    a = np.asarray(Image.open(picture).convert('RGB')).astype(np.float64)
    clipped = float((a.max(axis=2) >= 250).mean())
    s = a / 255.0
    lin = np.where(s <= 0.04045, s / 12.92, ((s + 0.055) / 1.055) ** 2.4)
    lum = 0.2126 * lin[..., 0] + 0.7152 * lin[..., 1] + 0.0722 * lin[..., 2]
    return clipped, float((lum < max(float(np.median(lum)), 1e-6) / 2 ** DARK_STOPS).mean())


def readings_by_scene(log):
    """Every matrix line, attributed to the scene the bot had loaded last (none before the first)."""
    paths = {scene: key for key, scene, _ in SCENES}
    out, current = {}, None
    with open(log, encoding='utf-8', errors='replace') as f:
        for line in f:
            m = SCENE.search(line)
            if m:
                current = paths.get(m.group(1))
                continue
            m = LINE.search(line)
            if m and current:
                r = REF.search(line)
                out.setdefault(current, []).append({'matrix': float(m.group(1)), 'bright': float(m.group(2)),
                                                    'stops': float(m.group(3)), 'reference': float(r.group(1)) if r else None})
    return out


def report(folder, marks, pins, machine_line):
    by_scene = readings_by_scene(os.path.join(folder, 'game.log'))
    bright_ref = float(pins.get(BRIGHT_KEY, 0.42))
    now_ref = pins.get(MATRIX_KEY)
    rows, medians = [], []
    for key, _, name in SCENES:
        rs = by_scene.get(key, [])
        used = rs[1:]                           # the first can be the takeover's transient
        mark = next((m for m in marks if m['key'] == key), {})
        pic = mark.get('picture')
        clipped = crushed = None
        if pic and os.path.exists(os.path.join(folder, pic)):
            clipped, crushed = extremes(os.path.join(folder, pic))
        extreme = clipped is not None and (clipped > CLIPPED_AT_MOST or crushed > DARK_AT_MOST)
        med = statistics.median(r['stops'] for r in used) if used else None
        if med is not None and not extreme and clipped is not None:
            medians.append(med)
        rows.append(dict(key=key, name=name, readings=rs, used=len(used), median=med, clipped=clipped, crushed=crushed,
                         extreme=extreme))
    out = {'scenes': rows, 'bright_reference': bright_ref, 'proposal_stops': statistics.median(medians) if medians else None}
    with open(os.path.join(folder, 'calibrate.json'), 'w', encoding='utf-8') as f:
        json.dump(out, f, ensure_ascii=False, indent=1)
    lines = ['# 矩阵测光的日光参考标定（%s）' % os.path.basename(folder), '', machine_line, '',
             '两个测光读的是同一个亮部窗口（80–98.3 %），矩阵只是给各格重新加权；两者的参考差多少，就看加权把读数挪了多少。',
             '每个场景丢掉第一条读数（可能还是接管瞬态），其余取中位数；过曝或死黑面积大的场景只列出，不参与建议。', '',
             '| 场景 | 读数（条） | 用了 | 各条相差（档） | 中位数 | 过曝 | 比中位暗 5 档以上 | 参与 |', '|---|---|---|---|---|---|---|---|']
    for r in rows:
        lines.append('| %s | %d | %d | %s | %s | %s | %s | %s |' % (
            r['name'], len(r['readings']), r['used'], ' '.join('%+.2f' % x['stops'] for x in r['readings']) or '—',
            '%+.2f' % r['median'] if r['median'] is not None else '—',
            '%.1f %%' % (100 * r['clipped']) if r['clipped'] is not None else '—',
            '%.1f %%' % (100 * r['crushed']) if r['crushed'] is not None else '—',
            '否（过曝/暗区大）' if r['extreme'] else '否（读数不足）' if r['median'] is None else
            '否（没有截图）' if r['clipped'] is None else '是'))
    if medians:
        med = statistics.median(medians)
        spread = max(medians) - min(medians)
        lines += ['', '参与的场景 %d 个，相差的中位数 **%+.2f 档**，跨场景散布 %.2f 档。' % (len(medians), med, spread), '',
                  '`Daylight reference (bright part)` = %g，**建议 `Daylight reference for the matrix meter` = %.3f**'
                  '（%g / 2^%.2f；现在是 %s）。' % (bright_ref, bright_ref / (2 ** med), bright_ref, med, now_ref), '']
        if len(medians) < 3:
            lines.append('**注意：参与的场景不到 3 个，这个常数只拟合了很少几种光照。**')
        if spread > 1.0:
            lines.append('**注意：散布超过 1 档，这个比值随光照条件变化大，一个常数拟合不了所有场景——各场景单独看。**')
    else:
        lines += ['', '**没有可用的读数，不给建议。**']
    path = os.path.join(folder, 'calibrate.md')
    with open(path, 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')
    print(path)


def main():
    hold = float(arg('--hold', '70'))      # the matrix line comes every 20 s: three or more a scene, the first dropped
    build = arg('--build', '')
    machine_before = load_now()
    session = Session(idle=1800, install='--install' in sys.argv, studio=True, fast=True, native=True,
                      checkout=os.path.abspath(build) if build else None).start()
    pins = {}
    if os.path.exists(PINS):
        with open(PINS, encoding='utf-8') as f:
            pins = json.load(f)
    marks = []
    try:
        with Bot(session=session, name='look_calibrate', caps=['config'], dirty='clean') as bot:  # 2026-11-13 (review): clean first, then the pins
            try:
                for k, v in pins.items():
                    section, key = k.split('|', 1)
                    bot.set(section, key, str(v).lower() if isinstance(v, bool) else str(v))
                bot.set('Eye adaptation', 'Matrix metering', 'true')
                for key, scene, name in SCENES:
                    bot.studio_scene(scene, settle=20)
                    bot.wait(seconds=hold)
                    r = bot.shots(key, shots='default', portraits='', holdeye=0, steady=4)
                    pics = [p for p in r.get('pictures', []) if p.endswith('.png')]
                    marks.append({'key': key, 'name': name, 'picture': pics[0] if pics else None})
                    print(key, 'held', flush=True)
            finally:
                bot.restore()
    finally:
        session.close()
        with open(os.path.join(session.folder, 'calibrate_marks.json'), 'w', encoding='utf-8') as f:
            json.dump(marks, f, ensure_ascii=False, indent=1)
    report(session.folder, marks, pins, load_line(machine_before, load_now()))


if __name__ == '__main__':
    if len(sys.argv) > 2 and sys.argv[1] == 'report':
        folder = os.path.abspath(sys.argv[2])
        marks = []
        try:
            with open(os.path.join(folder, 'calibrate_marks.json'), encoding='utf-8') as fh:
                marks = json.load(fh)
        except (OSError, ValueError):
            marks = [{'key': k, 'name': n, 'picture': k + '_default.png'} for k, _, n in SCENES]
        p = {}
        if os.path.exists(PINS):
            with open(PINS, encoding='utf-8') as fh:
                p = json.load(fh)
        report(folder, marks, p, '（离线重算）')
    else:
        main()
