"""The breasts' and the vulva's skin across characters (docs/skin/私处与乳房.md; 2026-11-12: several cards, of different breast sizes,
nipple and areola types and vulva types): one render, a card for each of the common body meshes (UncensorSelector's
BodyGUID, read from the cards), their busts from flat to very large, their nipple types and areola sizes as varied as the cards
give. The H room by day, lying on her back, nude, the same cameras on every card, each in four states:
    [Skin] Breast and vulva arousal response false | true (off: as before these batches) x [Skin] Arousal override 0 | 1

    python tools/rtbot/scripts_h/intimate_cards_h.py [--tag x] [--cards meaty innie ...] [--views nipple breast vulva vulva_near]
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

LYING = 'aibu/1/kha_f_01'
VIEWS = {
    'breast': 'cf_s_bust02_L@fit0.7@-30@40',
    'nipple': 'cf_j_bnip02_L@0.20@-30@40',
    'vulva': 'cf_j_kokan@0.28@-30@60',
    'vulva_near': 'cf_j_kokan@0.18@-20@70',
}
RESPONSE = 'Skin|Breast and vulva arousal response|false|true'
# read from the cards 2026-11-12 (shapeValueBody[1] bust, [7] areola puffiness; fileBody.nipId, areolaSize; the body mesh):
# a body mesh each, busts -0.45 - 1.65, eight nipple types (three of the game's, five of mods), areolae 0.09 - 0.9
FEMALE = os.path.join('UserData', 'chara', 'female')
CARDS = {
    'meaty': ('download', 'Koikatu_F_20210731123323925_凱爾希.png'),          # SAC.meaty, bust -0.45, nip 700, areola 0.64
    'profundis': ('原神', '原神角色卡', 'Koikatu_F_20210312201459437_原神 刻晴.png'),  # anon.profundis, bust 0.0, nip 132, areola 0.09
    'roastie': ('赌牌游戏', '碧蓝档案', '碧蓝档案 - 一之濑明日奈.png'),          # SAC.roastie, bust 0.35, nip 722000, areola 0.9
    'kupaa': ('原神', '原神角色卡', 'Koikatu_F_20210312140800872_バーバラ.png'),  # SAC.kupaa, bust 0.55, nip 330, areola 0.77
    'lo': ('Franka.png',),                                                      # KK_LO, bust 0.7, nip 747, areola 0.8
    'puffy': ('明日方舟', 'KK_155144.png'),                                     # SAC.puffy, bust 0.8, puffiness 0.48, nip 741
    'clit': ('明日方舟', 'KK_149746.png'),                                      # SAC.clit, bust 0.8, puffiness 0.6, nip 3 (the game's)
    'innie': ('赌牌游戏', '战双帕弥什', '战双帕弥什 - 卡列尼娜.png'),            # SAC.innie, bust 1.52, puffiness -0.04, nip 700
    'default': ('源于漫画', '我的英雄学院', '我的英雄学院 - 香山睡.png'),        # Default.Body.Female, bust 1.65, nip 37, areola 0.8
}


def diagnose(h, job, tag):
    """At the nearer vulva view, the response on and at rest: the light through thin skin off / on, then the debug views."""
    h.set('Skin', 'Breast and vulva arousal response', 'true')
    h.set('Skin', 'Arousal override', '0')
    near = VIEWS['vulva_near']
    print(job, tag, 'through', h.shots('%s_%s_through' % (job, tag), shots='bodyonly', bodyviews=near, holdeye=True, pershot=2, steady=8,
                                       sweep='Skin|Light through thin skin|false|true')['pictures'])
    print(job, tag, 'debug', h.shots('%s_%s_debug' % (job, tag), shots='bodyonly', bodyviews=near, holdeye=True, pershot=1, steady=8,
                                     sweep='Skin|Debug view|4|13|23|27')['pictures'])
    h.set('Skin', 'Debug view', '0')


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--tag', default='c1')
    p.add_argument('--zone', type=int, default=1, help='timezone: 0 morning, 1 noon, 2 evening, 3 night')
    p.add_argument('--cards', nargs='+', choices=list(CARDS), default=list(CARDS))
    p.add_argument('--views', nargs='+', choices=list(VIEWS), default=['nipple', 'breast', 'vulva', 'vulva_near'])
    p.add_argument('--no-install', action='store_true', help="the test copy's plugin as it is (not this checkout's)")
    p.add_argument('--diag', action='store_true', help='c1 (2026-11-12): instead, at the nearer vulva view, the response on and '
                   'at rest: the light through thin skin off / on, then debug views 3 (where), 4 (that light alone), 7 (regions), '
                   '13 (the colour unlit), 14 (what it mirrors) - the amber glow on SAC.meaty and SAC.roastie')
    p.add_argument('--decompose', nargs='*', choices=list(CARDS), default=[], metavar='CARD',
                   help='2.18 (2026-11-12): on these cards, after the usual shots, the nearer vulva view at rest taken apart: debug views '
                        '1 (the scattered light alone, as on white skin), 10 (smoothness), 11 (the highlight of the lights alone), 13 (the '
                        'colour unlit), 14 (what it mirrors of the room)')
    p.add_argument('--diag-before', nargs='*', choices=list(CARDS), default=[], metavar='CARD',
                   help='s7 review (2026-11-12): the same diagnosis right after the scene is set, before the usual shots (the labia '
                        'closed, as x1 had them)')
    p.add_argument('--diag-after', nargs='*', choices=list(CARDS), default=[], metavar='CARD',
                   help='c3 (2026-11-12): on these cards, after the usual four states, the same diagnosis at rest - the state '
                        'the glow showed in on c2 (the labia a little apart after the breast shots; x1, shot first, had them '
                        'closed): the light through thin skin off / on, debug views 4 (that light alone), 13 (the colour unlit), 23 '
                        '(red the tissue along the straight chord, green the openness x facing at its exit, blue the mean red let '
                        'through), 27 (how each chord ends: red out, blue not through, green met an inner face)')
    a = p.parse_args()

    game = game_folder()
    missing = [k for k in a.cards if not os.path.exists(os.path.join(game, FEMALE, *CARDS[k]))]
    if missing:
        raise SystemExit('cards not found under %s: %s' % (game, ', '.join(missing)))
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_intimate_cards_' + a.tag)
    session = Session(folder=folder, idle=300, install=not a.no_install)
    print('intimate cards ->', folder)
    session.start()
    views = '|'.join(VIEWS[v] for v in a.views)
    try:
        with HBot(session=session, caps=['config'], name='intimate_cards') as h:
            for key in a.cards:
                job = 'cards_%s_%s' % (a.tag, key)
                h.hscene(job, heroine=os.path.join(game, FEMALE, *CARDS[key]), timezone=a.zone, pose=LYING, outfit=1, nude=True,
                         settle=8)
                # the lying position breathes and idles: its own state held at speed 0 (intimate_skin_h.py, batch 4)
                info = h.pose(LYING)
                state = info.get('state') if isinstance(info, dict) else None
                if state:
                    h.motion('%s@0' % state)
                if key in a.diag_before:
                    diagnose(h, job, 'before')
                if a.diag:
                    h.set('Skin', 'Breast and vulva arousal response', 'true')
                    h.set('Skin', 'Arousal override', '0')
                    near = VIEWS['vulva_near']
                    print(job, 'through', h.shots(job + '_through', shots='bodyonly', bodyviews=near, holdeye=True, pershot=2, steady=8,
                                                  sweep='Skin|Light through thin skin|false|true')['pictures'])
                    print(job, 'debug', h.shots(job + '_debug', shots='bodyonly', bodyviews=near, holdeye=True, pershot=1, steady=8,
                                                sweep='Skin|Debug view|3|4|7|13|14')['pictures'])
                    h.set('Skin', 'Debug view', '0')
                    h.set('Skin', 'Arousal override', '-1')
                    continue
                for arousal in ('0', '1'):
                    h.set('Skin', 'Arousal override', arousal)
                    print(job, 'arousal', arousal, h.shots('%s_a%s' % (job, arousal), shots='bodyonly', bodyviews=views, holdeye=True,
                                                         pershot=2, steady=8, sweep=RESPONSE)['pictures'])
                h.set('Skin', 'Breast and vulva arousal response', 'true')
                if key in a.diag_after:
                    diagnose(h, job, 'after')
                if key in a.decompose:
                    h.set('Skin', 'Arousal override', '0')
                    print(job, 'parts', h.shots(job + '_parts', shots='bodyonly', bodyviews=VIEWS['vulva_near'], holdeye=True, pershot=1,
                                                steady=8, sweep='Skin|Debug view|0|1|10|11|13|14')['pictures'])
                    h.set('Skin', 'Debug view', '0')
                h.set('Skin', 'Arousal override', '-1')
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
