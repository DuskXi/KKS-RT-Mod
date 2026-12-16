"""The video memory taken apart (2026-11-11, Diagnostics/VramCensus): studio scenes loaded one after another, each pictured; on
the last the web controller's metrics read three times (their "vram": the process, the bridge, Unity's own by user) and a
performance dump asked for, its vram.json copied into the session folder. The plugin's web controller on this machine only
(127.0.0.1, its token from the game's log).

    python tools/rtbot/scripts/vram_check.py [--install] [--scenes "a.png|b.png"]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import os
import re
import shutil
import sys
import time
import urllib.request

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

GAME = kks_paths.game()


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def web():
    with open(os.path.join(GAME, 'output_log.txt'), encoding='utf-8', errors='replace') as f:
        found = re.findall(r'Web control: (http://127\.0\.0\.1:\d+)/\?t=([0-9a-fA-F]+)', f.read())
    if not found:
        raise RuntimeError('the web controller is not in the log')
    return found[-1]


def call(base, token, path, body=None):
    data = json.dumps(body).encode('utf-8') if body is not None else None
    request = urllib.request.Request(base + path, data=data, headers={'X-KKSRT-Token': token, 'Content-Type': 'application/json'})
    with urllib.request.urlopen(request, timeout=30) as r:
        return json.loads(r.read().decode('utf-8'))


def main():
    scenes = [s for s in arg('--scenes', 'Official/koikatu_cs0006226.png|ill_ss_sample_00.png|Official/koikatu_cs0003895.png').split('|') if s]
    session = Session(idle=900, install='--install' in sys.argv, studio=True, fast='--fast' in sys.argv).start()
    pictures, report = [], []
    try:
        with Bot(session=session, name='vram_check', caps=['config']) as bot:
            for i, scene in enumerate(scenes):
                bot.studio_scene(scene, settle=20)
                pictures += bot.shots('v%d' % i, shots='default', portraits='', holdeye=1, steady=12)['pictures'][:1]
            base, token = web()
            for k in range(3):
                metrics = call(base, token, '/api/metrics')
                last = metrics[-1] if isinstance(metrics, list) and metrics else metrics
                if isinstance(last, str):
                    last = json.loads(last)
                report.append('metrics %d: %s' % (k, json.dumps(last.get('vram'), ensure_ascii=False)))
                time.sleep(6)
            dumps = os.path.join(GAME, 'BepInEx', 'KKS_RTBridge_dumps')
            before = set(glob.glob(os.path.join(dumps, '*')))
            report.append('dump asked: %s' % json.dumps(call(base, token, '/api/dumps/perf', {'note': 'vram check'}), ensure_ascii=False)[:300])
            for _ in range(60):
                time.sleep(2)
                new = [d for d in glob.glob(os.path.join(dumps, '*')) if d not in before]
                found = [os.path.join(d, 'vram.json') for d in new if os.path.exists(os.path.join(d, 'vram.json'))]
                if found:
                    shutil.copy(found[0], os.path.join(session.folder, 'vram.json'))
                    report.append('dump: ' + found[0])
                    break
            else:
                report.append('dump: no vram.json in 120 s (new: %s)' % [os.path.basename(d) for d in glob.glob(os.path.join(dumps, '*')) if d not in before])
    finally:
        session.close()
    if pictures:
        sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_vram_check.png'), columns=3, width=960)
    print(session.folder)
    for line in report:
        print(line[:2000])


if __name__ == '__main__':
    main()
