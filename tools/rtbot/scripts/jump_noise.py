"""A character moved at once (the skin line's position change in H: a ring of grain on the tatami round her for about a
frame, RT2 burst 20261103_174710 0.31 - 0.35 s; TODO 阶段 2), without H: 祀 standing in the minshuku's room at night, a
background burst (0.04 s apart), and in it she is moved 0.6 m sideways. The floor she uncovered is where the frame just
before the move and the last frame differ; its grain (kksbot.checks.grain on that region) frame by frame from the move.

    python tools/rtbot/scripts/jump_noise.py [--install] [--day]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys
import time

import numpy as np
from PIL import Image

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import record, sheet  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\[carrotgeball] 祀 v1.2.png')
LUMA = np.array([0.2126, 0.7152, 0.0722], np.float32)
KERNEL = ((0, 0, 1), (0, 1, -2), (0, 2, 1), (1, 0, -2), (1, 1, 4), (1, 2, -2), (2, 0, 1), (2, 1, -2), (2, 2, 1))


def lum(path):
    return np.asarray(Image.open(path).convert('RGB'), np.float32) @ LUMA


def noise_map(l):
    h, w = l.shape
    out = np.zeros((h - 2, w - 2), np.float32)
    for dy, dx, k in KERNEL:
        out += k * l[dy:dy + h - 2, dx:dx + w - 2]
    return np.abs(out) * np.sqrt(np.pi / 2) / 6  # Immerkaer: a pixel's share of the noise's sigma


def main():
    cycle = 'Daytime' if '--day' in sys.argv else 'Night'
    session = Session(idle=300, install='--install' in sys.argv).start()
    try:
        with Bot(session=session, name='jump_noise') as bot:
            bot.scene('jn', map=18, mapmatch='', door='', cycle=cycle, member=[(CARD, 4)], settle=6, staybefore=0)
            # (where she stands in the room changes from load to load: a view a wall blocks is skipped; the burst is shot from
            # the camera as the last view taken left it)
            shot = bot.shots('jn_before', shots='group', groupviews='front|back|left|right', portraits='', steady=15)['pictures'][-1]
            # sideways in the picture: along the camera's right (Unity: up x forward)
            fx, _, fz = record(os.path.join(session.folder, shot))['camera']['forward']
            norm = max((fx * fx + fz * fz) ** 0.5, 1e-6)
            start = bot.burst_start('jn', times='0-1.6/0.04', size='1280x720')
            time.sleep(0.4)
            moved = bot.move(0, dx=0.6 * fz / norm, dz=-0.6 * fx / norm)
            print('burst from frame', start['frame'], '- moved at frame', moved['frame'])
            done = bot.burst_wait()
            bot.leave()
    finally:
        session.close()
    folder = session.folder
    with open(os.path.join(folder, done['record']), encoding='utf-8') as f:
        frames = json.load(f)['frames']
    # the move is made in a frame's update: that frame is drawn with her moved already
    after = [i for i, fr in enumerate(frames) if fr['frame'] >= moved['frame']]
    if not after or after[0] == 0:
        print('the move fell outside the burst')
        return 1
    first = after[0]
    before = lum(os.path.join(folder, frames[first - 1]['picture']))
    last = lum(os.path.join(folder, frames[-1]['picture']))
    # uncovered: she was there before and is not at the end (bright change both ways), the floor's own shading aside
    uncovered = (np.abs(before - last) > 12.0)[1:-1, 1:-1]
    still = ~(np.abs(before - last) > 2.0)[1:-1, 1:-1]
    settled = noise_map(last)
    base = float(settled[uncovered].mean())
    print('%s: uncovered %.1f %% of the picture; its grain at the end %.2f (the untouched picture %.2f)' % (
        cycle, 100 * uncovered.mean(), base, float(settled[still].mean())))
    rows = []
    for i in range(first - 1, min(len(frames), first + 12)):
        g = noise_map(lum(os.path.join(folder, frames[i]['picture'])))
        rows.append(i)
        print('  frame %+d (%s, %.2f s): grain uncovered %.2f (x%.2f of settled), untouched %.2f' % (
            frames[i]['frame'] - moved['frame'], frames[i]['picture'][-10:-4], frames[i]['gameTime'], float(g[uncovered].mean()),
            float(g[uncovered].mean()) / max(base, 1e-6), float(g[still].mean())))
    sheet([os.path.join(folder, frames[i]['picture']) for i in rows[:8]], os.path.join(folder, '_jump.png'), columns=4, width=480)
    print(folder)
    return 0


if __name__ == '__main__':
    sys.exit(main())
