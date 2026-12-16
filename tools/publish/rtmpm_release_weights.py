"""发布用的 RTMPM 权重：只留运行时读的部分，去掉训练用的部分和本机路径（原文件不动）。

    <RTMPM venv>\\Scripts\\python.exe -I tools/publish/rtmpm_release_weights.py <原权重.pt> <输出.pt>

运行时（rtmpm.runtime 的 session.py / sim.py / fast_step.py）只读 ck["cfg"] 和 ck.get("teacher") or ck["model"]。
这里留下 cfg、teacher（没有时 model）、iteration；优化器状态、随机数状态、课程表、规划器等训练用的字段去掉。
cfg 里的字符串若是绝对路径（训练时的输出目录），换成从 runs/ 起的相对写法。最后核对：
网络参数逐个张量完全相同，cfg 除被改写的路径外完全相同，输出文件里不含本机用户名。
"""
import os
import sys

import torch


def relative(path):
    p = path.replace('\\', '/')
    return p[p.index('runs/'):] if 'runs/' in p else os.path.basename(p)


def scrub(o, changed, where=''):
    if isinstance(o, dict):
        return {k: scrub(v, changed, where + '/' + str(k)) for k, v in o.items()}
    if isinstance(o, list):
        return [scrub(v, changed, '%s[%d]' % (where, i)) for i, v in enumerate(o)]
    if isinstance(o, tuple):
        return tuple(scrub(v, changed, '%s[%d]' % (where, i)) for i, v in enumerate(o))
    if isinstance(o, str) and (len(o) > 2 and o[1] == ':' or o.startswith(('/', '\\\\'))):
        changed.append(where)
        return relative(o)
    return o


def main():
    src, dst = sys.argv[1], sys.argv[2]
    ck = torch.load(src, map_location='cpu', weights_only=False)
    net_key = 'teacher' if ck.get('teacher') else 'model'
    changed = []
    out = {'cfg': scrub(ck['cfg'], changed, '/cfg'), net_key: ck[net_key], 'iteration': ck.get('iteration')}
    if net_key == 'teacher':
        out['model'] = None  # the loaders read ck["model"] only without a teacher; kept as a key for older readers
    dropped = sorted(k for k in ck if k not in out)
    os.makedirs(os.path.dirname(os.path.abspath(dst)), exist_ok=True)
    torch.save(out, dst)

    # 核对
    back = torch.load(dst, map_location='cpu', weights_only=False)
    a, b = ck[net_key], back[net_key]
    assert a.keys() == b.keys(), 'network keys differ'
    for k in a:
        if torch.is_tensor(a[k]):
            assert torch.equal(a[k], b[k]) and a[k].dtype == b[k].dtype, 'tensor differs: ' + k
    def same(x, y, where=''):
        if isinstance(x, dict):
            assert x.keys() == y.keys(), where
            for k in x:
                same(x[k], y[k], where + '/' + str(k))
        elif isinstance(x, (list, tuple)):
            assert len(x) == len(y), where
            for i, (p, q) in enumerate(zip(x, y)):
                same(p, q, '%s[%d]' % (where, i))
        elif where not in changed:
            assert x == y or (x != x and y != y), 'cfg differs at ' + where
    same(ck['cfg'], back['cfg'], '/cfg')
    data = open(dst, 'rb').read().lower()
    user = os.environ.get('USERNAME', '').lower().encode()
    assert not user or (user not in data and user.decode().encode('utf-16le') not in data), 'the user name is still in the file'
    print('网络参数：%s，%d 个张量逐个相同' % (net_key, sum(1 for k in a if torch.is_tensor(a[k]))))
    print('cfg 里改写的路径：%s' % (', '.join(changed) or '无'))
    print('去掉的训练字段：%s' % ', '.join(dropped))
    print('大小：%.1f MB -> %.1f MB' % (os.path.getsize(src) / 1e6, os.path.getsize(dst) / 1e6))


if __name__ == '__main__':
    main()
