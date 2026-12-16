"""H on the standalone renderer (docs/bot_h): kksbot.standalone.Renderer whose bot is kksbot.h.HBot. Ordinary scripts use
Renderer and never this.

    from kksbot.standalone_h import HRenderer
    with HRenderer() as r, r.bot(caps=['config']) as h:
        h.hscene('ref', heroine=card, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=10)
        pic = r.frame(h, 'ref')
"""
from .h import HBot
from .standalone import Renderer


class HRenderer(Renderer):
    BOT = HBot
