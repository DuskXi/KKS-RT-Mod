"""显存线 2026-12-12：同一局里两个时刻的普查差在哪：渲染贴图（rtledger CSV，按来源 / 尺寸 / 格式 / 谁在用分组）和普通贴图
（textures CSV，按名字 / 尺寸 / 格式）。只比普查真正刷新过的时刻（取窗口内最后一次普查）。

    python tools/vram/census_diff.py <性能目录> <时间窗 A 起> <A 止> <B 起> <B 止>     （UTC 的 HH:MM:SS）
"""
import collections
import csv
import glob
import os
import sys


def newest(folder, pattern):
    files = sorted(glob.glob(os.path.join(folder, pattern)), key=os.path.getmtime)
    return files[-1] if files else None


def last_time(rows, a, b):
    ts = [r['time'] for r in rows if a <= r['time'] <= b]
    return ts[-1] if ts else None


def table(rows, t, key):
    out = collections.defaultdict(lambda: [0.0, 0])
    for r in rows:
        if r['time'] == t:
            k = key(r)
            if k is None:
                continue
            out[k][0] += float(r.get('mb') or 0)
            out[k][1] += int(float(r.get('count') or 0))
    return out


def diff(title, A, B, top=12):
    total = sum(v[0] for v in B.values()) - sum(v[0] for v in A.values())
    print('\n%s：合计差 %+.0f MB（A %.0f → B %.0f）' % (title, total, sum(v[0] for v in A.values()), sum(v[0] for v in B.values())))
    ds = sorted(((B.get(k, [0, 0])[0] - A.get(k, [0, 0])[0], B.get(k, [0, 0])[1] - A.get(k, [0, 0])[1], k) for k in set(A) | set(B)),
                key=lambda x: -abs(x[0]))
    for d, n, k in ds[:top]:
        if abs(d) >= 1:
            print('  %+7.0f MB（%+d 张） %s' % (d, n, ' | '.join(str(x)[:70] for x in k)))


def main():
    folder, a0, a1, b0, b1 = sys.argv[1:6]
    rt = list(csv.DictReader(open(newest(folder, 'rtledger_*.csv'), encoding='utf-8-sig')))
    tex = list(csv.DictReader(open(newest(folder, 'textures_*.csv'), encoding='utf-8-sig')))
    ta, tb = last_time([r for r in rt if r['section'] == 'total'], a0, a1), last_time([r for r in rt if r['section'] == 'total'], b0, b1)
    print('渲染贴图普查时刻：A %s，B %s' % (ta, tb))
    key = lambda r: (r['maker'], r['size'], r['kind'], r['hold']) if r['section'] == 'rt' else None
    diff('渲染贴图（来源 | 尺寸 | 格式 | 谁在用）', table(rt, ta, key), table(rt, tb, key))
    xa, xb = last_time(tex, a0, a1), last_time(tex, b0, b1)
    print('\n普通贴图普查时刻：A %s，B %s（清单只列大的和重复的）' % (xa, xb))
    key = lambda r: (r['name'], r['size'], r['kind']) if r['size'] and not r['kind'].startswith('RT') and 'sum' not in r['size'] else None
    diff('普通贴图（名字 | 尺寸 | 格式）', table(tex, xa, key), table(tex, xb, key))


if __name__ == '__main__':
    main()
