"""The anime-plus skin's look in light (2026-11-11: make the skin harmonious, head and body shaded alike; lit skin looks
solid - not translucent enough - dry and stiff, short of a sensual feel). By day on the beach (the sun as the key light), the
same cameras - head, neck and shoulders together; the chest - each setting swept on its own from the defaults, then candidate
looks with several set at once.

    python tools/rtbot/scripts/skin_look.py [--tag x] [--cycle Daytime]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

CARD = kks_paths.user_game(r'UserData\chara\female\2026-10新增\Vulpisfoglia.png')
VIEWS = 'cf_j_neck@0.75@-35@5|cf_j_spine03@0.9@-60@10|cf_j_head@0.45@-20@0'
SWEEPS = [
    'Unified shading|Face: flatten shading|0.6|0.3|0',
    'Unified shading|Face: keep cast shadows off|0.75|0',
    'Skin|Scattering distance scale|1|2|3',
    'Skin|Skin surface film|0.3|0.6|0.9',
    'Skin|Skin reflectance scale|0.6|0.8|1',
    'Skin|Peach fuzz|0.3|0.6',
]
# candidate looks: (name, [(section, key, value), ...])
CANDIDATES = [
    ('even', [('Unified shading', 'Face: flatten shading', '0'), ('Unified shading', 'Face: keep cast shadows off', '0')]),
    ('soft', [('Unified shading', 'Face: flatten shading', '0'), ('Unified shading', 'Face: keep cast shadows off', '0'),
              ('Skin', 'Scattering distance scale', '2'), ('Skin', 'Skin surface film', '0.6'), ('Skin', 'Skin reflectance scale', '0.8')]),
    ('dewy', [('Unified shading', 'Face: flatten shading', '0'), ('Unified shading', 'Face: keep cast shadows off', '0'),
              ('Skin', 'Scattering distance scale', '3'), ('Skin', 'Skin surface film', '0.9'), ('Skin', 'Skin reflectance scale', '1'),
              ('Skin', 'Peach fuzz', '0.6')]),
]


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--tag', default='test')
    p.add_argument('--cycle', default='Daytime')
    p.add_argument('--no-sweeps', action='store_true')
    a = p.parse_args()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_skin_look_' + a.tag)
    session = Session(folder=folder, idle=300).start()
    print('skin look ->', folder)
    try:
        with Bot(session=session, caps=['config'], name='skin_look') as bot:
            bot.scene('sl', map=4, mapmatch='Beach', door='', cycle=a.cycle, member=[(CARD, 1)], settle=6, staybefore=4)
            print(bot.shots('look_%s_base' % a.tag, shots='bodyonly', bodyviews=VIEWS, holdeye=True, pershot=1)['pictures'])
            if not a.no_sweeps:
                for k, sweep in enumerate(SWEEPS):
                    print(bot.shots('look_%s_sw%d' % (a.tag, k + 1), shots='bodyonly', bodyviews=VIEWS, holdeye=True, pershot=1,
                                    sweep=sweep)['pictures'])
            for name, settings in CANDIDATES:
                for section, key, value in settings:
                    bot.set(section, key, value)
                print(bot.shots('look_%s_%s' % (a.tag, name), shots='bodyonly', bodyviews=VIEWS, holdeye=True, pershot=1)['pictures'])
            bot.leave()
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
