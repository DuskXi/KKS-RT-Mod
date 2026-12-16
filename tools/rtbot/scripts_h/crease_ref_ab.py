"""The skin's crease inter-reflection against the reference path tracer (the review of 2026-11-13: the pre-pass's
1 / (1 - (rho F)^2) on the light around may count twice with the Forward pass's multi-bounce occlusion (KKSU_SkinMultiBounce,
Jimenez et al. 2016), and the cleft nearly black in skin debug view 1 is still unexplained). The vulva near and the breast's
underside, lying on her back in the H room by day, the motion held still, the eye's adaptation and the air off so every
picture has the same exposure; at each view in turn:
    hybrid with [Skin] Skin inter-reflection in creases false | true, and with the skin's scattering off (the series then has
    nothing to act on: the light around and its occlusion only); skin debug view 1 (the scattered light alone, as on white skin)
    with the series false | true; the reference path tracer with 1 and with 5 bounces (the rays' own materials: no normal maps,
    no scattering, no toon shading), 40 s each.
The crease against the open skin beside it, in each, says which of the hybrid's comes nearer the reference.

    python tools/rtbot/scripts_h/crease_ref_ab.py [--tag r1] [--cards meaty roastie] [--no-install]
"""
import argparse
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402
from semen_test import game_folder  # noqa: E402
from intimate_cards_diag_skin import CARDS, FEMALE, LYING, VIEWS  # noqa: E402

