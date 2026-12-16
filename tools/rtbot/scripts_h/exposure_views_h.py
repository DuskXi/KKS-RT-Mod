"""How far the exposure moves with the framing and the camera's direction in the H room (a live test, 2026-12-15:
lying and filling the picture she comes out too bright; turning the camera swings the exposure): Vulpisfoglia lying on her
back in the bikini (aibu/1/kha_f_01), no male, no fluids; from above at four distances (the room down to her filling the
picture) and from the side looking at each wall; the eye left to adapt at each view. Per picture: the exposure, the eye's
stops, the light on her (lux), the picture's mean and its clipped share.

    python tools/rtbot/scripts_h/exposure_views_h.py [--tag e1] [--zones 1 3] [--install] [--set 'Section|Key|value' ...]
"""
import argparse
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'scripts'))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from semen_test import default_heroine, game_folder  # noqa: E402

LYING = 'aibu/1/kha_f_01'
VIEWS = (
    # name, bone@distance@azimuth@elevation
    ('above_2.4', 'cf_j_spine03@2.4@0@70'), ('above_1.3', 'cf_j_spine03@1.3@1@70'), ('above_0.8', 'cf_j_spine03@0.8@2@70'),
    ('above_0.5', 'cf_j_spine03@0.5@3@70'),
    ('side_0', 'cf_j_spine03@1.5@0@20'), ('side_90', 'cf_j_spine03@1.5@90@20'), ('side_180', 'cf_j_spine03@1.5@180@20'),
    ('side_270', 'cf_j_spine03@1.5@270@20'),
)


def picture_stats(path):
    from PIL import Image
    im = Image.open(path).convert('RGB').resize((320, 180))
    px = list(im.getdata())
    lum = [0.2126 * r + 0.7152 * g + 0.0722 * b for r, g, b in px]
    return sum(lum) / len(lum) / 255.0, sum(1 for r, g, b in px if max(r, g, b) >= 250) / float(len(px))


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--zones', type=int, nargs='+', default=[1, 3], help='timezones: 0 morning, 1 noon, 2 evening, 3 night')
    p.add_argument('--tag', default='e1')
    p.add_argument('--install', action='store_true')
    p.add_argument('--as-user', help="a kks.rtbridge.cfg whose picture settings the run takes (the user's)")
    p.add_argument('--set', nargs='*', default=[], help="settings put first, each 'Section|Key|value[|back]'")
    a = p.parse_args()
    sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'scripts'))
    session = Session(idle=900, install=a.install, load='light', any_copy=True, fast=True).start()
    rows = []
    try:
        with HBot(session=session, caps=['config'], name='exposure_views') as h:
            if a.as_user:  # the picture settings of the user's own config (whole_frame_ab reads --as-user from sys.argv)
                sys.argv = ['x', '--as-user', a.as_user]
                from whole_frame_ab import as_user
                as_user(h)
            for item in a.set:
                h.set(*item.split('|')[:3])
            for zone in a.zones:
                job = 'ev_%s_z%d' % (a.tag, zone)
                h.hscene(job, heroine=default_heroine(game_folder()), timezone=zone, pose=LYING, outfit=1, nude=False, settle=8)
                info = h.pose(LYING)
                state = info.get('state') if isinstance(info, dict) else None
                if state:
                    h.motion('%s@0' % state)
                h.shots(job + '_warm', shots='bodyonly', portraits='', bodyviews=VIEWS[0][1], pershot=1)
                for name, view in VIEWS:
                    try:
                        shot = h.shots('%s_%s' % (job, name), shots='bodyonly', portraits='', bodyviews=view, steady=8, settle=4, pershot=1)['pictures'][0]
                        path = os.path.join(session.folder, os.path.basename(shot))
                        d = json.load(open(path[:-4] + '.json', encoding='utf-8'))
                        st = d.get('stats', {}).get('KKS_RTBridge', {})
                        mean, clipped = picture_stats(path)
                        rows.append((zone, name, d.get('exposure'), st.get('eyeEv'), st.get('eyeTargetEv'), st.get('incidentLux'), mean, clipped))
                        print('zone %d %-10s exposure %.4g eye %s target %s incident %s lx mean %.3f clipped %.1f %% place %s frame %s' % (
                            zone, name, d.get('exposure') or 0, st.get('eyeEv'), st.get('eyeTargetEv'), st.get('incidentLux'), mean, clipped * 100,
                            st.get('placeLight'), st.get('eyeAverage')), flush=True)
                    except Exception as ex:
                        print('zone', zone, name, 'failed', str(ex)[:250], flush=True)
            for item in a.set:  # 'Section|Key|value|back': put back at the end
                parts = item.split('|')
                if len(parts) > 3:
                    h.set(parts[0], parts[1], parts[3])
    finally:
        session.close()
    import math
    for zone in a.zones:
        ev = [math.log(r[2], 2) for r in rows if r[0] == zone and r[2]]
        if ev:
            print('zone %d: the exposure over %d views spans %.2f stops' % (zone, len(ev), max(ev) - min(ev)))
    print(session.folder)


if __name__ == '__main__':
    main()
