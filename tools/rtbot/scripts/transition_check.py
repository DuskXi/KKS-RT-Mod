"""Map changes as the player meets them, the eye and the white balance old against new (2026-11-14, a live test:
25 s of white leaving the night H room for the daytime minshuku street, black stepping into rooms, white stepping out,
pink / purple / lavender casts; docs/release/测光_矩阵与曲线.md part six). Photoreal style (frozen, so this
is its A/B before a merge).

One session, two arms back to back: old ([Eye adaptation] New map: set at once until settled, White balance along the
colour temperature line and Photoreal camera: reflected meter by the matrix all off) and new (all on). Each arm walks the live test's route of 11-14 (Bot.gomap: the
game's map change, as through a door), starting in the minshuku room at night and reloading it by day (the night's
exposure carried into the day, as the H room's was). Every change is recorded on screen as the player sees it
(Bot.record_start: every 0.25 s of real time, through the load), and a full picture is taken 7 s after arrival.

The report, per change and arm: how long the screen was unreadable (mean L* above 88 or below 8, or more than 60 % of it
clipped white or black) from the change's start, how long the load took, the colour of the picture 7 s after (mean a*,
b* of its mid tones), and a sheet of the recording (a frame a second, old above new).

    python tools/rtbot/scripts/transition_check.py [--install] [--build <checkout>] [--card <file under chara/female>]
        [--route a,b,...] [--after 7]
    python tools/rtbot/scripts/transition_check.py report <session folder>
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.machine import load_line, load_now  # noqa: E402

CHARA = kks_paths.card()
PINS = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'pins', 'picture_defaults.json')
SWITCHES = [('Eye adaptation', 'New map: set at once until settled'), ('Eye adaptation', 'White balance along the colour temperature line'),
            ('Eye adaptation', 'Photoreal camera: reflected meter by the matrix')]
# the live test's route on 11-14 (perf_20261114_060814.csv), after the room by night and by day
ROUTE = ['MinsyukuOutside', 'HotelOutside', 'HotelLobby', 'HotelOutside', 'Beach', 'LightHouse', 'Ishigaki', 'Forest',
         'AquariumOutside', 'GassyukuOutside', 'HotelOutside', 'Harbor', 'Omiyageya', 'Harbor', 'MinsyukuOutside',
         'MinsyukuLobby', 'MinsyukuOutside']


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    card = os.path.join(CHARA, arg('--card', r'2026-10新增\Vulpisfoglia.png'))
    build = arg('--build', '')
    route = [r for r in (arg('--route') or '').split(',') if r] or ROUTE
    after = float(arg('--after', '7'))
    machine_before = load_now()
    session = Session(idle=2400, install='--install' in sys.argv, native=True,
                      checkout=os.path.abspath(build) if build else None).start()
    pins = {}
    if os.path.exists(PINS):
        with open(PINS, encoding='utf-8') as f:
            pins = json.load(f)
    steps = []
    try:
        with Bot(session=session, name='transition_check', caps=['config'], dirty='clean') as bot:
            try:
                for k, v in pins.items():
                    section, key = k.split('|', 1)
                    bot.set(section, key, str(v).lower() if isinstance(v, bool) else str(v))
                bot.set('Style', 'Rendering style', 'Photoreal')
                for arm in ('old', 'new'):
                    for section, key in SWITCHES:
                        bot.set(section, key, 'true' if arm == 'new' else 'false')
                    bot.scene('tc_%s_room' % arm, member=[(card, 1)], settle=10, staybefore=2, mapmatch='MinsyukuMyroom', cycle='Night')
                    walk = [('room_day', 'cycle', 'Daytime')] + [('%02d_%s' % (i + 1, m), 'gomap', m) for i, m in enumerate(route)]
                    for step, how, where in walk:
                        tag = 'tc_%s_%s' % (arm, step)
                        bot.record_start(tag, seconds=180, every=0.25)
                        try:
                            r = bot.cycle(where, settle=0) if how == 'cycle' else bot.gomap(mapmatch=where, settle=0)
                        except Exception as e:     # a map the save cannot reach: noted, the walk goes on
                            r = {'error': str(e)}
                        bot.wait(seconds=after)
                        rec = bot.record_wait(stop=True)
                        shot = bot.shots(tag + '_after', shots='default', portraits='', holdeye=0, steady=0)
                        pics = [p for p in shot.get('pictures', []) if p.endswith('.png')]
                        steps.append(dict(arm=arm, step=step, to=where, result=r, record=rec.get('record'),
                                          picture=pics[0] if pics else None))
                        print(arm, step, r, flush=True)
                    bot.leave()
            finally:
                bot.restore()
    finally:
        session.close()
        with open(os.path.join(session.folder, 'transition_steps.json'), 'w', encoding='utf-8') as f:
            json.dump(steps, f, ensure_ascii=False, indent=1)
    report(session.folder, load_line(machine_before, load_now()))


def lab(path):
    import numpy as np
    from PIL import Image
    a = np.asarray(Image.open(path).convert('RGB')).astype(np.float64) / 255.0
    lin = np.where(a <= 0.04045, a / 12.92, ((a + 0.055) / 1.055) ** 2.4)
    X = lin @ np.array([0.4124, 0.3576, 0.1805]) / 0.95047   # (a first version took the matrix's columns: a* came out -55)
    Y = lin @ np.array([0.2126, 0.7152, 0.0722])
    Z = lin @ np.array([0.0193, 0.1192, 0.9505]) / 1.08883

    def f(t):
        return np.where(t > 0.008856, np.cbrt(t), 7.787 * t + 16 / 116)
    L = 116 * f(Y) - 16
    return a, L, 500 * (f(X) - f(Y)), 200 * (f(Y) - f(Z))


def frame_stats(path):
    a, L, _, _ = lab(path)
    return dict(L=float(L.mean()), white=float((a.min(axis=2) >= 0.97).mean()), black=float((L < 5).mean()))


def unreadable(st):
    return st['L'] > 88 or st['L'] < 8 or st['white'] > 0.6 or st['black'] > 0.6


def colour(path):
    _, L, A, B = lab(path)
    mid = (L > 20) & (L < 90)
    return (float(A[mid].mean()), float(B[mid].mean())) if mid.any() else (0.0, 0.0)


def report(folder, machine_line):
    from PIL import Image, ImageDraw
    with open(os.path.join(folder, 'transition_steps.json'), encoding='utf-8') as f:
        steps = json.load(f)
    rows = {}
    for s in steps:
        rec = []
        try:
            with open(os.path.join(folder, s['record']), encoding='utf-8') as f:
                rec = json.load(f).get('frames', [])
        except (OSError, ValueError, TypeError):
            pass
        frames = []
        for fr in rec:
            p = os.path.join(folder, fr['file'])
            if os.path.exists(p):
                frames.append(dict(fr, **frame_stats(p)))
        # unreadable after the game's own load and fade (its fade is white and covers the load; ours starts after it)
        loading = [fr['t'] for fr in frames if fr.get('loading')]
        loaded_at = max(loading) if loading else 0.0
        bad, worst = 0.0, 0.0
        for i, fr in enumerate(frames):
            if fr['t'] <= loaded_at or fr.get('loading'):
                continue
            if unreadable(fr):
                nxt = frames[i + 1]['t'] if i + 1 < len(frames) else fr['t'] + 0.25
                bad += nxt - fr['t']
                worst = max(worst, abs(fr['L'] - 50.0))
        col = colour(os.path.join(folder, s['picture'])) if s.get('picture') and os.path.exists(os.path.join(folder, s['picture'])) else None
        rows[(s['arm'], s['step'])] = dict(s, frames=frames, bad=bad, load=(max(loading) - min(loading)) if loading else 0.0, colour=col)
    order = []
    for s in steps:
        if s['step'] not in [o[0] for o in order]:
            order.append((s['step'], s['to']))
    lines = ['# 换图时看得清吗：旧 / 新（拟真，%s）' % os.path.basename(folder), '', machine_line, '',
             '「看不清」= 录屏里整幅平均 L* 高于 88 或低于 8，或超过 60 % 是纯白 / 纯黑，从游戏自己的加载和淡入（白色）结束后算起的秒数（每 0.25 s 一帧）。'
             '颜色 = 到达 7 s 后整幅中间调的平均 a*、b*（正 a* 偏品红，负 a* 偏绿；正 b* 偏黄，负 b* 偏蓝）。', '',
             '| 换到 | 旧：看不清 / 加载 / a* b* | 新：看不清 / 加载 / a* b* |', '|---|---|---|']
    totals = {'old': 0.0, 'new': 0.0}

    def cell(r):
        if not r:
            return '—'
        if r['result'] and 'error' in r['result']:
            return '（%s）' % r['result']['error'][:40]
        totals[r['arm']] += r['bad']
        c = '%+.1f %+.1f' % r['colour'] if r['colour'] else '—'
        return '%.1f s / %.1f s / %s' % (r['bad'], r['load'], c)
    for step, to in order:
        lines.append('| %s | %s | %s |' % (step, cell(rows.get(('old', step))), cell(rows.get(('new', step)))))
    lines += ['', '合计看不清：旧 %.1f s，新 %.1f s。' % (totals['old'], totals['new'])]
    with open(os.path.join(folder, 'transition_check.md'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')
    # a sheet per change: a frame a second, old above new
    w, h = 192, 108
    for step, to in order:
        o, n = rows.get(('old', step)), rows.get(('new', step))
        if not (o or n):
            continue
        cols = 0
        picks = {}
        for arm, r in (('old', o), ('new', n)):
            if not r:
                continue
            chosen, nextt = [], 0.0
            for fr in r['frames']:
                if fr['t'] >= nextt:
                    chosen.append(fr)
                    nextt = fr['t'] + 1.0
            picks[arm] = chosen
            cols = max(cols, len(chosen))
        if not cols:
            continue
        sheet = Image.new('RGB', (cols * (w + 2) + 40, 2 * (h + 16) + 6), (20, 20, 20))
        d = ImageDraw.Draw(sheet)
        for j, arm in enumerate(('old', 'new')):
            d.text((2, j * (h + 16) + 40), arm, fill=(255, 255, 0))
            for i, fr in enumerate(picks.get(arm, [])):
                im = Image.open(os.path.join(folder, fr['file'])).convert('RGB').resize((w, h))
                x, y = 40 + i * (w + 2), j * (h + 16) + 14
                sheet.paste(im, (x, y))
                d.text((x + 2, y - 12), '%.0fs%s' % (fr['t'], ' L' if fr.get('loading') else ''), fill=(200, 200, 200))
        sheet.save(os.path.join(folder, 'transition_%s.jpg' % step), quality=80)
    print(os.path.join(folder, 'transition_check.md'))


if __name__ == '__main__':
    if len(sys.argv) > 2 and sys.argv[1] == 'report':
        report(os.path.abspath(sys.argv[2]), '（离线重算）')
    else:
        main()