CREASE = 'Skin|Skin inter-reflection in creases'
SETTINGS = [('Eye adaptation', 'Eye adaptation (as in games)', 'false'),  # one exposure for every picture
            ('Air', 'Light in the air (ray traced)', 'false'),
            ('Look', 'Depth of field', 'false'),
            ('Skin', 'Arousal override', '0'),
            ('Style', 'Rendering style', 'Anime')]  # 2026-11-14: the crease's series is the anime style's (a test copy may stand at Photoreal)


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--tag', default='r1')
    p.add_argument('--cards', nargs='+', choices=list(CARDS), default=['meaty', 'roastie'])
    p.add_argument('--views', nargs='+', choices=list(VIEWS), default=['vulva_near', 'breast'])
    p.add_argument('--reference-seconds', type=int, default=40)
    p.add_argument('--no-install', action='store_true')
    p.add_argument('--sandwich', action='store_true',
                   help='r2 (2026-11-13: r1 showed a closed slit in the reference where the picture has open labia, and its light '
                        'drifted between shots - the sun moving, clouds passing): clouds off, the sun held, the vulva only, the '
                        'pictures in time order hybrid / reference 0 bounces (the traced meshes as they are) / hybrid / reference 5 '
                        '/ hybrid / view 1 k 1.5, k 0 / hybrid k 0 / series off / hybrid - a change of shape over time shows in the '
                        'hybrid ones, a mesh the rays lack in the reference ones')
    p.add_argument('--geometry', action='store_true',
                   help='r3 (2026-11-13: the plain-diffuse reference of r2 could not tell a missing labia shape from the toon '
                        'outlines and dark paint it lacks): the vulva near, the picture followed by the bridge debug views 7 (the '
                        'primary rays\' hits) and 13 (the hits\' normals, magenta none) - the traced meshes at full size, no noise')
    p.add_argument('--ratio', action='store_true',
                   help='r4 (2026-11-13: r3 showed the traced meshes match the picture at the vulva; r1 and r2 drifted in light '
                        'between shots): every number a ratio inside one picture - the crease against the open skin beside it - so '
                        'a drift of the light between pictures cancels. Per view: hybrid with the crease bounce true / false, '
                        'the directional indirect light k 0, the reference with 1 / 5 / 1 bounces (the repeat checks its drift), '
                        'the hybrid again, skin debug view 28 (the enclosure F)')
    p.add_argument('--series', action='store_true',
                   help='r5 (2026-11-14: r4 showed the deep cleft holds about one bounce, the 5-bounce reference '
                        '3.3 times more): the armpit and the vulva, the crease series as 1 / (1 - (rho F)^2) and as the whole 1 / (1 - rho F) '
                        '([Skin] Crease bounce counted once true / false), the crease bounce off, view 28 (F), the reference with 1 and 5 bounces, the '
                        'first again (drift); then the photoreal style with the switch off and on (it must not change: no enclosure is '
                        'traced there). The ratio method of r4 judges which form comes nearer the reference')
    a = p.parse_args()
    if a.series:
        return series(a)
    if a.sandwich:
        return sandwich(a)
    if a.geometry:
        return geometry(a)
    if a.ratio:
        return ratio(a)

    game = game_folder()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_crease_ref_' + a.tag)
    session = Session(folder=folder, idle=600, install=not a.no_install, load='light', any_copy=True)
    print('crease vs reference ->', folder, flush=True)
    session.start()
    views = '|'.join(VIEWS[v] for v in a.views)
    try:
        with HBot(session=session, caps=['config'], name='crease_ref_ab') as h:
            for section, key, value in SETTINGS:
                h.set(section, key, value)
            for card in a.cards:
                job = 'cr_%s_%s' % (a.tag, card)
                h.hscene(job, heroine=os.path.join(game, FEMALE, *CARDS[card]), timezone=1, pose=LYING, outfit=1, nude=True,
                         settle=8)
                info = h.pose(LYING)
                state = info.get('state') if isinstance(info, dict) else None
                if state:
                    h.motion('%s@0' % state)  # held still: the reference averages while nothing moves
                keys = dict(shots='bodyonly', bodyviews=views, pershot=2, steady=8)
                print(card, 'hybrid', h.shots(job + '_h', sweep=CREASE + '|false|true', **keys)['pictures'], flush=True)
                h.set('Skin', 'Subsurface scattering', 'false')
                print(card, 'nosss', h.shots(job + '_nosss', **keys)['pictures'], flush=True)
                h.set('Skin', 'Subsurface scattering', 'true')
                h.set('Skin', 'Debug view', '1')
                print(card, 'view1', h.shots(job + '_d1', sweep=CREASE + '|false|true', **keys)['pictures'], flush=True)
                # the suspected root of the black cleft in view 1: the light around is gathered at half size over the hemisphere of
                # the depth's normal and turned to the surface's own normal by (1 + k n.d) / (1 + k d.n0) (KKSULights.cginc
                # KKSU_TurnFor, k = [Unified lighting] Directional indirect light, 1.5): a cleft's walls face each other, away from
                # the light that comes in through the opening, and the factor goes to 0. View 1 and the picture with k 0
                h.set('Unified lighting', 'Directional indirect light', '0')
                print(card, 'view1 nodir', h.shots(job + '_d1nodir', **keys)['pictures'], flush=True)
                h.set('Skin', 'Debug view', '0')
                print(card, 'hybrid nodir', h.shots(job + '_hnodir', **keys)['pictures'], flush=True)
                h.set('Unified lighting', 'Directional indirect light', '1.5')
                h.set('Debug', 'Reference path tracing', 'true')
                ref = dict(shots='bodyonly', bodyviews=views, pershot=a.reference_seconds, steady=4)
                print(card, 'reference', h.shots(job + '_ref', sweep='Debug|Reference: bounces|1|5', **ref)['pictures'], flush=True)
                h.set('Debug', 'Reference path tracing', 'false')
                h.set('Debug', 'Reference: bounces', '5')
    finally:
        session.close()
    print(folder)


