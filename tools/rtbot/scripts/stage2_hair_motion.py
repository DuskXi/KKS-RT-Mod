"""Stage 2, hair in motion (TODO 有深度的发丝: the parallax and the flicker never shot). For 祀 (light green, long) and
安洁莉娜 (brown twin tails), side-lit on the beach by day:
- flicker: a 3 s burst (0.1 s apart, 1920 x 1080) from a fixed view, the drawn strands on and off. The hair's pixels are
  where the two differ; the measure is each pixel's spread over the burst (she breathes and sways in both: the ratio is
  the strands' own flicker);
- parallax: the hair from 0, 15, 30 and 45 degrees round, strands on, to look at for tearing or swimming layers.

    python tools/rtbot/scripts/stage2_hair_motion.py [--install]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import sys

import numpy as np
from PIL import Image

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

FOLDER = kks_paths.card(r'2026-10新增')
CARDS = [('matsuri', os.path.join(FOLDER, '[carrotgeball] 祀 v1.2.png')),
         ('angelina', os.path.join(FOLDER, 'Koikatu_F_20260222124051149_安洁莉娜.png'))]
STRANDS = ('Unified lighting', 'Hair strands (drawn on block hair)')
YAWS = (0, 15, 30, 45)


def load(path, size=None):
    im = Image.open(path).convert('RGB')
    if size:
        im = im.resize(size, Image.BILINEAR)
    return np.asarray(im, np.float32) @ np.array([0.2126, 0.7152, 0.0722], np.float32)


def spread(frames, mask):
    stack = np.stack(frames)
    s = stack.std(axis=0)
    return float(s[mask].mean()) if mask.any() else 0.0, float(s[~mask].mean())


def main():
    session = Session(idle=300, install='--install' in sys.argv).start()
    names = {}
    try:
        with Bot(session=session, caps=['config'], name='stage2_hair_motion') as bot:
            bot.scene('hm', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARDS[0][1], 4)], settle=6, staybefore=4,
                      facelight=60)
            for i, (name, card) in enumerate(CARDS):
                if i:
                    bot.member(0, card, outfit=4)
                loc = bot.locate()
                views = '|'.join(Bot.view('hair%d' % y, loc['eyes'], loc['front'], 0.75, y, 0.06) for y in YAWS)
                for on in ('1', '0'):
                    bot.set(*STRANDS, value=on)
                    job = 'hm_%s_s%s' % (name, on)
                    bot.shots(job, shots='bodyonly', bodyviews='', portraits='', views=views, burst='hair30',
                              bursttimes='0-3/0.1', burstsize='1920x1080', steady=10)
                    names[(name, on)] = job
            bot.restore()
            bot.leave()
    finally:
        session.close()
    folder = session.folder
    for name, _ in CARDS:
        on, off = names[(name, '1')], names[(name, '0')]
        still_on = load(os.path.join(folder, on + '_view_hair30.png'), (1920, 1080))
        still_off = load(os.path.join(folder, off + '_view_hair30.png'), (1920, 1080))
        mask = np.abs(still_on - still_off) > 4.0
        result = {}
        for tag, job in (('on', on), ('off', off)):
            frames = [load(p) for p in sorted(glob.glob(os.path.join(folder, job + '_view_hair30_burst_*.png')))]
            result[tag] = spread(frames, mask) + (len(frames),)
        print('%-9s hair %.1f %% of the picture; spread over the burst (0-255): strands on %.2f (elsewhere %.2f, %d frames), '
              'off %.2f (elsewhere %.2f, %d frames); on / off %.2f' % (
                  name, 100 * mask.mean(), result['on'][0], result['on'][1], result['on'][2], result['off'][0], result['off'][1],
                  result['off'][2], result['on'][0] / max(result['off'][0], 1e-6)))
        sheet([os.path.join(folder, '%s_view_hair%d.png' % (on, y)) for y in YAWS], os.path.join(folder, '_%s_parallax.png' % name),
              columns=4, width=480)
    print(folder)


if __name__ == '__main__':
    main()
