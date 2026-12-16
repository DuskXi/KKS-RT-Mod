"""Which part makes the native device hang in the studio? (2026-11-12: since 11-11 16:04 nearly every studio session lost the
D3D12 device mid-run - DXGI device hung, DRED at a DispatchRays right after the scene's acceleration structures were built -
and the bridge built it again, so most pictures looked right.) One session per variant: the switch set, then the scenes that
hung before loaded in turn; the device losses counted in the game log.

    python tools/rtbot/scripts/tdr_bisect.py [--install] --variant none|morphs|skinning|both [--rounds 2]

morphs: [Characters] GPU blend shapes off; skinning: [Characters] GPU skinning off; both: both off; emitters: [Indirect light]
Glowing surfaces as lights off (the three hangs seen sat in dispatches that read the glowing pieces: their power, the indirect
light that samples them); omm: [Performance] Opacity micromaps off; norefit: [Performance] Debug rebuild instead of refit
(every bottom level built anew: trees loosened by refitting across a big pose change?).
Results 2026-11-12 (8 loads each): none 3, morphs 4, skinning 3, both 4, emitters 4, omm 1 / 4.
"""
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

SCENES = ['ill_ss_sample_00.png', 'Official/koikatu_cs0005842.png', 'ill_ss_sample_02.png', 'Official/koikatu_cs0003895.png']


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    variant = arg('--variant', 'none')
    rounds = int(arg('--rounds', '2'))
    # debug1 / debug2: the native bridge's D3D12 debug layer (2: with GPU-based validation) for this session only; its
    # messages go to the game log ("D3D12 ERROR")
    if variant.startswith('debug'):
        os.environ['KKSRT_D3D12_DEBUG'] = variant[-1]
    session = Session(idle=900, install='--install' in sys.argv, studio=True, fast=True).start()
    try:
        with Bot(session=session, name='tdr_bisect_' + variant, caps=['config']) as bot:
            if variant in ('morphs', 'both'):
                bot.set('Characters', 'GPU blend shapes', 'false')
            if variant in ('skinning', 'both'):
                bot.set('Characters', 'GPU skinning', 'false')
            if variant == 'emitters':
                bot.set('Indirect light', 'Glowing surfaces as lights', 'false')
            if variant == 'omm':
                bot.set('Performance', 'Opacity micromaps', 'false')
            if variant == 'norefit':
                bot.set('Performance', 'Debug rebuild instead of refit', 'true')
            if variant == 'noliquid':
                bot.set('Liquid', 'Liquid simulation', 'false')
            for r in range(rounds):
                for i, scene in enumerate(SCENES):
                    bot.studio_scene(scene, settle=12)
                    bot.shots('v%d_%d' % (r, i), shots='default', portraits='')
    finally:
        session.close()
    log = os.path.join(session.folder, 'game.log')
    losses, where, scene = 0, [], ''
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                m = re.search(r'studio scene \(kept\): (.*)$', line)
                if m:
                    scene = m.group(1).strip().replace('\\', '/').split('/')[-1]
                if 'D3D12 device removed' in line:
                    losses += 1
                    where.append(scene)
                if 'DRED:   operations' in line:
                    where.append('   ' + line.strip()[-160:])
                if 'D3D12 ERROR' in line or 'D3D12 debug layer' in line:
                    text = re.sub(r'^.*\] \[native\] ', '', line.strip())
                    if text not in where:
                        where.append('   ' + text[:400])
    print('%s: %d device losses in %d scene loads %s' % (variant, losses, rounds * len(SCENES), session.folder))
    for w in where:
        print('  ' + w)


if __name__ == '__main__':
    main()
