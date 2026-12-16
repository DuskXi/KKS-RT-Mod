"""Face close-ups of a few cards, one after another in one kept main-game scene (2026-11-12: nose lines drawn as solid blocks
- Vulpisfoglia's orange, 庄方宜's black - after the nose joined the face's layers). Each card in the swimsuit (outfit 1) unless
--outfit says otherwise; a front face view at --dist metres from the eyes; a sheet of all of them. --pick logs the parts under
points of each card's front view ("x,y;x,y" per card, cards separated by "|", 0 - 1 from the top left; Diagnostics/PartPicker).

    python tools/rtbot/scripts/face_check.py [--install] [--cards "a.png|b.png"] [--outfit 1] [--dist 0.35] [--pick "0.45,0.09|0.6,0.1"] [--vanilla]
        [--skinviews "7,8"]   (also the front view under these [Skin] Debug view values)
        [--debugviews "2,3"]  (the bridge's debug views of the default view, dbg_* pictures; --debugshot face_front for the front view)
        [--mouth 0.35]        (the mouth open this far: a scene key, the first card's)
        [--pickfirst]         (pick in the default view, before the shots move the camera)
        [--hide "noseline;x|furry"] (also the views with the parts whose renderer name holds these not drawn; one set per "|")
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

ROOT = kks_paths.card()


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    cards = [c if os.path.isabs(c) else os.path.join(ROOT, c) for c in
             arg('--cards', r'2026-10新增\Vulpisfoglia.png|2026-10新增\庄方宜\庄方宜01.png').split('|') if c]
    outfit = int(arg('--outfit', '1'))
    dist = arg('--dist', '0.35')
    mouth = arg('--mouth', '')  # the mouth open this far (the bot's mouth=, 0 - 1) in every shot
    picks = arg('--pick', '').split('|')
    vanilla = '--vanilla' in sys.argv  # the game's own picture (the bridge and Graphics Port set aside), for comparison
    skinviews = [v for v in arg('--skinviews', '').split(',') if v.strip()]
    debugviews = arg('--debugviews', '')
    pickfirst = '--pickfirst' in sys.argv
    hide = arg('--hide', '')
    if vanilla:
        picks = []
        skinviews = []
    session = Session(idle=600, install='--install' in sys.argv, fast=True, vanilla=vanilla).start()
    pictures = []
    try:
        with Bot(session=session, name='face_check', caps=[] if vanilla else ['config']) as bot:
            bot.scene('faces', member=[(cards[0], outfit)], settle=8, map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27',
                      door='19|18', cycle='Daytime', **(dict(mouth=mouth) if mouth else {}))
            for i, card in enumerate(cards):
                if i > 0:
                    bot.member(0, card, outfit=outfit)
                pick = i < len(picks) and picks[i]
                if pick and pickfirst:
                    bot.wait(6)
                    bot.set('Debug', 'Pick parts at screen point', picks[i] + ';' * (i + 1))
                    bot.wait(1)
                extra = dict(debugshot=arg('--debugshot', 'default'), debugviews=debugviews) if debugviews else {}
                pictures += bot.shots('f%d' % i, shots='', faceviews='front', facedist=dist, portraits='', steady=6, **extra)['pictures']
                if pick and not pickfirst:
                    # a trailing ";" per card: a new value each time (the picker logs once per value; the bot cannot set "")
                    bot.set('Debug', 'Pick parts at screen point', picks[i] + ';' * (i + 1))
                    bot.wait(1)
                for v in skinviews:
                    bot.set('Skin', 'Debug view', v.strip())
                    pictures += bot.shots('f%d_skin%s' % (i, v.strip()), shots='', faceviews='front', facedist=dist, portraits='',
                                          steady=3)['pictures']
                if skinviews:
                    bot.set('Skin', 'Debug view', '0')
                for j, parts in enumerate(hide.split('|') if hide and not vanilla else []):
                    bot.set('Debug', 'Hide parts (name part)', parts + ';' * (i * 10 + j + 1))
                    pictures += bot.shots('f%d_hidden%d' % (i, j), shots='', faceviews='front', facedist=dist, portraits='',
                                          steady=3, **extra)['pictures']
                    bot.set('Debug', 'Hide parts (name part)', ';')
    finally:
        session.close()
    paths = [os.path.join(session.folder, p) for p in pictures if p.endswith('.png')]
    if paths:
        sheet(paths, os.path.join(session.folder, '_faces.png'), columns=len(paths), width=640)
    print(session.folder)


if __name__ == '__main__':
    main()
