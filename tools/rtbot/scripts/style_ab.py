"""The second shader (docs/release/写实风格.md): the same view in the anime and the realistic style ("Style|Rendering style"),
the eye let settle each time. Studio scenes by default; --main for the main game's M1 places.

    python tools/rtbot/scripts/style_ab.py [--install] [--main] [--timing 8] [--settle 12] [--cycles Daytime,Night] [--scenes "Official/koikatu_cs0006226.png|..."]

--timing <s> (main game): after the pictures, each place loaded once more as a job and the bridge's GPU time measured there
for <s> seconds in each style (timingsweep: the median of every frame, per pass; the realistic style traces reflections on
every surface), the lines from the game's log printed.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import record, sheet  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
MAIN = [
    ('pool', dict(map=0, mapmatch='HotelOutside', spawn='-53.95,0,-74.61', place='water', door='', cycle='Daytime'), 1, 4),
    ('beach', dict(map=4, mapmatch='Beach', door='', cycle='Daytime'), 3, 1),
    ('minshuku', dict(map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18', cycle='Daytime'), 3, 4),
]


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def both(bot, tag, pictures, **shot):
    # a picture thrown away first, the eye not held: the camera at its shot and the eye adapted there. holdeye locks the eye
    # where the camera is when the command starts: the first style's picture was metered at the game's own view (the main
    # line, 2026-11-12: the pool's anime side 0.36 against 0.94 at the shot)
    bot.shots('%s_warmup' % tag, portraits='', holdeye=0, steady=12, **shot)
    for style in ('Anime', 'Realistic'):
        bot.set('Style', 'Rendering style', style)
        pictures += bot.shots('%s_%s' % (tag, style.lower()), portraits='', holdeye=1, steady=12, **shot)['pictures'][:1]


def main():
    main_game = '--main' in sys.argv
    session = Session(idle=900, install='--install' in sys.argv, studio=not main_game).start()
    pictures = []
    try:
        with Bot(session=session, name='style_ab', caps=['config']) as bot:
            if main_game:
                cycles = [c for c in arg('--cycles', '').split(',') if c]
                for name, place, count, outfit in [(n + ('_' + c.lower() if c else ''), dict(p, cycle=c or p['cycle']), k, o)
                                                   for c in (cycles or ['']) for n, p, k, o in MAIN]:
                    members = [(CARDS[(1 + i) % len(CARDS)], outfit) for i in range(count)]
                    # --settle: after the merges of 2026-11-11 a place's first seconds ran at about 0.5 fps (the skin's maps, the
                    # takeover): 12 s left the first picture before the rays had caught up (the beach's anime side dark, no shadows)
                    bot.scene('st_' + name, member=members, settle=int(arg('--settle', '12')), staybefore=4, **place)
                    both(bot, name, pictures, shots='group', groupviews='front')
            else:
                scenes = [s for s in arg('--scenes', 'Official/koikatu_cs0006226.png|ill_ss_sample_00.png|Official/koikatu_cs0003895.png').split('|') if s]
                for i, scene in enumerate(scenes):
                    bot.studio_scene(scene, settle=20)
                    both(bot, 's%d' % i, pictures, shots='default')
            bot.set('Style', 'Rendering style', 'Anime')
            if main_game:
                bot.leave()
                timing = float(arg('--timing', '0'))
                if timing > 0:
                    for name, place, count, outfit in MAIN:
                        members = [(CARDS[(1 + i) % len(CARDS)], outfit) for i in range(count)]
                        bot.job('tm_' + name, mode='action', member=members, settle=12, staybefore=4, shots='group', groupviews='front', portraits='',
                                timing=timing, timingsweep='Style|Rendering style|Anime|Realistic', **place)
    finally:
        session.close()
    paths = [os.path.join(session.folder, p) for p in pictures]
    for p in paths:
        r = record(p)
        # the ray tracing's GPU time of the frame (the realistic side traces reflections on every surface: its cost)
        print(os.path.basename(p), 'exposure', r.get('exposure'), 'rayTracingGpuMs', (r.get('stats') or {}).get('KKS_RTBridge', {}).get('rayTracingGpuMs'))
    sheet(paths, os.path.join(session.folder, '_style_ab.png'), columns=2, width=960)
    for log in ('game.log', 'run.log'):
        path = os.path.join(session.folder, log)
        if os.path.exists(path):
            with open(path, encoding='utf-8', errors='replace') as f:
                for line in f:
                    if 'timing [' in line:
                        print(line.rstrip())
    print(session.folder)


if __name__ == '__main__':
    main()
