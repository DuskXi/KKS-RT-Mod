"""WP2 smoke run: an instance started, the host's Init -> Title and the bot's readiness timed, a probe dump of the title (the
engine, plugins and configs sections: L0 against a game-side dump), the bot told to quit, the test copy audited (nothing the
instance links to may change).

    python tools/standalone/kksr/smoke.py <instance> [--compare <game probe_dump folder>]
"""
import argparse
import json
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import instance  # noqa: E402
import parity  # noqa: E402
from launch import InstanceSession  # noqa: E402
from reference import request  # noqa: E402


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('instance')
    ap.add_argument('--compare')
    args = ap.parse_args()
    with open(os.path.join(args.instance, 'instance.json'), encoding='utf-8') as f:
        source = json.load(f)['source']
    before = instance.snapshot(source)
    s = InstanceSession(args.instance)
    t0 = time.time()
    s.start()
    try:
        info = s.call('smoke', 'hello', {'script': __file__, 'modules': ['core']})
        print('bot hello: %s' % {k: info.get(k) for k in ('version', 'scene', 'renderSettingsDirty') if k in info})
        print('ping: %s' % s.call('smoke', 'ping'))
        dump = request(s.folder, 'request', {'id': 'title', 'out': os.path.join(s.folder, 'probe_dump'),
                                             'sections': ['engine', 'plugins', 'configs', 'scripts']})
        print('probe: %s in %.1f s' % (dump['files'], dump['seconds']))
    finally:
        s.close()
    print('times: %s' % json.dumps(s.times, indent=1))
    print('wall: %.1f s' % (time.time() - t0))
    changed = instance.audit(before, source)
    print('audit: %d files changed in what the instance links to%s' % (len(changed), (': ' + ', '.join(changed[:20])) if changed else ''))
    if args.compare:
        r = parity.compare_dumps(parity.load_dump(args.compare), parity.load_dump(os.path.join(s.folder, 'probe_dump')),
                                 parity.load_allow(os.path.join(HERE, 'parity_allow.json')), sections={'engine', 'plugins', 'configs'})
        parity._print_l1(r)
    print(s.folder)


if __name__ == '__main__':
    main()