def sandwich(a):
    game = game_folder()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_crease_ref_' + a.tag)
    session = Session(folder=folder, idle=600, install=not a.no_install, load='light', any_copy=True)
    print('crease vs reference, sandwiched ->', folder, flush=True)
    session.start()
    view = VIEWS['vulva_near']
    held = SETTINGS + [('Clouds', 'Coverage', '0'), ('Sun', 'Move the sun', 'false')]
    try:
        with HBot(session=session, caps=['config'], name='crease_ref_ab') as h:
            for section, key, value in held:
                h.set(section, key, value)
            for card in a.cards:
                job = 'cs_%s_%s' % (a.tag, card)
                h.hscene(job, heroine=os.path.join(game, FEMALE, *CARDS[card]), timezone=1, pose=LYING, outfit=1, nude=True,
                         settle=8)
                info = h.pose(LYING)
                state = info.get('state') if isinstance(info, dict) else None
                if state:
                    h.motion('%s@0' % state)
                h.wait(10)  # the arousal override's shape settled before the first picture
                n = [0]

                def shot(name, seconds=2, steady=8):
                    n[0] += 1
                    pics = h.shots('%s_%02d_%s' % (job, n[0], name), shots='bodyonly', bodyviews=view, pershot=seconds,
                                   steady=steady)['pictures']
                    print(card, n[0], name, pics, flush=True)

                shot('h')
                h.set('Debug', 'Reference path tracing', 'true')
                h.set('Debug', 'Reference: bounces', '0')
                shot('ref0', seconds=20, steady=4)
                h.set('Debug', 'Reference path tracing', 'false')
                shot('h')
                h.set('Debug', 'Reference path tracing', 'true')
                h.set('Debug', 'Reference: bounces', '5')
                shot('ref5', seconds=a.reference_seconds, steady=4)
                h.set('Debug', 'Reference path tracing', 'false')
                shot('h')
                h.set('Skin', 'Debug view', '1')
                shot('v1')
                h.set('Unified lighting', 'Directional indirect light', '0')
                shot('v1k0')
                h.set('Skin', 'Debug view', '0')
                shot('hk0')
                h.set('Unified lighting', 'Directional indirect light', '1.5')
                h.set('Skin', 'Skin inter-reflection in creases', 'false')
                shot('hoff')
                h.set('Skin', 'Skin inter-reflection in creases', 'true')
                shot('h')
    finally:
        session.close()
    print(folder)


def geometry(a):
    game = game_folder()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_crease_ref_' + a.tag)
    session = Session(folder=folder, idle=600, install=not a.no_install, load='light', any_copy=True)
    print('traced geometry at the vulva ->', folder, flush=True)
    session.start()
    held = SETTINGS + [('Clouds', 'Coverage', '0'), ('Sun', 'Move the sun', 'false')]
    try:
        with HBot(session=session, caps=['config'], name='crease_ref_ab') as h:
            for section, key, value in held:
                h.set(section, key, value)
            for card in a.cards:
                job = 'cg_%s_%s' % (a.tag, card)
                h.hscene(job, heroine=os.path.join(game, FEMALE, *CARDS[card]), timezone=1, pose=LYING, outfit=1, nude=True,
                         settle=8)
                info = h.pose(LYING)
                state = info.get('state') if isinstance(info, dict) else None
                if state:
                    h.motion('%s@0' % state)
                h.wait(10)
                print(card, h.shots(job, shots='bodyonly', bodyviews=VIEWS['vulva_near'], pershot=2, steady=8, debugshot='*',
                                    debugviews='7,13')['pictures'], flush=True)
    finally:
        session.close()
    print(folder)


