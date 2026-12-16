"""Another plugin gives the body the card's own shader back (Material Editor's reload): is it skin again once the bridge has taken
it back? The applied oil's answer on the figure before and after, and the material's skin class (2026-12-12: a material that lost
our own values answered no skin slider for the rest of the session; UnifiedShading.ChangeShader, Swap.Own).

    KKSBOT_INSTANCE=1 python tools/rtbot/scripts/shader_taken_back.py
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')


def main():
    session = Session(idle=600, install=False, load='light', any_copy=True, fast=True).start()
    try:
        with Bot(session=session, name='shader_taken_back', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')
            bot.set('Look', 'Depth of field', 'false')
            bot.set('Style', 'Rendering style', 'Anime')
            bot.scene('taken', member=[(CARD, 1)], settle=8, mapmatch='MinsyukuOutside', cycle='Daytime')
            bot.scene('taken_room', member=[(CARD, 1)], settle=8, map=18, mapmatch='', door='0', cycle='Night')

            def look(name):
                bot.shots(name, shots='bodyonly', portraits='', bodyviews='cf_j_spine02@1.6@-25@5|cf_j_spine01@0.6@-20@10', holdeye=1,
                          steady=6, pershot=1, sweep='Skin|Applied oil|0|1')
            look('before')
            print(bot.body_shader(), flush=True)
            look('after')
            bot.set('Look', 'Depth of field', 'true')
    finally:
        session.close()
    print(session.folder, flush=True)


if __name__ == '__main__':
    main()
