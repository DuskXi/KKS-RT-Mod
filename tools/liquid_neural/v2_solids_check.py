"""v0.2 sidecar 的固体对接自检（只用 CPU，不占显卡）：
直接导入 Sim，喂一块"向上运动的地板"的合成砖块，检查：
  1. 砖块写进 SolidBox 后，盒子节点上的 phi 等于真实距离；
  2. solids_at(t) 沿速度外推后，phi 等于地板在 t 时刻的真实距离（一阶，误差应远小于一格）；
  3. 水平滑动的地板不被外推（位移为 0）；
  4. 批内粒子出界被移除时，各帧按剩余粒子对齐（帧形状一致）。
用法：python -I v2_solids_check.py <sidecar 所在目录>
"""
import sys
import types

import numpy as np

sys.path.insert(0, sys.argv[1])
import rtmpm_sidecar_v2 as S  # noqa: E402

sys.path.insert(0, S.PKG + '/src')
a = types.SimpleNamespace(net_window=0.015625, weights=S.PKG + '/weights/s1_moving_v0.2_1600000.pt', box=[0.6, 0.6, 0.6],
                          sdf_box=[0.3, 0.3, 0.3], particles=400, liquid='semen_nv', dx=0.004, frames=1, guard='on', hold='on',
                          device='cpu', extrapolate='on')
sim = S.Sim(a)
sim.place([10.0, 3.0, -7.0])  # 喷口（游戏坐标）
dx, res, O = sim.dx, sim.res, sim.O
nt = [-(-r // 4) for r in res]
y0 = 2.5  # 地板高度


def bricks(vel):
    c = np.floor((np.array([10.0, y0, -7.0]) - O) / (4 * dx)).astype(int)
    g = np.stack(np.meshgrid(*[np.arange(c[i] - 4, c[i] + 5) for i in range(3)], indexing='ij'), -1).reshape(-1, 3)
    cq = np.stack(np.meshgrid(np.arange(5), np.arange(5), np.arange(5), indexing='ij'), -1).reshape(-1, 3)
    P = O + (g[:, None, :] * 4 + cq[None]) * dx
    vals = np.zeros((len(g), 125, 4), np.float32)
    vals[..., 0] = np.clip(P[..., 1] - y0, -S.BRICK_REACH, S.BRICK_REACH)
    vals[..., 1:4] = vel
    return ((g[:, 0] * nt[1] + g[:, 1]) * nt[2] + g[:, 2]).astype(np.uint32), vals


ok = True
tiles, vals = bricks([0.0, 0.2, 0.0])
used = sim.bricks(tiles, vals, 1.0)
sol = sim.s.solids
nodes = sol.nodes().reshape(-1, 3)
phi = sol.phi
true0 = (nodes[:, 1] - y0).clamp(-S.BRICK_REACH, S.BRICK_REACH)
m = phi != S.BRICK_REACH  # 有砖块的节点
m[sim.lin] = True
e0 = float((phi[sim.lin] - true0[sim.lin]).abs().max())
print('1. 砖块点数 %d，写入后 phi 最大误差 %.4f mm' % (used, e0 * 1e3))
ok &= e0 < 1e-5
sh = sim.solids_at(1.05)  # 追踪后 50 ms：地板上升 10 mm
near = (true0[sim.lin].abs() < 0.02)
true1 = nodes[sim.lin, 1] - (y0 + 0.2 * 0.05)
e1 = float((sol.phi[sim.lin] - true1)[near].abs().max())
print('2. 外推 50 ms（上升 10 mm）：最大位移 %.2f mm，表面附近 phi 最大误差 %.4f mm；vm 的距离列一致：%s' % (
    float(sh) * 1e3, e1 * 1e3, bool((sol.vm[sim.lin, 3] == sol.phi[sim.lin]).all())))
ok &= e1 < 0.1 * dx and abs(float(sh) - 0.01) < 1e-4
tiles, vals = bricks([0.3, 0.0, 0.0])
sim.bricks(tiles, vals, 2.0)
sh = sim.solids_at(2.1)
print('3. 水平滑动的地板，外推 100 ms：最大位移 %.3f mm（应为 0）' % (float(sh) * 1e3))
ok &= float(sh) < 1e-6
# 4. 一批里有粒子出界：一团在地板上，另一团放在格子边缘之外会被移除的位置
import torch  # noqa: E402

g = torch.arange(-3, 4) * 0.002
blob = torch.stack(torch.meshgrid(g, g, g, indexing='ij'), -1).reshape(-1, 3)
on_floor = blob + torch.tensor([10.0, y0 + 0.02, -7.0])
edge = blob[:50] + torch.tensor(O, dtype=torch.float32) + torch.tensor([0.3, 0.012, 0.3])  # 离格子底 3 格：下落后出界
n = sim.s.add(torch.cat([on_floor, edge]))
sim.birth = np.zeros(n)
fr, birth, st = sim.window(2.0, 0.125, 8, [], -1e9, (tiles, vals, 2.0), None)
print('4. 加入 %d 粒子，一批后剩 %d，移除 %d；帧形状 %s，全部有限：%s；贴在固体上的 %d' % (
    n, fr.shape[1], st['removed'], fr.shape, bool(np.isfinite(fr).all()), int((st['contact'] > 0.5).sum())))
ok &= fr.shape[0] == 9 and fr.shape[1] == on_floor.shape[0] and st['removed'] == 50 and np.isfinite(fr).all()
dy = fr[-1][:, 1].mean() - fr[0][:, 1].mean()
print('   留下的液体一批内平均高度变化 %.2f mm（落在地板上，不应穿过 y = %.3f：最低 %.4f）' % (dy * 1e3, y0, fr[-1][:, 1].min()))
ok &= fr[-1][:, 1].min() > y0 - 0.5 * dx
print('结果：%s' % ('全部通过' if ok else '有未通过项'))
