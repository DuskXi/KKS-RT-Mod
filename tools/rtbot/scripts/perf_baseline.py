"""M1's baseline (docs/release/性能优化方案.md): every frame's time on fixed scenes, with the bridge and with the game alone
(--vanilla: run_jobs.ps1 -Vanilla sets the bridge and Graphics Port aside). frametimes=<s> in the bot (RtBot.cs) logs one line
per scene: mean, fps, p50 / p95 / p99, frames over 33.3 / 16.7 / 8.3 ms, the characters and scenes. The lines are printed at
the end, from the run's game.log.

    python tools/rtbot/scripts/perf_baseline.py [--install] [--vanilla] [--seconds 20]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))


def main():
    seconds = int(sys.argv[sys.argv.index('--seconds') + 1]) if '--seconds' in sys.argv else 20
    vanilla = '--vanilla' in sys.argv
    # 2026-11-12 (docs/bot/超分默认.md): performance baselines are native, explicitly (the bot's default is DLSS quality);
    # --dlss measures with DLSS quality instead (the frame-time lines and perf CSV say which)
    session = Session(idle=900, install='--install' in sys.argv, vanilla=vanilla, fast='--fast' in sys.argv,
                      native=vanilla or '--dlss' not in sys.argv).start()
    try:
        with Bot(session=session, name='perf_baseline' + ('_vanilla' if vanilla else '')) as bot:
            bot.scene('pb_beach1', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARDS[0], 1)], settle=8, staybefore=4)
            bot.shots('pb_beach1', shots='', portraits='', frametimes=seconds)
            many = [(CARDS[i % len(CARDS)], 1) for i in range(10)]
            bot.scene('pb_beach10', map=4, mapmatch='Beach', door='', cycle='Daytime', member=many, settle=12, staybefore=4)
            bot.shots('pb_beach10', shots='', portraits='', frametimes=seconds)
            bot.leave()
        # the H scene through the H bot (docs/bot_h: H keys only there)
        with HBot(session=session, name='perf_baseline_h' + ('_vanilla' if vanilla else '')) as hbot:
            hbot.job('pb_freeh', mode='freeh', heroine=CARDS[0], shots='', portraits='', settle=10, frametimes=seconds)
    finally:
        session.close()
    log = os.path.join(session.folder, 'game.log')
    lines = []
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            lines = [l.strip() for l in f if 'frametimes [' in l]
    print(session.folder)
    for l in lines:
        print(re.sub(r'^.*?frametimes', 'frametimes', l))


if __name__ == '__main__':
    main()
