"""WP9 9E：场景要的资源提前交给 Unity 的后台载入线程，主线程能省多少（Loader/Prefetch.cs）。

    python tools/standalone/kksr/trials/prefetch_trial.py [人数，默认 4]

三局，各自新进程、同一组人、民宿外：
  A 记清单：场景期间游戏经 AssetBundleManager.LoadAsset 要到的资源（去重），进场景的用时
  B 标题处把清单同步读一遍：主线程用时（现在游戏就是这样读的）
  C 标题处把清单一次交给 LoadAssetAsync：墙钟、主线程在 UpdatePreloading 里的时间、最长一帧；再逐个用游戏的函数要一遍，
    核对拿到的正是预取的那个对象；然后进同一个场景，看用时
"""
import json
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
import assemble  # noqa: E402
import reference  # noqa: E402
from reference import request  # noqa: E402

people = int(sys.argv[1]) if len(sys.argv) > 1 else 4
load = 'heavy' if people > 4 else 'light'
out = {}
items = None


def timing(folder, name):
    d = os.path.join(folder, name)
    request(folder, 'request', {'id': name, 'out': d, 'sections': ['timing'], 'reset': True})
    t = json.load(open(os.path.join(d, 'timing.json'), encoding='utf-8'))
    return t.get('timing', t)


def scene(b, s, name):
    timing(s.folder, 'reset_' + name)
    t = time.time()
    b.scene(name, member=reference._members(people), settle=0, staybefore=0, **reference.MINSHUKU)
    took = time.time() - t - sum(w for _, w in s.times.get('loading_waits', []) if _ == 'scene')
    d = timing(s.folder, 'scene_' + name)
    asset = sum(m['selfMs'] for m in d['methods'] if 'AssetBundle::LoadAsset(' in m['method'])
    return {'s': round(took, 1), 'LoadAsset净ms': round(asset), '阶段': {x['system'].split('.')[-1]: round(x['ms']) for x in d['phases']['systems'][:6]}}


for arm in 'ABC':
    s = Session(load=load, idle=300, fast=True).start()
    with Bot(session=s, name='prefetch_' + arm) as b:
        b.title()
        r = {}
        if arm == 'A':
            items = os.path.join(s.folder, 'items.tsv')
            assemble.host(s.folder, 'prefetchRecord', on=True)
            r['场景'] = scene(b, s, 'A')
            r['清单'] = assemble.host(s.folder, 'prefetchRecord', file=items)
        else:
            timing(s.folder, 'reset_run')
            r['读清单'] = assemble.host(s.folder, 'prefetchRun', timeout=300, file=items, mode='sync' if arm == 'B' else 'async')
            p = timing(s.folder, 'run')['phases']
            r['期间主线程阶段ms'] = {x['system']: round(x['ms']) for x in p['systems'][:5]}
            r['最长一帧ms'] = p['longestMs']
            if arm == 'C':
                r['核对'] = assemble.host(s.folder, 'prefetchRun', timeout=300, file=items, mode='check')
            r['场景'] = scene(b, s, arm)
    s.close()
    r['会话'] = s.folder
    out[arm] = r
    print(arm, json.dumps(r, ensure_ascii=False, indent=1), flush=True)
json.dump(out, open(os.path.join(s.folder, 'prefetch_trial.json'), 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
