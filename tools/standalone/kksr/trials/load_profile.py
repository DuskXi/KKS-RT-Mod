"""一次载入的主线程时间花在哪（WP9 9E）：各函数的净时间（不含里面被计时的函数）加每帧按 Unity 阶段的时间，对得上总数。

    python tools/standalone/kksr/trials/load_profile.py [人数，默认 4] [载入次数，默认 2] [环境变量，逗号分隔，如 KKSBOT_INSTANCE_CACHE=0]

一个会话，民宿外白天，每次从标题进。settle=0：只量载入，不量落定。结果打印并写 <会话>/load_profile.json。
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
for kv in (sys.argv[3].split(',') if len(sys.argv) > 3 else []):
    os.environ.update([kv.split('=', 1)])
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request  # noqa: E402

people = int(sys.argv[1]) if len(sys.argv) > 1 else 4
loads = int(sys.argv[2]) if len(sys.argv) > 2 else 2
s = Session(load='heavy' if people > 4 else 'light', idle=300, fast=True).start()
rows = []


def timing(name, reset):
    out = os.path.join(s.folder, name)
    request(s.folder, 'request', {'id': name, 'out': out, 'sections': ['timing'], 'reset': reset})
    d = json.load(open(os.path.join(out, 'timing.json'), encoding='utf-8'))
    return d.get('timing', d)


with Bot(session=s, name='load_profile') as b:
    for i in range(loads):
        b.title()
        timing('reset%d' % i, True)
        t = time.time()
        b.scene('lp%d' % i, member=reference._members(people), settle=0, staybefore=0, **reference.MINSHUKU)
        took = time.time() - t
        d = timing('load%d' % i, True)
        rows.append({'load': i, 'seconds': took, 'timing': d})
        p = d['phases']
        print('\n第 %d 次载入，%d 人：%.1f s（bot 命令），%d 帧，最长一帧 %.0f ms，超过 50/100/250/1000 ms 的帧 %s' % (
            i + 1, people, took, p['frames'], p['longestMs'], p['framesOver50_100_250_1000ms']))
        total = sum(x['ms'] for x in p['systems'])
        print('  主线程按阶段，合计 %.1f s：' % (total / 1000))
        for x in p['systems'][:10]:
            print('    %7.0f ms  %s（最长 %.0f）' % (x['ms'], x['system'], x['maxMs']))
        print('  渲染按相机（剔除含各插件的渲染前工作）：')
        for c in p.get('cameras', [])[:6]:
            print('    剔除 %6.0f ms（最长 %.0f，在 %.0f）  渲染 %6.0f ms（最长 %.0f，在 %.0f）  %d 次  %s' % (
                c['cullMs'], c['maxCullMs'], c['maxCullAt'], c['renderMs'], c['maxRenderMs'], c['maxRenderAt'], c['calls'], c['camera']))
        # 逐帧时间线：60 ms 以上的帧单独列，连着的短帧合成一行（那多半是在等）
        print('  时间线（起 ms，时长 ms，L = 游戏自称在载入）：')
        run = None
        for at, ms, loading, top in p.get('trace', []) + [[None, 1e9, 0, '']]:
            if ms < 60 and run and run[3] == loading:
                run[1] += ms
                run[2] += 1
                continue
            if run and run[2] and run[1] > 60:
                print('    %7.0f  %6.0f  %s %d 个短帧' % (run[0], run[1], 'L' if run[3] else ' ', run[2]))
            if at is None:
                break
            run = [at, ms, 1, loading] if ms < 60 else [at + ms, 0.0, 0, loading]
            if ms >= 60:
                print('    %7.0f  %6.0f  %s %s' % (at, ms, 'L' if loading else ' ', top))
        own = sorted(d['methods'], key=lambda m: -m['selfMs'])
        print('  被计时函数的净时间，合计 %.1f s：' % (sum(m['selfMs'] for m in own) / 1000))
        for m in own[:26]:
            print('    %7.0f ms  %6d 次  %s' % (m['selfMs'], m['calls'], m['method'][:110]))
s.close()
json.dump(rows, open(os.path.join(s.folder, 'load_profile.json'), 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
print('会话', s.folder)
