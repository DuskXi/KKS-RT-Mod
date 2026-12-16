"""H: scenes for the liquid line's offline simulation (the skin line, 2026-11-04). It exports the scene's models, uv and PBR
values (no textures) and hands them to the liquid line, which first reproduces real semen on them in its own simulation and
renders, before Unity takes part. 忍冬 (Vulpisfoglia), no clothes; the shots:
  standing (aibu/0):                horizontal and close: face, nipple, upper breast, lower belly, vulva
                                    45 degrees upwards: face, breast, lower belly, vulva
  open-legged missionary (sonyu/1): a horizontal throw (from where he kneels, level along her body): face, nipple, lower belly,
                                    cleavage, vulva
                                    vertical (from straight above, downwards): face, nipple, lower belly, cleavage, vulva
Per pose one Free H scene, the heroine nude (her accessories stay), settled; then [Skin] Export the scene for the liquid line
(managed/SceneExport.cs: the game writes UserData\kks_rt\scene_export_<time>, scene.json + scene.bin, her meshes baked as posed
that frame), and pictures from the front and the side for reference. Here, from her mesh and bones (scene_export_tools.py): each
target's point on her skin, an emitter whose jet reaches it (its trajectory traced against everything: the first thing it meets
must be the target), the realistic spurt train -> emitters.json; scene.glb; preview.png. Written to --out\<pose>.

    python tools/rtbot/scripts_h/liquid_scenes.py
    python tools/rtbot/scripts_h/liquid_scenes.py --poses missionary --out <notes>/liquid_scenes
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import glob
import os
import shutil
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402
from semen_test import default_heroine, game_folder  # noqa: E402
import scene_export_tools  # noqa: E402

POSES = {
    'standing': dict(pose='aibu/0/kha_f_00', views='cf_j_spine02@1.4@0@5|cf_j_spine02@1.4@-90@5', male=False),
    'missionary': dict(pose='sonyu/1', views='cf_j_spine02@1.4@0@60|cf_j_spine02@1.4@-90@10', male=True),
}


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--poses', nargs='+', choices=list(POSES), default=list(POSES))
    p.add_argument('--heroine', default='')
    p.add_argument('--out', default=kks_paths.notes(r'liquid_scenes'))
    p.add_argument('--tag', default='liquidscenes')
    p.add_argument('--foreground', action='store_true')
    a = p.parse_args()

    game = game_folder()
    heroine = a.heroine or default_heroine(game)
    exports = os.path.join(game, 'UserData', 'kks_rt')
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_' + a.tag)
    session = Session(folder=folder, foreground=a.foreground, idle=300)
    print('liquid scenes:', ' '.join(a.poses), '->', a.out)
    session.start()
    made = {}
    try:
        with HBot(session=session, caps=['config', 'fluids'], name='liquid_scenes') as h:
            for name in a.poses:
                s = POSES[name]
                keys = dict(heroine=heroine, timezone=3, pose=s['pose'], settle=8, outfit=1, nude=True)
                if s['male']:
                    keys['malesilhouette'] = 0.69
                h.hscene('scene_' + name, **keys)
                h.set('Skin', 'Debug view', '0')
                before = set(glob.glob(os.path.join(exports, 'scene_export_*')))
                h.set('Skin', 'Export the scene for the liquid line', 'true')
                h.wait(3)
                new = sorted(set(glob.glob(os.path.join(exports, 'scene_export_*'))) - before)
                r = h.shots('scene_' + name, shots='bodyonly', bodyviews=s['views'], holdeye=True, pershot=1)
                pictures = [x for x in r['pictures'] if x.endswith('.png')]
                if not new:
                    print(name, ': no export written (see the game log)')
                    continue
                made[name] = (new[-1], pictures)
                print(name, ': exported', new[-1])
                h.restore()
    finally:
        session.close()
    for name, (export, pictures) in made.items():
        out = os.path.join(a.out, name)
        if os.path.isdir(out):
            shutil.rmtree(out)
        os.makedirs(out)
        for k, pic in enumerate(pictures):
            src = os.path.join(folder, pic)
            if os.path.exists(src):
                shutil.copyfile(src, os.path.join(out, 'reference_%d.png' % k))
        scene_export_tools.process(export, name, out)
        print(name, '->', out)
    return 0 if made else 1


if __name__ == '__main__':
    sys.exit(main())
