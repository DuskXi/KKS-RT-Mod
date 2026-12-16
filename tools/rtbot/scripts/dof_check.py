"""Super resolution against the game's depth of field (2026-11-13: with DLSS / FSR on, near and far looked as if a depth of field were forced on).
The main camera's effects listed (camera_effects.json); then one street scene, one camera, four pictures: super resolution off /
DLSS quality x every depth-of-field effect on the camera (components and the post-processing stack's) as it is / off. Sharpness
(mean gradient) in three bands - the top (far), the middle (the character), the bottom (near) - against native with the depth of
field off. If DLSS without the depth of field comes close to native and with it does not, the depth of field is what blurs.

    python tools/rtbot/scripts/dof_check.py [--install] [--upscale Dlss]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys

import numpy as np
from PIL import Image

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session, bot_kwargs, describe_upscale  # noqa: E402
from kksbot.sheets import record, sheet  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
VIEW = 'cf_j_spine01@3.6@-30@4'


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def bands(path):
    a = np.asarray(Image.open(path).convert('L')).astype(np.float64)
    gx = np.zeros_like(a)
    gy = np.zeros_like(a)
    gx[:, 1:-1] = (a[:, 2:] - a[:, :-2]) / 2
    gy[1:-1, :] = (a[2:, :] - a[:-2, :]) / 2
    g = np.hypot(gx, gy)
    h = g.shape[0]
    return {'far': float(g[: h // 4].mean()), 'middle': float(g[3 * h // 8: 5 * h // 8].mean()), 'near': float(g[3 * h // 4:].mean()),
            'all': float(g.mean())}


def main():
    upscale = arg('--upscale', 'Dlss')
    session = Session(idle=900, install='--install' in sys.argv, native=True).start()
    shots, effects = {}, None
    try:
        with Bot(session=session, name='dof_check', caps=['config'], **bot_kwargs()) as bot:
            bot.scene('dof', member=[(CARD, 1)], settle=8, map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18',
                      cycle='Daytime')
            effects = bot.camera_effects()
            with open(os.path.join(session.folder, 'camera_effects.json'), 'w', encoding='utf-8') as f:
                json.dump(effects, f, ensure_ascii=False, indent=1)
            # every depth-of-field kind on the camera (a test: by the type's name)
            dof = sorted({c['type'] for c in effects['components'] if 'DepthOfField' in c['type']} |
                         {s['type'] for s in effects['stack'] if 'DepthOfField' in s['type']})
            print('depth of field effects:', dof or 'none')
            for sr in ('Off', upscale):
                bot.set('Performance', 'Super resolution', sr)
                for keep in (True, False):
                    if not keep:
                        for t in dof:
                            bot.camera_effect(t, False)
                    name = 'dof_%s_%s' % (sr.lower(), 'as_is' if keep else 'off')
                    r = bot.shots(name, shots='bodyonly', bodyviews=VIEW, portraits='', steady=12)
                    shots[name] = r['pictures'][0] if r.get('pictures') else None
                    bot.restore()  # the effects as they were (and the setting back), then the mode again
                    bot.set('Performance', 'Super resolution', sr)
    finally:
        session.close()
    out = {'folder': session.folder, 'effects': effects, 'shots': {}}
    base = bands(os.path.join(session.folder, shots['dof_off_off'])) if shots.get('dof_off_off') else None
    print(session.folder)
    print('%-18s %8s %8s %8s %8s   %s' % ('shot', 'far', 'middle', 'near', 'all', 'ran'))
    for name, pic in shots.items():
        if not pic:
            continue
        p = os.path.join(session.folder, pic)
        b = bands(p)
        rel = {k: round(v / base[k], 3) for k, v in b.items()} if base else {}
        out['shots'][name] = {'bands': b, 'vs_native_without_dof': rel, 'superResolution': describe_upscale(record(p).get('superResolution'))}
        print('%-18s %8s %8s %8s %8s   %s' % (name, rel.get('far'), rel.get('middle'), rel.get('near'), rel.get('all'),
                                             out['shots'][name]['superResolution']))
    with open(os.path.join(session.folder, 'dof.json'), 'w', encoding='utf-8') as f:
        json.dump(out, f, ensure_ascii=False, indent=1)
    pics = [os.path.join(session.folder, shots[n]) for n in shots if shots[n]]
    sheet(pics, os.path.join(session.folder, '_dof.png'), columns=2, width=1280, labels=[n for n in shots if shots[n]])
    return 0


if __name__ == '__main__':
    sys.exit(main())
