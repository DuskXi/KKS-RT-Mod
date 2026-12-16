"""H module check (bot 0.7.0): clothes half off in a kept H scene (h.clothes) and fitted body views that look round what
hides their region (the skin line's sonyu/1 run: her raised leg and its band stood before the breast and the vulva).
Vulpisfoglia in her plain outfit, open-legged missionary, top / bottom / shorts half; the breast and the vulva fitted from
the angles the skin line asked for.

    python tools/rtbot/scripts_h/fit_clothes_check.py [--install]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')


def main():
    session = Session(idle=300, install='--install' in sys.argv).start()
    pictures = []
    try:
        with HBot(session=session, name='fit_clothes_check') as h:
            h.hscene('fc', heroine=CARD, outfit=0, timezone=3, pose='sonyu/1', malesilhouette=0.69, settle=6)
            print('before', h.clothes())
            print('half', h.clothes(top=HBot.HALF, bottom=HBot.HALF, shorts=HBot.HALF, bra=HBot.HALF))
            pictures += h.shots('fc', shots='bodyonly', bodyviews='cf_s_bust02_L@fit0.6@-30@25|cf_j_kokan@fit0.5@-40@40', steady=12)['pictures']
            h.leave()
    finally:
        session.close()
    sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_fc.png'), columns=3, width=480)
    print(session.folder, pictures)


if __name__ == '__main__':
    main()
