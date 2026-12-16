"""H: the h module's own check (bot 0.7.0): a kept Free H scene, its pictures, a position changed, undressed, a motion held,
the game's finish played; a non-H script refused on it.

    python tools/rtbot/scripts_h/h_smoke.py
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, BotError, Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')


def main():
    session = Session(idle=300, install='--install' in sys.argv).start()
    ok = True
    try:
        with HBot(session=session, caps=['config', 'fluids'], name='h_smoke') as h:
            print('hscene', h.hscene('h_smoke', heroine=CARD, outfit=1, timezone=3, pose='aibu/1/kha_f_01', malesilhouette=0.69, settle=6))
            a = h.shots('h_lying', shots='bodyonly', bodyviews='cf_j_spine01@0.6@-45@40', pershot=1)
            print('shots', a)
            with Bot(session=session, name='plain') as plain:
                try:
                    plain.shots('x', shots='bodyonly', bodyviews='cf_j_spine01@0.6@-45@40')
                    print('NOT REFUSED: a non-H script shooting the H scene')
                    ok = False
                except BotError as e:
                    print('refused, as it must be:', e)
                try:
                    plain.call('nude', on=True)
                    print('NOT REFUSED: nude from a non-H script')
                    ok = False
                except BotError as e:
                    print('refused, as it must be:', e)
            print('pose', h.pose('sonyu/1'))
            print('nude', h.nude(True))
            print('motion', h.motion('WLoop@0.5'))
            b = h.shots('h_sonyu', shots='bodyonly', bodyviews='cf_j_kokan@0.8@-40@30', pershot=1)
            print('shots', b)
            f = h.finish(inside=False)
            print('finish', f)
            ok &= bool(a.get('pictures')) and bool(b.get('pictures'))
            h.leave()
    finally:
        session.close()
    print('H smoke test', 'passed' if ok else 'FAILED', '-', session.folder)
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
