"""液体线：挂壁对照（不带游戏）。同一团液体放在斜面上，换不同的液体参数，量 2 秒内沿斜面下滑多少、离开斜面多少。
用来回答"为什么没挂住：物理参数对接了没有"（2026-12-13）。直接用包的 LiquidSession，不经过 sidecar。

    python -I v2_hang_check.py [--angles 45,75] [--ml 3] [--seconds 2]

通过 gpu_slot.py 跑（显存约 2 GB）。打印中文表格。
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
    ap = argparse.ArgumentParser(description='挂壁对照')
    ap.add_argument('--angles', default='45,75')
    ap.add_argument('--ml', type=float, default=3.0)
    ap.add_argument('--seconds', type=float, default=2.0)
    ap.add_argument('--device', default='cuda')
    ap.add_argument('--only', default='')
    a = ap.parse_args()
    import warnings

    warnings.simplefilter('ignore')
    import rtmpm.runtime  # noqa: F401
    import torch
    from rtmpm.runtime.session import LIQUIDS, LiquidSession

    nv = dict(LIQUIDS['semen_nv'])
    # 游戏规则文件 rules/kksrt-default/body-fluids.yaml 里精液的值：屈服 3.9 Pa、表面张力 0.060 N/m
    variants = [
        ('semen_nv（现在用的）', nv),
        ('semen_nv + 表面张力 0.06', dict(nv, surface_tension=0.06)),
        ('semen_nv + 粘附 100 Pa', dict(nv, adhesion=100.0)),
        ('semen_nv + 表面张力 0.06 + 粘附 100 Pa', dict(nv, surface_tension=0.06, adhesion=100.0)),
        ('semen_nv + 表面张力 0.06 + 粘附 1000 Pa', dict(nv, surface_tension=0.06, adhesion=1000.0)),
        ('semen_nv，屈服 3.9 Pa（规则文件的实测值）', dict(nv, yield_stress=3.9)),
        ('semen（包里的完整凝块）', dict(LIQUIDS['semen'])),
        ('semen + 粘附 100 Pa', dict(LIQUIDS['semen'], adhesion=100.0)),
    ]
    # 游戏规则文件的全部物性（sidecar 的 rules_liquid 同一套映射）
    rl = dict(density=1020.0, viscosity=30.0, viscosity_inf=0.05, cross_time=20.0, flow_index=0.2, polymer_viscosity=2000.0,
              relaxation_time=100.0, network_yield=18.9, surface_tension=0.06, adhesion=21.3)
    variants += [('规则文件全套（网络屈服 15+3.9，粘附 21 Pa）', rl),
                 ('规则文件全套，不带粘附', {k: v for k, v in rl.items() if k != 'adhesion'}),
                 ('规则文件全套，断裂应力 40（网络屈服 43.9）', dict(rl, network_yield=43.9))]
    if a.only:
        variants = [v for v in variants if a.only in v[0]]
    DX, W = 0.004, 0.015625
    weights = os.path.join(PKG, 'weights', 's1_moving_v0.2_1600000.pt')
    print('挂壁对照：%.1f mL 的一团放在斜面上（贴着表面，静止），%.1f 秒后；摩擦用包的默认值（完全粘住）' % (a.ml, a.seconds))
    print('%-44s %6s %14s %14s %12s %10s' % ('液体参数', '倾角', '沿斜面下滑mm', '离面最远mm', '掉出斜面%', '平均厚mm'))
    for name, lp in variants:
        for ang in [float(x) for x in a.angles.split(',')]:
            th = math.radians(ang)
            s = LiquidSession(weights, origin=(-0.3, -0.3 + 0.25 * DX, -0.3), size=(0.6, 0.6, 0.6), solid_box=(0.5, 0.5, 0.5),
                              capacity=1024, liquid=lp, window=W, device=a.device, **FILM)
            s.solids.place((-0.25, -0.25, -0.25))
            nodes = s.solids.nodes()
            dev = nodes.device
            # 斜面：过原点，法线 (sinθ, cosθ, 0)（θ=0 是水平面），固体在法线反方向，厚度无限
            n = torch.tensor([math.sin(th), math.cos(th), 0.0], device=dev)
            down = torch.tensor([math.cos(th), -math.sin(th), 0.0], device=dev)  # 沿斜面向下
            phi = (nodes * n).sum(-1)
            s.solids.fill(phi)
            # 一团液体：半球形贴在面上，粒子间距半格
            vol = a.ml * 1e-6
            R = (3 * vol / (2 * math.pi)) ** (1 / 3)
            g = torch.arange(-R, R + 1e-9, DX / 2, device=dev)
            P = torch.stack(torch.meshgrid(g, g, g, indexing='ij'), -1).reshape(-1, 3)
            # 局部坐标：第 0 轴沿斜面向下，第 1 轴沿法线，第 2 轴 z
            keep = (P.norm(dim=-1) <= R) & (P[:, 1] > 0)
            P = P[keep]
            x0 = P[:, 0:1] * down + (P[:, 1:2] + 0.3 * DX) * n + P[:, 2:3] * torch.tensor([0.0, 0.0, 1.0], device=dev)
            s.add(x0)
            n0 = s.n
            c0 = s.positions().mean(0)
            for _ in range(round(a.seconds / W)):
                s.step()
            x = s.positions()
            if s.n == 0:
                print('%-44s %5.0f° %14s %14s %12.0f %10s' % (name, ang, '-', '-', 100.0, '-'))
                continue
            along = float(((x - c0) * down).sum(-1).mean()) * 1e3
            off = (x * n).sum(-1)
            print('%-44s %5.0f° %14.1f %14.1f %12.0f %10.2f' % (name, ang, along, float(off.max()) * 1e3,
                                                             100.0 * (n0 - s.n) / max(n0, 1), float(off.mean()) * 2e3))
            del s
            torch.cuda.empty_cache() if dev.type == 'cuda' else None
    print('说明：下滑越小越挂得住；"离面最远"远大于厚度说明液体从面上脱开掉下去了。')
    return 0


if __name__ == '__main__':
    t0 = time.time()
    code = main()
    print('用时 %.0f 秒' % (time.time() - t0))
    sys.exit(code)
