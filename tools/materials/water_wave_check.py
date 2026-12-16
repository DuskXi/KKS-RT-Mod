# 数值核对：解析波（与 RtShaders.hlsl / RoomWater.shader 同式）的总坡度方差，与掠射角下倒影方向的分布
import numpy as np
def spectrum(wind, fetch):
    k1 = 1500.0; kOpen = 9.81 / wind**2
    k0 = min(max(kOpen, 2*np.pi/(0.1*fetch)), k1*0.5)
    return k0, (0.003 + 0.00512*wind) * np.clip(np.log(k1/k0)/np.log(k1/kOpen), 0, 1)
def slopes(xz, t, k0, s2, kw, wind=(0.8, 0.6)):
    k1 = 1500.0; span = np.log(k1/k0); step = span/12; share = np.sqrt(2*s2*step/span)
    out = np.zeros(xz.shape[:-1] + (2,))
    for i in range(12):
        lk = np.log(k0) + (i+0.5)*step; keep = np.clip((np.log(kw)-lk)/step + 0.5, 0, 1)
        if keep <= 0: break
        k = np.exp(lk); turn = ((i*0.6180340) % 1 - 0.5)*2.443461
        c, s = np.cos(turn), np.sin(turn); d = np.array([wind[0]*c - wind[1]*s, wind[0]*s + wind[1]*c])
        om = np.sqrt(9.81*k + 7.28e-5*k**3)
        ph = k*(xz @ d) - om*t + i*2.3999632
        out += d * (share*keep*np.cos(ph))[..., None]
    return out
rng = np.random.default_rng(1)
xz = rng.uniform(-500, 500, (200000, 2))
for wind, fetch, name in ((4.0, 1000.0, '海（风 4 m/s）'), (4.0, 12.0, '室外泳池（风 4 m/s，短边 12 m）'), (0.5, 6.0, '室内（0.5 m/s）')):
    k0, s2 = spectrum(wind, fetch)
    sl = slopes(xz, 3.0, k0, s2, 1e9)
    print('%s：峰值波长 %.2f m，谱的总坡度方差 %.4f，12 条波合计 %.4f' % (name, 2*np.pi/k0, s2, np.mean(np.sum(sl**2, -1))))
# 掠射角：眼高 1.6 m 看 30 m 外的海面，视线俯角约 3°；平镜的倒影仰角 = 3°，有波时倒影仰角的分布
k0, s2 = spectrum(4.0, 1000.0)
sl = slopes(xz, 3.0, k0, s2, np.pi/0.05)  # 像素足迹约 5 cm：看得见的波
v = np.array([0.0, -np.sin(np.radians(3)), np.cos(np.radians(3))])
n = np.stack([-sl[:, 0], np.ones(len(sl)), -sl[:, 1]], -1); n /= np.linalg.norm(n, axis=-1, keepdims=True)
r = v - 2*np.sum(v*n, -1, keepdims=True)*n
flat = r[:, 1] < 0.02
r[flat] = v*[1, -1, 1]
el = np.degrees(np.arcsin(r[:, 1]))
print('看得见的波下，倒影仰角：中位 %.1f°，四分位 %.1f° – %.1f°，高于 10° 的占 %.0f%%（平镜一律 3°）' % (
    np.median(el), *np.percentile(el, [25, 75]), 100*np.mean(el > 10)))

# 背对镜头的波面怎么处理：A 平镜（现在）；B 把沿视线方向的坡度翻过来（看得见的是朝向镜头的那一面）；
# 参照：可见法线分布（Heitz 2014）——按 max(0, 朝向镜头程度) 加权，且只取反射到水面以上的
def elev(sl, mode):
    sl = sl.copy()
    vxz = v[[0, 2]] / np.linalg.norm(v[[0, 2]])
    n = np.stack([-sl[:, 0], np.ones(len(sl)), -sl[:, 1]], -1); n /= np.linalg.norm(n, axis=-1, keepdims=True)
    r = v - 2*np.sum(v*n, -1, keepdims=True)*n
    bad = r[:, 1] < 0.02
    if mode == 'B':
        along = sl[bad] @ vxz
        sl[bad] -= 2*along[:, None]*vxz[None, :]
        n = np.stack([-sl[:, 0], np.ones(len(sl)), -sl[:, 1]], -1); n /= np.linalg.norm(n, axis=-1, keepdims=True)
        r = v - 2*np.sum(v*n, -1, keepdims=True)*n
        bad = r[:, 1] < 0.02
    r[bad] = v*[1, -1, 1]
    w = np.ones(len(r))
    if mode == 'ref':
        w = np.maximum(0, -np.sum(v*n, -1)) * (~bad)
    return np.degrees(np.arcsin(np.clip(r[:, 1], -1, 1))), w
