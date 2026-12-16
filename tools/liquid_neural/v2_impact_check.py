"""液体线：射流打在皮肤上留不留得住（不带游戏）。一股射流斜着打到平面上，平面可以静止、沿面内往复、沿法线往复
（H 动作里身体在动），量 2 秒后留在落点附近的比例。回答"游戏里腹部留不住"是液体、冲击还是身体运动造成的（2026-12-13）。

    python -I v2_impact_check.py [--speeds 1.5,3] [--tilt 20]

通过 gpu_slot.py 跑。打印中文表格。
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import math
import os
import sys
import time

os.environ['CUBLAS_WORKSPACE_CONFIG'] = ':0:0'
os.environ.setdefault('TRITON_DEFAULT_FP_FUSION', '1')
os.environ.setdefault('TRITON_CACHE_DIR', os.path.join(os.path.expanduser('~'), '.cache', 'rtmpm_triton'))
PKG = kks_paths.sibling(r'rtmpm_fix\release\pkg\rtmpm_v02_semen')
sys.path.insert(0, os.environ.get('RTMPM_SRC') or os.path.join(PKG, 'src'))  # RTMPM_SRC: another source tree (a dev build)
FILM = {'film_limit': True} if os.environ.get('RTMPM_FILM') else {}  # RTMPM_FILM=1: the optional wall-film limiter


def main():
    sys.stdout.reconfigure(encoding='utf-8')
    ap = argparse.ArgumentParser(description='射流冲击对照')
    ap.add_argument('--speeds', default='1.5,3')
    ap.add_argument('--tilt', type=float, default=20.0, help='平面倾角（度）')
    ap.add_argument('--incidence', type=float, default=45.0, help='射流与法线的夹角（度）')
    ap.add_argument('--ml', type=float, default=3.0)
    ap.add_argument('--seconds', type=float, default=2.0)
    ap.add_argument('--device', default='cuda')
    a = ap.parse_args()
    import warnings

    warnings.simplefilter('ignore')
    import rtmpm.runtime  # noqa: F401
    import torch
    from rtmpm.runtime.session import LIQUIDS, LiquidSession

    rl = dict(density=1020.0, viscosity=30.0, viscosity_inf=0.05, cross_time=20.0, flow_index=0.2, polymer_viscosity=2000.0,
              relaxation_time=100.0, network_yield=18.9, surface_tension=0.06, adhesion=21.3)
    liquids = [('规则文件全套', rl), ('semen_nv', dict(LIQUIDS['semen_nv']))]
    if os.environ.get('IMPACT_SPLIT'):  # which of the rules' values lifts the resting liquid off the plane: one left out at a time, at rest only
        zero = {'去掉表面张力': {'surface_tension': 0.0}, '去掉粘附': {'adhesion': 0.0}, '去掉弹性网络': {'polymer_viscosity': 0.0, 'relaxation_time': 0.0},
                '去掉网络屈服': {'network_yield': 0.0}, '去掉屈服': {'yield_stress': 0.0}, '黏度 3': {'viscosity': 3.0}}
        liquids = [('规则文件全套', rl)] + [(k, dict(rl, **v)) for k, v in zero.items()]
    moves = [('静止', 0.0, None), ('面内往复 2 cm 1.5 Hz', 0.02, 't'), ('法向往复 2 cm 1.5 Hz', 0.02, 'n')]
    if os.environ.get('IMPACT_SPLIT'):
        moves = moves[:1]
    DX, W = 0.004, 0.015625
    weights = os.path.join(PKG, 'weights', 's1_moving_v0.2_1600000.pt')
    th, inc = math.radians(a.tilt), math.radians(a.incidence)
    print('射流冲击对照：%.1f mL，直径 6 mm 的射流与法线成 %.0f° 打在倾角 %.0f° 的平面上（顺坡方向），停射后 %.1f 秒' % (a.ml, a.incidence, a.tilt, a.seconds))
    print('%-14s %-22s %6s %12s %14s %14s %10s' % ('液体', '平面', '射速', '留在面上%', '落点6cm内%', '重心离落点mm', '最远mm'))
    for lname, lp in liquids:
        for mname, amp, mdir in moves:
            for sp in [float(x) for x in a.speeds.split(',')]:
                s = LiquidSession(weights, origin=(-0.4, -0.4 + 0.25 * DX, -0.4), size=(0.8, 0.8, 0.8), solid_box=(0.7, 0.5, 0.5),
                                  capacity=2048, liquid=lp, window=W, device=a.device, **FILM)
                s.solids.place((-0.35, -0.25, -0.25))
                nodes = s.solids.nodes()
                dev = nodes.device
                n = torch.tensor([math.sin(th), math.cos(th), 0.0], device=dev)
                down = torch.tensor([math.cos(th), -math.sin(th), 0.0], device=dev)
                zax = torch.tensor([0.0, 0.0, 1.0], device=dev)
                jd = -math.cos(inc) * n + math.sin(inc) * down  # 射流方向：朝向平面并顺坡
                src = 0.08 * n - 0.08 * math.tan(inc) * down    # 喷口：落点在原点
                g = torch.arange(-0.003, 0.003 + 1e-9, DX / 2, device=dev)
                disc = torch.stack(torch.meshgrid(g, g, indexing='ij'), -1).reshape(-1, 2)
                disc = disc[disc.norm(dim=-1) <= 0.003]
                e1 = torch.linalg.cross(jd, zax); e1 = e1 / e1.norm()
                per_slice = disc.shape[0]
                total = int(a.ml * 1e-6 / (DX / 2) ** 3)
                added, t, om, travel = 0, 0.0, 2 * math.pi * 1.5, 0.0
                steps_after = None
                while True:
                    off = amp * math.sin(om * t) if mdir else 0.0
                    vel = amp * om * math.cos(om * t) if mdir else 0.0
                    if mdir == 'n':
                        s.solids.fill((nodes * n).sum(-1) - off, velocity=(n * vel).tolist())
                    elif mdir == 't':
                        s.solids.fill((nodes * n).sum(-1), velocity=(down * vel).tolist())
                    else:
                        s.solids.fill((nodes * n).sum(-1))
                    if added < total:
                        travel += sp * W
                        k = int(travel / (DX / 2))
                        travel -= k * DX / 2
                        if k:
                            along = torch.arange(k, device=dev).float() * DX / 2
                            x = (src[None, None] + along[:, None, None] * jd[None, None] + disc[None, :, 0:1] * e1[None] + disc[None, :, 1:2] * zax[None]).reshape(-1, 3)
                            x = x[:max(total - added, 0)]
                            s.add(x, jd[None].expand(x.shape[0], 3) * sp)
                            added += x.shape[0]
                    elif steps_after is None:
                        steps_after = round(a.seconds / W)
                    s.step()
                    t += W
                    if steps_after is not None:
                        steps_after -= 1
                        if steps_after <= 0:
                            break
                x = s.positions()
                off = amp * math.sin(om * t) if mdir else 0.0
                hgt = (x * n).sum(-1) - (off if mdir == 'n' else 0.0)
                on = hgt < 5 * DX
                r = x - (x * n).sum(-1, keepdim=True) * n - (down * off if mdir == 't' else 0.0)
                rr = r.norm(dim=-1)
                print('%-14s %-22s %5.1f %12.0f %14.0f %14.1f %10.0f' % (lname, mname, sp, 100.0 * int(on.sum()) / max(added, 1),
                      100.0 * int((on & (rr < 0.06)).sum()) / max(added, 1), float(r[on].mean(0).norm()) * 1e3 if on.any() else -1, float(rr[on].max()) * 1e3 if on.any() else -1))
                print('      留在面上的粒子离面高度 mm：p10 %.1f / 中位 %.1f / p90 %.1f / 最大 %.1f（单层 8 µL 的液滴约 0.6；dx = 4 mm）' % (*[float(v) * 1e3 for v in torch.quantile(hgt[on], torch.tensor([0.1, 0.5, 0.9], device=dev))], float(hgt[on].max()) * 1e3))
                del s
    print('说明：真实的凝块带着切向速度落下会滑一小段再停；"落点 6 cm 内"低说明落下后继续流走或被甩开。')
    return 0


if __name__ == '__main__':
    t0 = time.time()
    code = main()
    print('用时 %.0f 秒' % (time.time() - t0))
    sys.exit(code)