def ratio(a):
    game = game_folder()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_crease_ref_' + a.tag)
    session = Session(folder=folder, idle=900, install=not a.no_install, load='light', any_copy=True)
    print('crease vs reference, ratios in one picture ->', folder, flush=True)
    session.start()
    views = '|'.join(VIEWS[v] for v in a.views)
    held = SETTINGS + [('Clouds', 'Coverage', '0'), ('Sun', 'Move the sun', 'false')]
    try:
        with HBot(session=session, caps=['config'], name='crease_ref_ab') as h:
            for section, key, value in held:
                h.set(section, key, value)
            for card in a.cards:
                job = 'cq_%s_%s' % (a.tag, card)
                h.hscene(job, heroine=os.path.join(game, FEMALE, *CARDS[card]), timezone=1, pose=LYING, outfit=1, nude=True,
                         settle=8)
                info = h.pose(LYING)
                state = info.get('state') if isinstance(info, dict) else None
                if state:
                    h.motion('%s@0' % state)
                h.wait(20)  # the arousal override's shape and late normals settled before the first picture
                n = [0]

                def shot(name, seconds=2, steady=8):
                    n[0] += 1
                    pics = h.shots('%s_%02d_%s' % (job, n[0], name), shots='bodyonly', bodyviews=views, pershot=seconds,
                                   steady=steady)['pictures']
                    print(card, n[0], name, pics, flush=True)

                shot('hon')
                h.set('Skin', 'Skin inter-reflection in creases', 'false')
                shot('hoff')
                h.set('Skin', 'Skin inter-reflection in creases', 'true')
                h.set('Unified lighting', 'Directional indirect light', '0')
                shot('hk0')
                h.set('Unified lighting', 'Directional indirect light', '1.5')
                h.set('Debug', 'Reference path tracing', 'true')
                for bounces in ('1', '5', '1'):
                    h.set('Debug', 'Reference: bounces', bounces)
                    shot('ref' + bounces, seconds=a.reference_seconds, steady=4)
                h.set('Debug', 'Reference path tracing', 'false')
                h.set('Debug', 'Reference: bounces', '5')
                shot('hon', steady=12)
                h.set('Skin', 'Debug view', '28')
                shot('v28')
                h.set('Skin', 'Debug view', '0')
    finally:
        session.close()
    print(folder)


def series(a):
    game = game_folder()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_crease_ref_' + a.tag)
    session = Session(folder=folder, idle=900, install=not a.no_install, load='light', any_copy=True)
    print('crease series forms vs reference ->', folder, flush=True)
    session.start()
    views = VIEWS['vulva_near'] + '|cf_j_arm00_L@0.35@-70@20'  # the vulva near, the armpit (trans_crease_h.py's)
    held = SETTINGS + [('Clouds', 'Coverage', '0'), ('Sun', 'Move the sun', 'false')]
    squared = ('Skin', 'Crease bounce counted once')  # 2026-11-14: true the earlier 1 / (1 - (rho F)^2)
    try:
        with HBot(session=session, caps=['config'], name='crease_ref_ab') as h:
            for section, key, value in held:
                h.set(section, key, value)
            for card in a.cards:
                job = 'cr5_%s_%s' % (a.tag, card)
                h.hscene(job, heroine=os.path.join(game, FEMALE, *CARDS[card]), timezone=1, pose=LYING, outfit=1, nude=True,
                         settle=8)
                info = h.pose(LYING)
                state = info.get('state') if isinstance(info, dict) else None
                if state:
                    h.motion('%s@0' % state)
                h.wait(20)
                n = [0]

                def shot(name, seconds=2, steady=8):
                    n[0] += 1
                    pics = h.shots('%s_%02d_%s' % (job, n[0], name), shots='bodyonly', bodyviews=views, pershot=seconds,
                                   steady=steady)['pictures']
                    print(card, n[0], name, pics, flush=True)

                h.set('Style', 'Rendering style', 'Anime')
                h.set(squared[0], squared[1], 'true')
                shot('hsq')
                h.set(squared[0], squared[1], 'false')
                shot('hfull')
                h.set(squared[0], squared[1], 'true')
                h.set('Skin', 'Skin inter-reflection in creases', 'false')
                shot('hoff')
                h.set('Skin', 'Skin inter-reflection in creases', 'true')
                h.set('Skin', 'Debug view', '28')
                shot('v28')
                h.set('Skin', 'Debug view', '0')
                h.set('Debug', 'Reference path tracing', 'true')
                h.set('Debug', 'Reference: bounces', '1')
                shot('ref1', seconds=max(a.reference_seconds // 2, 30), steady=4)
                h.set('Debug', 'Reference: bounces', '5')
                shot('ref5', seconds=a.reference_seconds, steady=4)
                h.set('Debug', 'Reference path tracing', 'false')
                shot('hsq', steady=12)
                h.set('Style', 'Rendering style', 'Photoreal')
                shot('psq', steady=12)
                h.set(squared[0], squared[1], 'false')
                shot('pfull')
                h.set('Style', 'Rendering style', 'Anime')
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
