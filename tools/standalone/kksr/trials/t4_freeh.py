"""WP9 trial T4 (docs/standalone/控制反转规划.md 8.2): Free H entered by the host without the title's Free H menu.

    python tools/standalone/kksr/trials/t4_freeh.py [host wait s, default 4] [after load s, default 0]

In this line's instance (fast tier), one session:
  bot 1   the bot's hscene (title -> the Free H menu -> its enter button), as reference.py does
  host    the host's enterFreeH (an OpenHData on commonSpace, as the menu's button makes it), same card, map, time, outfit
  bot 2, host 2   both again (the floors: bot against bot, host against host)
each followed by the H scene's state (hState) and a light probe dump (L1). Then L1 bot 1 / bot 2 (floor) and bot 1 / host,
the H states side by side, and the entry times. Results: <session>/t4.json and printed.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import re
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from reference import request, CARD  # noqa: E402
from assemble import host  # noqa: E402
import parity  # noqa: E402

SECTIONS = ['cameras', 'lights', 'environment', 'globals', 'characters', 'game']
MAPMATCH = 'MinsyukuMyroom'


HOST_WAIT = float(sys.argv[1]) if len(sys.argv) > 1 else 4.0
AFTER_LOAD = float(sys.argv[2]) if len(sys.argv) > 2 else 0.0  # s the host waits after the load before the outfit (the bot: 3)


def dump(folder, name, extra=0.0):
    # held as the shots hold (the probe's stage: pose, face, H processor), the same 5 s after each entry's settle; the host's
    # entries wait `extra` more so the dump comes as long after the H scene's load as the bot's (the bot waits 3 s after the
    # load before its settle; run 2 of 11-18: the liquid atlas' "released, no liquid for a while" timer caught at different
    # moments looked like a difference between the paths)
    time.sleep(extra)
    request(folder, 'stage', {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False})
    time.sleep(5)
    out = os.path.join(folder, 't4_' + name, 'probe_dump')
    os.makedirs(os.path.dirname(out), exist_ok=True)
    t = time.time()
    request(folder, 'request', {'id': 't4_' + name, 'out': out, 'thumb': 64, 'maxSeconds': 120, 'sections': SECTIONS}, timeout=900)
    took = round(time.time() - t, 1)
    request(folder, 'stage', {'id': 'letgo', 'hold': False})
    return out, took


def flat_diff(a, b, prefix=''):
    """keys whose values differ between two hState answers"""
    out = {}
    for k in sorted(set(a) | set(b)):
        if k.startswith('_'):
            continue
        va, vb = a.get(k), b.get(k)
        if isinstance(va, dict) and isinstance(vb, dict):
            out.update(flat_diff(va, vb, prefix + k + '.'))
        elif isinstance(va, list) and isinstance(vb, list) and len(va) == len(vb) and all(isinstance(x, dict) for x in va + vb):
            for i, (x, y) in enumerate(zip(va, vb)):
                out.update(flat_diff(x, y, '%s%s[%d].' % (prefix, k, i)))
        elif va != vb:
            out[prefix + k] = [va, vb]
    return out


s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
out = {'card': CARD, 'mapmatch': MAPMATCH}
runs = {}
with HBot(session=s, caps=['config'], name='t4') as h:
    def bot_run(name):
        t = time.time()
        h.hscene(name, heroine=CARD, outfit=1, mapmatch=MAPMATCH, timezone=1, settle=10)
        took = round(time.time() - t, 1)
        state = host(folder, 'hState')
        d, dt = dump(folder, name)
        runs[name] = {'seconds': took, 'state': state, 'dump': d, 'dumpSeconds': dt}
        h.title()

    bot_run('bot1')
    # the map's number the menu took (the bot logs it: "entering Free H: heroine ..., map <no> <name> | ...")
    inst = getattr(s, 'instance', None) or getattr(getattr(s, 'session', None), 'instance', None)
    if not isinstance(inst, str) or not os.path.isdir(inst):
        inst = kks_paths.state('kksr_instances', 'line_' + os.path.basename(ROOT))
    with open(os.path.join(inst, 'output_log.txt'), encoding='utf-8', errors='replace') as f:
        text = f.read()
    m = re.findall(r'entering Free H: heroine .*?, map (\d+) ', text)
    if not m:
        raise SystemExit('the map number not found in the log (game.log of the session)')
    map_no = int(m[-1])
    out['map'] = map_no

    def host_run(name):
        t = time.time()
        entered = host(folder, 'enterFreeH', card=CARD, map=map_no, timeZone=1, outfit=1, settle=10, afterLoad=AFTER_LOAD, timeout=300)
        took = round(time.time() - t, 1)
        state = host(folder, 'hState')
        d, dt = dump(folder, name, HOST_WAIT)
        runs[name] = {'seconds': took, 'entered': entered, 'state': state, 'dump': d, 'dumpSeconds': dt}
        h.title()

    host_run('host')
    bot_run('bot2')
    host_run('host2')

allow = parity.load_allow(os.path.join(KKSR, 'parity_allow.json'))
dumps = {k: parity.load_dump(v['dump']) for k, v in runs.items()}
keys = {}
for a, b in (('bot1', 'bot2'), ('host', 'host2'), ('bot1', 'host'), ('bot2', 'host2')):
    r = parity.compare_dumps(dumps[a], dumps[b], allow)
    with open(os.path.join(folder, 't4_l1_%s_%s.json' % (a, b)), 'w', encoding='utf-8') as f:
        json.dump(r, f, indent=1, ensure_ascii=False)
    out['l1 %s/%s' % (a, b)] = {'differences': r['differences'], 'allowed': r['allowed'], 'parts': r['parts']}
    keys[(a, b)] = {it['key']: it for it in r['items']}
# what differs between the paths and not within either path (bot / bot, host / host)
floor = set(keys[('bot1', 'bot2')]) | set(keys[('host', 'host2')])
cross = [keys[('bot1', 'host')][k] for k in keys[('bot1', 'host')] if k not in floor and k in keys[('bot2', 'host2')]]
out['l1 between the paths only'] = cross
for a, b in (('bot1', 'bot2'), ('host', 'host2'), ('bot1', 'host')):
    out['hState %s/%s' % (a, b)] = flat_diff(runs[a]['state'], runs[b]['state'])
out['times'] = {k: {'seconds': v['seconds'], 'dumpSeconds': v['dumpSeconds']} for k, v in runs.items()}
for k in ('host', 'host2'):
    out['times'][k]['entered'] = {x: y for x, y in runs[k]['entered'].items() if 'econds' in x or x.startswith('_')}
out['runs'] = runs
s.close()
log = os.path.join(folder, 'game.log')
text = open(log, encoding='utf-8', errors='replace').read() if os.path.exists(log) else ''
out['exceptionsInLog'] = sum(1 for line in text.split('\n') if 'Exception' in line and 'XUnity' not in line)
with open(os.path.join(folder, 't4.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
for k in ('map', 'times', 'l1 bot1/bot2', 'l1 host/host2', 'l1 bot1/host', 'l1 bot2/host2', 'hState bot1/bot2', 'hState host/host2',
          'hState bot1/host', 'exceptionsInLog'):
    print(k, json.dumps(out.get(k), ensure_ascii=False)[:1500], flush=True)
print('between the paths only (%d):' % len(cross))
for it in cross[:60]:
    print('  ', json.dumps(it, ensure_ascii=False)[:300])
print('folder', folder)
