"""WP9 T4, follow-up: the Free H menu's OpenHData.Data (the bot's entry) against the host's (enterFreeH), field by field.

    python tools/standalone/kksr/trials/t4_data.py
"""
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from reference import CARD  # noqa: E402
from assemble import host  # noqa: E402

s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
with HBot(session=s, caps=['config'], name='t4data') as h:
    h.hscene('bot', heroine=CARD, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=3)
    bot = host(folder, 'openHData')
    h.title()
    host(folder, 'enterFreeH', card=CARD, map=18, timeZone=1, outfit=1, settle=3, timeout=300)
    ours = host(folder, 'openHData')
    h.title()
s.close()


def flat(o, p=''):
    out = {}
    if isinstance(o, dict):
        for k, v in o.items():
            out.update(flat(v, p + k + '.'))
    elif isinstance(o, list):
        for i, v in enumerate(o):
            out.update(flat(v, '%s[%d].' % (p, i)))
    else:
        out[p.rstrip('.')] = o
    return out


a, b = flat(bot.get('started')), flat(ours.get('started'))
with open(os.path.join(folder, 't4_data.json'), 'w', encoding='utf-8') as f:
    json.dump({'bot': bot, 'host': ours}, f, ensure_ascii=False, indent=1)
for k in sorted(set(a) | set(b)):
    if a.get(k) != b.get(k):
        print('%-70s bot %-30s host %s' % (k[:70], str(a.get(k))[:30], str(b.get(k))[:40]))
print('folder', folder)