for mode, name in (('A', '平镜兜底（现在）'), ('B', '翻转沿视线的坡度'), ('ref', '可见法线分布（参照）')):
    e, w = elev(sl, mode)
    o = np.argsort(e); cw = np.cumsum(w[o]) / w.sum()
    q = lambda p: e[o][np.searchsorted(cw, p)]
    # 傍晚天空简化：亮度随仰角指数下降，地平线 1，每升 10° 降一半（只为比较相对亮度）
    sky = np.sum(w * 0.5 ** (np.maximum(e, 0) / 10)) / w.sum()
    print('%s：倒影仰角中位 %.1f°，四分位 %.1f° – %.1f°，高于 10° 的 %.0f%%，相对天空亮度 %.2f' % (name, q(0.5), q(0.25), q(0.75), 100*np.sum(w*(e > 10))/w.sum(), sky))

# 海面平均亮度三种算法（同一个简化傍晚天空：地平线最亮，每升 H 度减半）：
#   真值：按可见法线加权（投影面积 max(0, 朝向镜头程度)/n_y），逐个波面的菲涅耳 × 它映到的天空；倒影钻进水里的面不计
#   参照（渲染器的"按总坡度"开关）：总坡度下的平均反射率（Karis 拟合）× 可见法线分布下的平均天空——两者分开平均
#   波（翻转后）：水面上均匀取点，逐点菲涅耳 × 天空；背对镜头的面把沿视线的坡度翻过来
def karis(alpha, cos_v):
    rough = np.sqrt(alpha)
    r = rough * np.array([-1.0, -0.0275, -0.572, 0.022]) + np.array([1.0, 0.0425, 1.04, -0.04])
    a004 = min(r[0] * r[0], 2 ** (-9.28 * cos_v)) * r[0] + r[1]
    ab = np.array([-1.04, 1.04]) * a004 + r[2:]
    return np.clip(0.02 * ab[0] + ab[1], 0, 1)
def fres(c):
    return 0.02 + 0.98 * (1 - np.clip(c, 0, 1)) ** 5
def three(dep, half, sl):
    v = np.array([0.0, -np.sin(np.radians(dep)), np.cos(np.radians(dep))])
    sky = lambda e: 0.5 ** (np.maximum(e, 0) / half)
    def refl(s):
        n = np.stack([-s[:, 0], np.ones(len(s)), -s[:, 1]], -1); n /= np.linalg.norm(n, axis=-1, keepdims=True)
        r = v - 2 * np.sum(v * n, -1, keepdims=True) * n
        return n, r
    n, r = refl(sl)
    ok = r[:, 1] >= 0.02
    e = np.degrees(np.arcsin(np.clip(r[:, 1], -1, 1)))
    w = np.maximum(0, -np.sum(v * n, -1)) / n[:, 1] * ok
    cosm = -np.sum(v * n, -1)
    truth = np.sum(w * fres(cosm) * sky(e)) / w.sum()
    ref = karis(np.sqrt(np.mean(np.sum(sl ** 2, -1))), np.sin(np.radians(dep))) * np.sum(w * sky(e)) / w.sum()
    s2 = sl.copy()
    vxz = np.array([0.0, 1.0])
    along = s2 @ vxz
    bad = ~ok
    s2[bad] -= 2 * along[bad, None] * vxz[None, :]
    n2, r2 = refl(s2)
    flat = r2[:, 1] < 0.02
    n2[flat] = [0, 1, 0]; r2[flat] = v * [1, -1, 1]
    e2 = np.degrees(np.arcsin(np.clip(r2[:, 1], -1, 1)))
    waves = np.mean(fres(-np.sum(v * n2, -1)) * sky(e2))
    return truth, ref, waves
print('\n海面平均亮度（相对地平线天空）：俯角 / 天空减半角度 → 真值、参照、波；参照和波各比真值差几档')
for half in (10.0, 5.0):
    for dep in (2.0, 4.0, 8.0):
        t, rf, wv = three(dep, half, sl)
        print('  俯角 %4.1f°，每 %2.0f° 减半：真值 %.3f，参照 %.3f（%+.2f 档），波 %.3f（%+.2f 档）' % (
            dep, half, t, rf, np.log2(rf / t), wv, np.log2(wv / t)))
