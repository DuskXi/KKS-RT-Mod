"""新流程白天街景地上多出一片阴影（lib_check_h 12-13）：新旧流程各一局，进同一个场景，转储全部渲染器，列出两边不同的
（有没有、显不显示、投不投影、位置），找出挡住阳光的是什么。"""
import json
import os
import sys
import time

KKSR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
sys.stdout.reconfigure(encoding='utf-8')
import reference  # noqa: E402
from kksbot import Bot, Session  # noqa: E402
from reference import request  # noqa: E402

out = {}
for arm in ('0', '1'):
    os.environ['KKSR_LIB'] = arm
    s = Session(load='light', idle=300, fast=True).start()
    with Bot(session=s, caps=['config'], name='lib_shadow') as b:
        b.scene('a_day', member=reference._members(2), settle=12, staybefore=4, **reference.MINSHUKU)
        d = os.path.join(s.folder, 'dump_renderers')
        request(s.folder, 'request', {'id': 'r', 'out': d, 'thumb': 0, 'maxSeconds': 300, 'sections': ['renderers', 'characters']}, timeout=900)
    s.close()
    out[arm] = d
    print('流程', arm, d, flush=True)


def load(d):
    """renderers.json: {"renderers": [...]} -> {path: info}; the same path twice gets a number"""
    rows = {}
    j = json.load(open(os.path.join(d, 'renderers.json'), encoding='utf-8'))
    j = j.get('renderers', j)
    for r in (j.get('renderers') if isinstance(j, dict) else j) or []:
        k = r.get('path') or r.get('name')
        while k in rows:
            k += '#'
        rows[k] = r
    return rows


a, b = load(out['0']), load(out['1'])
print('渲染器：旧 %d，新 %d' % (len(a), len(b)))
for k in sorted(set(a) ^ set(b))[:60]:
    r = a.get(k) or b.get(k)
    print('  只在%s：%s  enabled=%s active=%s shadows=%s' % ('旧' if k in a else '新', k[:140], r.get('enabled'), r.get('active'), r.get('shadowCasting') or r.get('shadows')))
keys = ('enabled', 'active', 'forceRenderingOff', 'shadowCasting', 'bounds', 'layer')
n = 0
for k in sorted(set(a) & set(b)):
    diff = [(f, a[k].get(f), b[k].get(f)) for f in keys if str(a[k].get(f)) != str(b[k].get(f))]
    if diff and n < 60:
        n += 1
        print('  两边不同：%s  %s' % (k[:120], '；'.join('%s %s | %s' % (f, str(x)[:40], str(y)[:40]) for f, x, y in diff)))
