"""VRAM line, 2026-11-14 (the question: DLSS lowers the resolution and turns MSAA off, so it should lower the pressure). Two game
sessions back to back, the same 17 characters on MinsyukuOutside: native 4K with MSAA 8x, then the test copy's own super
resolution (DLSS Quality, or FSR at the same tier when DLSS is unavailable: inside 2560x1440, no MSAA). Each: 60 s settled,
frame times for 15 s, a census. Run beside tools/vram/gpu_by_process.ps1 for Windows' own per-process video memory (the DXGI
columns read low). Printed per session: the upscale column, private bytes, working set, the census's render textures and its
camera targets, the bridge's own memory, the trace's GPU time and the frame-time line.

    python tools/vram/upscale_memory_check.py --install
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import csv
import glob
import os
import re
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))


def run(native, install):
    session = Session(idle=1800, install=install, native=native).start()
    try:
        with Bot(session=session, name='upscale_memory_' + ('native' if native else 'sr'), caps=['config']) as bot:
            for key, value in (('Record performance', 'true'), ('Texture census interval (s)', '20'), ('Render texture ledger', 'true')):
                bot.set('Performance', key, value)
            members = [(CARDS[(1 + i) % len(CARDS)], 4) for i in range(17)]
            bot.scene('upscale_memory', member=members, settle=12, staybefore=4, mapmatch='MinsyukuOutside', cycle='Daytime',
                      spawn='1.61,0,-62.27', door='19|18')
            bot.wait(60)
            bot.shots('frames', shots='group', groupviews='front', portraits='', steady=5, frametimes=15)
            bot.wait(25)
            bot.restore()
    finally:
        session.close()
    return session.folder


def summary(folder, label):
    print('\n== %s: %s' % (label, folder))
    with open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace') as f:
        lines = [l.rstrip() for l in f]
    for l in [l for l in lines if 'RT ledger (' in l][-1:]:
        print(re.sub(r'\[Info   :KKS RT Bridge \(test\)\] ', '', l)[:330])
    for l in lines:
        if 'frametimes [' in l:
            print(l[l.index('frametimes ['):][:260])
    census = [l for l in lines if 'texture census' in l]
    if census:
        m = re.search(r'Unity \(camera\) (\d+)x (\d+) MB', census[-1])
        print('camera targets: %s' % (('%s of them, %s MB' % m.groups()) if m else 'not in the census line'))
    files = sorted(glob.glob(kks_paths.game(r'BepInEx\KKS_RTBridge_perf\perf_*.csv')), key=os.path.getmtime)
    if files:
        rows = [r for r in csv.DictReader(open(files[-1], encoding='utf-8-sig')) if r['scene'].endswith('MinsyukuOutside')]
        rows = rows[-30:]
        if rows:
            def med(c):
                v = sorted(float(r[c]) for r in rows if r.get(c) not in (None, ''))
                return v[len(v) // 2] if v else float('nan')
            print('last 30 rows on the map: upscale %s | private %.0f MB, working set %.0f MB | bridge %.0f MB | rt gpu %.1f ms | '
                  'dxgi used %.0f MB (low, see the Windows counter) | perf %s'
                  % (rows[-1].get('upscale'), med('process_private_mb'), med('process_working_set_mb'), med('bridge_vram_mb'),
                     med('rt_gpu_ms'), med('vram_used_mb'), os.path.basename(files[-1])))


def main():
    install = '--install' in sys.argv
    a = run(True, install)
    b = run(False, install)
    summary(a, 'native 4K, MSAA 8x')
    summary(b, "the test copy's super resolution")


if __name__ == '__main__':
    main()
