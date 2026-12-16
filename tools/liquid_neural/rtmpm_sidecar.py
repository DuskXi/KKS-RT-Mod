"""The liquid line, 2026-12-06: the neural large-step MPM (RTMPM v0.1 + the low-speed energy guard, the package
rtmpm_v01_guard) beside the game, as a process of its own on the same GPU.

What it is to do: the 125 ms tier, two-way sync done properly (one step is 125 ms: done badly it stutters), interpolated
where it must, its dynamic grid on without the whole room in the computation, 4 mm, semen the way the package suggests, rendered
with the standalone renderer. The package's runtime is PyTorch / CUDA (Triton kernels, CUDA graphs); the game's liquid is Rust +
D3D12. So the network runs here and the game talks to it over a local TCP socket (ampm_rt.rs neural worker):

  game -> here, once per window, a little ahead of time: the window's start (game clock), its length, the jets as they are
          (place, direction, speed, rate; the game's world, left-handed, y up), gravity, a clear
  here -> game: the liquid at the window's start and at n_caps - 1 times inside it and at its end (the network's own frames
          inside a window: its flow map gives them at no extra steps), each particle's birth time

The game draws, every frame, the liquid at its own time interpolated between the two frames round it (15.6 ms apart with
8 caps): no stutter from the 125 ms window. A jet's liquid for a whole window is laid at the window's start where it would be
had it left the nozzle at its time inside the window - behind the nozzle, on its way out (backwards along its path, gravity
included) - so the network moves a stream that leaves the nozzle continuously; the game draws a particle only once its birth
time has passed. What it moves through behind the nozzle is free space here (the male is not in the collision geometry).

Collision geometry: the heroine (body, face, eyes closed and signed by the generalised winding number; hair, accessories and the
room's meshes as thin shells) from the bridge's scene export ([Skin] Export the scene for the liquid line), still: v0.1 takes
static solids only (moving ones are the next model's). The signed distance is sampled on a node box round her (not the room)
at the start; the network's active set follows the liquid (the voxel-sparse backend: only voxels with liquid cost).
That export is only the start (the warm-up, the first window): from then on the game sends the body as it is each window
(12-06: the bridge's ray-traced bricks round the liquid - her, the male, the futon -, phi and the surface's velocity), written
into the same node box in place (NodeBoxSDF.bricks: the network's graph keeps its plan); moving walls as the package's
runtime takes them (runtime/sim.py KinematicSolid: pushed out, no velocity into the wall), the liquid on a surface stepped
in that surface's frame and moved with it (Sim.window: no slip).
Semen as the package suggests: shear-thinning + yield + thixotropy, no viscoelasticity (semen_nv; v0.1's polymer liquids
are not reliable). The guard (low-speed bodies only) after every window.

    <RTMPM venv>/Scripts/python.exe -I tools/liquid_neural/rtmpm_sidecar.py --export <scene_export_...> [--port 47613]
        [--dx 0.004] [--window 0.125] [--caps 8] [--guard low|all|off] [--pkg <rtmpm_v01_guard>]

The Warp signed-distance kernels and the exam's runner rule are the ones of kp/liquid_scene_tests/common.py (the same
project's offline tests of this network).
"""
from __future__ import annotations

import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import math
import os
import socket
import struct
import sys
import time

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
PKG = kks_paths.sibling(r'rtmpm_fix\release\pkg\rtmpm_v01_guard')
G = 9.81
REQ_MAGIC, RESP_MAGIC = 0x5154524B, 0x5254524B  # 'KRTQ', 'KRTR'
REQ_HEAD = struct.Struct('<IIddIIffII')  # magic, seq, t0, window, caps, flags, gravity, kill height, emitters, -
EMITTER = struct.Struct('<ii3f3ffff3fff')  # id, kind, pos, dir, rate, speed, spread, vel, its part of [t0 - W, t0]: a, b
#                                           (relative to t0, both <= 0)
RESP_HEAD = struct.Struct('<IIIiddffffIIfIffdddIIIIII')  # magic, n, frames, kind, t0, window, dx, volume, step ms, total ms,
#                                   active, guard scaled, guard min, removed, bricks ms, vmax, the lattice's origin in the game's
#                                   frame (its node (0, 0, 0)), its cells (res), the bricks used (tiles), -
# (12-06, two-way sync: the game world's state must reach the network's in time) the body from the game each
# window: flags bit 1, then after the jets u32 tiles and f64 the game time they were traced at, and per tile its index
# (u32, on the game-frame tile lattice: origin above, tiles of 4 cells, ceil(res / 4) a side) and its 5^3 corner points
# (phi, velocity x y z; f32, the game's frame) - the bridge's ray-traced solid bricks (LiquidAmpmBricks)
BRICK_HEAD = struct.Struct('<Id')
BRICK_REACH = 0.04  # (ampm_rt::BRICK_REACH: no solid within it)
SEMEN_NV = dict(density=1020.0, viscosity=1.2, flow_index=0.2, yield_stress=1.95, thixo_build_time=10.0,
                thixo_breakdown=0.1, thixo_strength=1.0)
LOG = None
WINLOG = None  # (every window: seq t0 particles active step_ms total_ms planned jets brick_points brick_age_ms on_solid
#                 pre_ms net_ms post_ms recv_ms)


def say(m):
    line = time.strftime('%H:%M:%S ') + m
    print(line, flush=True)
    if LOG:
        with open(LOG, 'a', encoding='utf-8') as f:
            f.write(line + '\n')


# ----------------------------------------------------------------------------------------------- the signed distance (Warp)
K = {}


def warp_kernels():
    import warp as wp

    wp.config.quiet = True
    wp.init()

    @wp.func
    def tri3(f: wp.array3d(dtype=float), g: wp.vec3, nx: int, ny: int, nz: int):
        x = wp.clamp(g[0], 0.0, float(nx - 1) - 1.0e-3)
        y = wp.clamp(g[1], 0.0, float(ny - 1) - 1.0e-3)
        z = wp.clamp(g[2], 0.0, float(nz - 1) - 1.0e-3)
        i = int(x)
        j = int(y)
        k = int(z)
        fx = x - float(i)
        fy = y - float(j)
        fz = z - float(k)
        c00 = f[i, j, k] * (1.0 - fx) + f[i + 1, j, k] * fx
        c10 = f[i, j + 1, k] * (1.0 - fx) + f[i + 1, j + 1, k] * fx
        c01 = f[i, j, k + 1] * (1.0 - fx) + f[i + 1, j, k + 1] * fx
        c11 = f[i, j + 1, k + 1] * (1.0 - fx) + f[i + 1, j + 1, k + 1] * fx
        c0 = c00 * (1.0 - fy) + c10 * fy
        c1 = c01 * (1.0 - fy) + c11 * fy
        return c0 * (1.0 - fz) + c1 * fz

    @wp.kernel
    def coarse_closed(closed: wp.uint64, lo: wp.vec3, h: float, maxd: float, out: wp.array3d(dtype=float)):
        i, j, k = wp.tid()
        p = lo + wp.vec3(float(i), float(j), float(k)) * h
        d = maxd
        q = wp.mesh_query_point_sign_winding_number(closed, p, maxd, 2.0, 0.5)
        if q.result:
            cp = wp.mesh_eval_position(closed, q.face, q.u, q.v)
            d = wp.length(p - cp) * q.sign
        out[i, j, k] = d

    @wp.kernel
    def fill_sdf(closed: wp.uint64, shell: wp.uint64, lo: wp.vec3, dx: float, ny: int, nz: int, start: int,
                 floor_y: float, shell_t: float, band: float, coarse: wp.array3d(dtype=float), clo: wp.vec3, ch: float,
                 cnx: int, cny: int, cnz: int, phi: wp.array(dtype=float), nrm: wp.array(dtype=wp.vec3)):
        # the narrow band: the exact distance to the nearest point (its sign by the winding number near the surface, by
        # the coarse field's elsewhere), the normal towards the nearest point; beyond the band the coarse value; then the
        # shells and the floor by min
        t = wp.tid()
        lin = start + t
        i = lin // (ny * nz)
        r = lin - i * ny * nz
        j = r // nz
        k = r - j * nz
        p = lo + wp.vec3(float(i), float(j), float(k)) * dx
        gc = (p - clo) / ch
        dc = float(1.0)
        inbox = gc[0] >= 0.0 and gc[1] >= 0.0 and gc[2] >= 0.0 and gc[0] <= float(cnx - 1) and gc[1] <= float(cny - 1) and gc[2] <= float(cnz - 1)
        if inbox:
            dc = tri3(coarse, gc, cnx, cny, cnz)
        n = wp.vec3(0.0, 1.0, 0.0)
        d = wp.max(wp.abs(dc), band)
        if dc < 0.0:
            d = -d
        q = wp.mesh_query_point_no_sign(closed, p, band)
        if q.result:
            cp = wp.mesh_eval_position(closed, q.face, q.u, q.v)
            dist = wp.length(p - cp)
            sgn = float(1.0)
            if dc < 0.0:
                sgn = -1.0
            if dist < 4.0 * ch:
                qw = wp.mesh_query_point_sign_winding_number(closed, p, band, 2.0, 0.5)
                if qw.result:
                    sgn = qw.sign
            d = dist * sgn
            if dist > 1.0e-9:
                n = (p - cp) / dist * sgn
        q2 = wp.mesh_query_point_no_sign(shell, p, band)
        if q2.result:
            cp2 = wp.mesh_eval_position(shell, q2.face, q2.u, q2.v)
            dist2 = wp.length(p - cp2)
            ds = dist2 - shell_t
            if ds < d:
                d = ds
                if dist2 > 1.0e-9:
                    n = (p - cp2) / dist2
        df = p[1] - floor_y
        if df < d:
            d = df
            n = wp.vec3(0.0, 1.0, 0.0)
        phi[t] = d
        nrm[t] = n

    @wp.kernel
    def sign_points(closed: wp.uint64, pts: wp.array(dtype=wp.vec3), out: wp.array(dtype=float)):
        t = wp.tid()
        q = wp.mesh_query_point_sign_winding_number(closed, pts[t], 1.0, 2.0, 0.5)
        out[t] = 1.0
        if q.result:
            out[t] = q.sign

    K.update(wp=wp, fill_sdf=fill_sdf, coarse_closed=coarse_closed, sign_points=sign_points)
    return wp


class BodySDF:
    """The heroine as a still triangle soup in the simulation's frame (z negated, the winding turned: the network's
    right-handed frame); closed group signed by the winding number, shells unsigned less a thickness, a floor plane."""

    def __init__(self, closed, shell, floor_y, dev='cuda:0'):
        wp = warp_kernels()
        self.wp, self.dev = wp, dev
        cv, cf = closed
        sv, sf = shell
        if len(sf) == 0:  # (Warp wants a triangle: one far away)
            sv = np.array([[1e3, 1e3, 1e3], [1e3 + 1e-3, 1e3, 1e3], [1e3, 1e3 + 1e-3, 1e3]], np.float32)
            sf = np.array([[0, 1, 2]], np.int64)
        self.cv, self.cf, self.sv, self.sf = cv, cf, sv, sf
        self.floor_y = float(floor_y)
        self._build()

    def _build(self):
        wp, dev = self.wp, self.dev
        self.closed = wp.Mesh(points=wp.array(self.cv, dtype=wp.vec3, device=dev),
                              indices=wp.array(self.cf.reshape(-1).astype(np.int32), dtype=wp.int32, device=dev),
                              support_winding_number=True)
        self.shell = wp.Mesh(points=wp.array(self.sv, dtype=wp.vec3, device=dev),
                             indices=wp.array(self.sf.reshape(-1).astype(np.int32), dtype=wp.int32, device=dev))
        lo, hi = self.cv.min(0) - 0.12, self.cv.max(0) + 0.12
        self.ch = 0.004
        dims = (np.ceil((hi - lo) / self.ch).astype(int) + 1).tolist()
        self.clo, self.cdims = lo.astype(np.float64), dims
        self.coarse = wp.zeros(tuple(dims), dtype=float, device=dev)
        wp.launch(K['coarse_closed'], dim=tuple(dims), inputs=[self.closed.id, wp.vec3(*lo.tolist()), self.ch, 0.5, self.coarse], device=dev)
        wp.synchronize()

    def signs(self, pts):
        wp = self.wp
        a = wp.array(np.asarray(pts, np.float32), dtype=wp.vec3, device=self.dev)
        o = wp.zeros(len(pts), dtype=float, device=self.dev)
        wp.launch(K['sign_points'], dim=len(pts), inputs=[self.closed.id, a, o], device=self.dev)
        return o.numpy()

    def turn(self):
        self.cf = self.cf[:, [0, 2, 1]].copy()
        self.sf = self.sf[:, [0, 2, 1]].copy()
        self._build()


class NodeBoxSDF:
    """The network's SDF source (rtmpm.neural.voxel_sparse.SDFSource, as the exam's CachedStreetSDF): the signed distance
    and its normal sampled on a node box (simulation lattice, origin O) round her body, looked up by node; moved and
    sampled again when the liquid nears a face of it."""

    def __init__(self, body: BodySDF, O, dx, dims, res, device='cuda'):
        import torch

        self.b, self.O, self.dx = body, np.asarray(O, np.float64), float(dx)
        self.dims = tuple(int(d) for d in dims)
        self.res = tuple(int(r) for r in res)
        n = self.dims[0] * self.dims[1] * self.dims[2]
        self.phi = torch.zeros(n, device=device)
        self.nrm = torch.zeros(n, 3, device=device, dtype=torch.float16)
        self.off = torch.zeros(3, dtype=torch.long, device=device)
        self.hi = torch.tensor([d - 1 for d in self.dims], dtype=torch.long, device=device)
        self.lo_w = self.hi_w = None
        self.fills, self.fill_s = 0, 0.0
        self.shell_t = max(0.75 * dx, 0.0015)
        self.vel = None  # (the game's bricks: the surface's velocity on the nodes)
        self.off_cpu = [0, 0, 0]  # (self.off on the host)
        self._cq = None
        self.live = False  # the box holds the game's bricks (not the export)
        self.moves = 0

    def __call__(self, coords, bid):
        import torch

        c = torch.minimum((coords - self.off).clamp_min(0), self.hi)
        lin = (c[:, 0] * self.dims[1] + c[:, 1]) * self.dims[2] + c[:, 2]
        return self.phi.index_select(0, lin), self.nrm.index_select(0, lin).float()

    def node_box(self):
        return self.phi, self.off, self.dims

    def node_phi(self, coords, bid):
        import torch

        c = torch.minimum((coords - self.off).clamp_min(0), self.hi)
        return self.phi.index_select(0, (c[:, 0] * self.dims[1] + c[:, 1]) * self.dims[2] + c[:, 2])

    def fill(self, lo_s, hi_s):
        """The box over simulation coordinates [lo_s, hi_s] (m from O), sampled again (Warp, in chunks)."""
        import torch

        wp = self.b.wp
        t0 = time.perf_counter()
        dx = self.dx
        off = []
        for i in range(3):
            c = (lo_s[i] + hi_s[i]) / 2
            o = round(c / dx) - self.dims[i] // 2
            off.append(max(0, min(o, self.res[i] - self.dims[i])))
        lo_w = [float(self.O[i] + off[i] * dx) for i in range(3)]
        n = self.dims[0] * self.dims[1] * self.dims[2]
        chunk = min(n, 8_000_000)
        phi_tmp = torch.zeros(chunk, device=self.phi.device)
        nrm_tmp = torch.zeros(chunk, 3, device=self.phi.device)
        for s0 in range(0, n, chunk):
            m = min(chunk, n - s0)
            wp.launch(K['fill_sdf'], dim=m,
                      inputs=[self.b.closed.id, self.b.shell.id, wp.vec3(*lo_w), dx, self.dims[1], self.dims[2], s0,
                              self.b.floor_y, float(self.shell_t), float(max(8 * dx, 2.5 * self.b.ch)), self.b.coarse,
                              wp.vec3(*self.b.clo.tolist()), float(self.b.ch), *self.b.cdims,
                              wp.from_torch(phi_tmp), wp.from_torch(nrm_tmp, dtype=wp.vec3)], device=self.b.dev)
            torch.cuda.synchronize()
            self.phi[s0:s0 + m] = phi_tmp[:m]
            self.nrm[s0:s0 + m] = nrm_tmp[:m].half()
        torch.cuda.synchronize()
        del phi_tmp, nrm_tmp
        self.off.copy_(torch.tensor(off, dtype=torch.long))
        self.off_cpu = list(off)
        self.lo_w = [off[i] * dx for i in range(3)]
        self.hi_w = [self.lo_w[i] + (self.dims[i] - 1) * dx for i in range(3)]
        self.fills += 1
        self.fill_s += time.perf_counter() - t0

    def bricks(self, tiles, vals):
        """(12-06) The body as the game has it now: the bridge's ray-traced bricks (tile indices on the game-frame tile
        lattice, 5^3 points each: phi and the surface's velocity, the game's frame) in place of everything the box held -
        no solid within the reach where no brick is. In place (the same tensors: the network's graph keeps its plan); the
        box moved over the bricks if they leave it. The surface velocity kept on the box's nodes (self.vel)."""
        import torch

        dev = self.phi.device
        if self.vel is None:
            self.vel = torch.zeros(self.phi.shape[0], 3, device=dev, dtype=torch.float16)
        # (which bricks, and the box, on the CPU by brick - a few thousand -; their 125 points each on the GPU with no host
        # sync: b1's 400 thousand points a window took 22 - 28 ms on the GPU beside the game with the syncs, 100 ms in numpy)
        res = self.res
        nt = [-(-r // 4) for r in res]
        t = tiles.astype(np.int64)
        tq = np.stack([t // (nt[1] * nt[2]), (t // nt[2]) % nt[1], t % nt[2]], -1)
        tlo = tq * 4
        thi = tq * 4 + 4
        zlo = res[2] - 1 - thi[:, 2]  # (the simulation's z: negated)
        zhi = res[2] - 1 - tlo[:, 2]
        tlo = np.stack([tlo[:, 0], tlo[:, 1], zlo], -1)
        thi = np.stack([np.minimum(thi[:, 0], res[0] - 1), np.minimum(thi[:, 1], res[1] - 1), zhi], -1)
        inres = (tlo >= 0).all(1) & (thi < np.array(res)).all(1)
        if not inres.any():
            return 0
        lo, hi = tlo[inres].min(0), thi[inres].max(0)
        off = self.off_cpu
        if any(lo[i] < off[i] or hi[i] > off[i] + self.dims[i] - 1 for i in range(3)):
            off = [int(max(0, min((lo[i] + hi[i]) // 2 - self.dims[i] // 2, res[i] - self.dims[i]))) for i in range(3)]
            self.off.copy_(torch.tensor(off, dtype=torch.long))
            self.off_cpu = off
            self.moves += 1
        offa, dimsa = np.array(off), np.array(self.dims)
        keep = inres & ((tlo - offa) >= 0).all(1) & ((thi - offa) < dimsa).all(1)
        nk = int(keep.sum())
        if not nk:
            return 0
        loc_lo, loc_hi = (tlo[keep] - offa).min(0), (thi[keep] - offa).max(0)
        if self._cq is None:
            c = torch.arange(125, device=dev)
            self._cq = torch.stack([c // 25, (c // 5) % 5, c % 5], -1)
        tqd = torch.from_numpy(tq[keep]).to(dev)
        node = (tqd[:, None, :] * 4 + self._cq[None, :, :]).reshape(-1, 3)
        node[:, 2] = res[2] - 1 - node[:, 2]
        # (a tile's far points past the lattice's last node: onto its last)
        node = torch.minimum(node, torch.tensor([r - 1 for r in res], device=dev))
        loc = node - torch.tensor(off, device=dev)
        lin = (loc[:, 0] * self.dims[1] + loc[:, 1]) * self.dims[2] + loc[:, 2]
        val = torch.from_numpy(vals[keep]).to(dev).reshape(-1, 4)
        val = torch.nan_to_num(val, nan=BRICK_REACH, posinf=BRICK_REACH, neginf=-BRICK_REACH)
        vs = val[:, 1:4].clone()
        vs[:, 2] = -vs[:, 2]
        self.phi.fill_(BRICK_REACH)
        self.vel.zero_()
        self.phi.index_copy_(0, lin, val[:, 0].contiguous())
        self.vel.index_copy_(0, lin, vs.half())
        lin_np = np.zeros(nk * 125)
        # the normals: the field's gradient (central differences) over the bricks' part of the box, unit; none (up)
        # where it is flat (beyond the reach)
        D = self.dims
        a = [max(int(loc_lo[i]) - 1, 0) for i in range(3)]
        b = [min(int(loc_hi[i]) + 2, D[i]) for i in range(3)]
        P = self.phi.view(*D)[a[0]:b[0], a[1]:b[1], a[2]:b[2]]
        g = torch.zeros(*P.shape, 3, device=dev)
        for i in range(3):
            if P.shape[i] < 3:
                continue
            sl_c = [slice(None)] * 3
            sl_p = [slice(None)] * 3
            sl_m = [slice(None)] * 3
            sl_c[i], sl_p[i], sl_m[i] = slice(1, -1), slice(2, None), slice(0, -2)
            g[tuple(sl_c) + (i,)] = P[tuple(sl_p)] - P[tuple(sl_m)]
        ln = g.norm(dim=-1, keepdim=True)
        up = torch.tensor([0.0, 1.0, 0.0], device=dev)
        g = torch.where(ln > 1e-6, g / ln.clamp_min(1e-12), up)
        self.nrm.fill_(0.0)
        self.nrm[:, 1] = 1.0
        self.nrm.view(*D, 3)[a[0]:b[0], a[1]:b[1], a[2]:b[2]] = g.half()
        self.live = True
        return int(lin_np.shape[0])

    def sample(self, X):
        """phi, unit normal and the surface's velocity at points X (simulation frame, m from O), trilinear on the box"""
        import torch

        D = self.dims
        g = X / self.dx - self.off.to(X.dtype)
        hi = torch.tensor([d - 1.001 for d in D], device=X.device)
        g = torch.minimum(g.clamp_min(0.0), hi)
        i0 = g.floor().long()
        f = g - i0
        phi = torch.zeros(X.shape[0], device=X.device)
        nrm = torch.zeros(X.shape[0], 3, device=X.device)
        vel = torch.zeros(X.shape[0], 3, device=X.device)
        for dz in (0, 1):
            for dy in (0, 1):
                for dxx in (0, 1):
                    w = (f[:, 0] if dxx else 1 - f[:, 0]) * (f[:, 1] if dy else 1 - f[:, 1]) * (f[:, 2] if dz else 1 - f[:, 2])
                    lin = ((i0[:, 0] + dxx) * D[1] + (i0[:, 1] + dy)) * D[2] + (i0[:, 2] + dz)
                    phi += w * self.phi.index_select(0, lin)
                    nrm += w[:, None] * self.nrm.index_select(0, lin).float()
                    if self.vel is not None:
                        vel += w[:, None] * self.vel.index_select(0, lin).float()
        nrm = nrm / nrm.norm(dim=-1, keepdim=True).clamp_min(1e-9)
        return phi, nrm, vel


# ----------------------------------------------------------------------------------------------- the scene export
def flip(v):
    v = np.asarray(v, np.float64).copy()
    v[..., 2] = -v[..., 2]
    return v


def load_body(export):
    """Her meshes from the bridge's export (game frame) -> the simulation's frame: closed (body, face, eyes), shells (hair,
    accessories, the room's meshes near her, anything else), the floor plane at her lowest point, an inside point."""
    sys.path.insert(0, os.path.join(REPO, 'tools', 'rtbot', 'scripts_h'))
    import scene_export_tools as T

    meta, meshes, _ = T.load(export)
    cv, cf, sv, sf = [], [], [], []
    nc = ns = 0
    for m in meshes:
        tris = [t for _, t in m['subs'] if len(t)]
        if not tris:
            continue
        tri = np.concatenate(tris)[:, [0, 2, 1]]  # z negated below: the winding turned with it
        P = flip(m['pos']).astype(np.float32)
        if m['kind'] in ('body', 'face', 'eyes'):
            cv.append(P)
            cf.append(tri + nc)
            nc += len(P)
        else:
            sv.append(P)
            sf.append(tri + ns)
            ns += len(P)
    body = np.concatenate([m['pos'] for m in meshes if m['kind'] == 'body'])
    floor_y = float(body[:, 1].min())
    bones = T.bones_of(meta)
    inside = None
    for name in ('cf_j_spine01', 'cf_j_hips', 'cf_j_waist01', 'cf_j_spine02'):
        if name in bones:
            inside = flip(bones[name]['position'])
            break
    closed = (np.concatenate(cv), np.concatenate(cf).astype(np.int64))
    shell = (np.concatenate(sv), np.concatenate(sf).astype(np.int64)) if sv else (np.zeros((0, 3), np.float32), np.zeros((0, 3), np.int64))
    kinds = {}
    for m in meshes:
        kinds[m['kind']] = kinds.get(m['kind'], 0) + 1
    # her hips and chest (game frame): the warm-up's jet runs along her as the game's finish does
    pick = lambda *names: next((np.asarray(bones[n]['position'], np.float64) for n in names if n in bones), None)  # noqa: E731
    hips, chest = pick('cf_j_hips', 'cf_j_waist01', 'cf_j_spine01'), pick('cf_j_spine02', 'cf_j_spine03', 'cf_j_neck')
    return closed, shell, floor_y, inside, kinds, (hips, chest)


# ----------------------------------------------------------------------------------------------- the network
def runner_class():
    from rtmpm.neural.sparse_unet import DILATE, REACH_MAX
    from rtmpm.neural.voxel_sparse import VoxelRunner
    from rtmpm.neural.voxel_sparse import bucket as vbucket

    class HeadroomRunner(VoxelRunner):
        """The exam's (scripts/dashboard/live_sim.py): capacities only grow, a step of 1.25 more; the reach one more
        than planned. Fewer re-plans (each one a stall of a window)."""

        headroom = 1.25

        def __init__(self, *a, **k):
            super().__init__(*a, **k)
            self.keep = {}

        def _pad(self, *a, **k):
            self.release()
            return super()._pad(*a, **k)

        def _capture(self, args, scene, window, us, caps, sig, *rest, **kw):
            grown = {}
            for k, c in caps.items():
                prev = self.keep.get(k, 0)
                grown[k] = min(REACH_MAX + DILATE, c + 1) if k.endswith('.r') else max(prev, vbucket(math.ceil(c * self.headroom)))
            self.keep = grown
            super()._capture(args, scene, window, us, grown, sig, *rest, **kw)

    return HeadroomRunner


class Sim:
    def __init__(self, a, body, floor_y, kinds):
        import torch

        from rtmpm.config import LiquidParams, config_from_checkpoint
        from rtmpm.mpm.state import material_row
        from rtmpm.neural.ballistic import BallisticVoxelStudent
        from rtmpm.neural.model import NeuralStepper, load_state_dict_expanding
        from rtmpm.neural.voxel_sparse import VoxelScene
        from rtmpm.runtime.energy_guard import EnergyGuard, GuardedRunner

        self.torch = torch
        dev = self.dev = torch.device('cuda')
        t0 = time.perf_counter()
        ck = torch.load(a.weights, map_location='cpu', weights_only=False)
        cfg = self.cfg = config_from_checkpoint(ck['cfg'])
        net = NeuralStepper(cfg.model, cfg.physics.boundary)
        load_state_dict_expanding(net, ck.get('teacher') or ck['model'])
        net = net.eval().to(dev).requires_grad_(False)
        net.amp = bool(getattr(cfg, 'amp', False))
        self.ppc = int(cfg.physics.ppc)
        self.dx, self.W, self.caps = a.dx, a.window, a.caps
        self.emit_mode = a.emit_mode
        self.lp = LiquidParams(**SEMEN_NV)
        self.row = torch.tensor(material_row(self.lp), device=dev)
        self.rheo = bool(getattr(cfg.model, 'rheology_inputs', False))
        self.visco = bool(getattr(cfg.model, 'viscoelastic_inputs', False))
        st = BallisticVoxelStudent(net, dtype=torch.float16, particle_group=9, ballistic=True, k_nodes=1000,
                                   ccd_samples=16, ccd_iters=2, ccd_compile=False)
        runner = runner_class()(st, graphs=True)
        # A fixed particle capacity (VoxelRunner.n_floor, as runtime.lod.BudgetRunner): the graph's particle count is the
        # bucket of the live count otherwise, and a jet adding ~150 particles a window crossed into a new bucket nearly every
        # window - a planning pass and a capture each, 180 - 245 ms against 40 ms for a replay (the window logs, 12-06)
        runner.n_floor = int(a.particles)
        gvec = torch.tensor([0.0, -G, 0.0], device=dev)
        if a.guard != 'off':
            guard = EnergyGuard(gvec, self.lp.viscosity, self.lp.density, a.dx, a.window, low_cells=0.1 if a.guard == 'low' else None)
            runner = GuardedRunner(runner, guard)
        self.runner = runner
        say('network: %s, iteration %s, ppc %d, rheology inputs %s, viscoelastic inputs %s, loaded in %.1f s' % (
            os.path.basename(a.weights), ck.get('iteration', '?'), self.ppc, self.rheo, self.visco, time.perf_counter() - t0))

        self.placed = True
        self.body = body
        tt = lambda v: torch.tensor(v, dtype=torch.float32, device=dev)  # noqa: E731
        if body is None:
            # (12-06, no export: the user's own play - any scene, any place) a fixed lattice placed round the first jet of
            # each pour (place), the body only from the game's bricks; the node box moves over them
            dx = a.dx
            E = np.array(a.box, np.float64)
            self.res = tuple(int(math.ceil(e / dx)) + 1 for e in E)
            self.O = np.zeros(3)
            dims = [-(-int(round(d / dx)) // 16) * 16 for d in a.sdf_box]
            dims = [min(d, r) for d, r in zip(dims, self.res)]
            self.sdf = NodeBoxSDF(None, self.O, dx, dims, self.res)
            self.sdf.phi.fill_(BRICK_REACH)
            self.sdf.nrm[:, 1] = 1.0
            self.placed = False
            self.vscene = VoxelScene(self.res, tt([dx]), tt([[0.0, -G, 0.0]]), tt([self.lp.density]), tt([self.lp.viscosity]),
                                     tt([self.lp.bulk_modulus]), tt([self.lp.surface_tension]), tt([self.lp.adhesion]), self.sdf)
            self.hi_s = torch.tensor([(r - 1) * dx for r in self.res], device=dev)
            say('lattice: %d x %d x %d cells of %.1f mm, placed round the first jet of each pour (no export: the body from the '
                'game only); the node box %d x %d x %d (%.0f MB) over the game\'s bricks' % (*self.res, dx * 1e3, *dims, np.prod(dims) * 16 / 2**20))
            self.clear()
            self.windows = 0
            self.brick_age = []
            return
        # the lattice: a box round her (its size costs nothing: only the liquid's voxels are active) and the signed
        # distance on a node box round her body (not the room)
        cv = body.cv.astype(np.float64)
        lo, hi = cv.min(0), cv.max(0)
        dx = a.dx
        self.O = np.array([lo[0] - 0.6, floor_y - 8 * dx, lo[2] - 0.6])
        E = np.array([hi[0] + 0.6, hi[1] + 0.6, hi[2] + 0.6]) - self.O
        self.res = tuple(int(math.ceil(e / dx)) + 1 for e in E)
        mg = 0.12
        blo, bhi = lo - self.O - mg, hi - self.O + mg
        blo[1] = 0.0
        dims = [int(math.ceil((bhi[i] - blo[i]) / dx)) + 1 for i in range(3)]
        cap = a.sdf_nodes
        while dims[0] * dims[1] * dims[2] > cap:  # (too big: cut along the longest axis round the middle)
            i = int(np.argmax(dims))
            dims[i] = int(dims[i] * 0.9)
        dims = [min(-(-d // 16) * 16, self.res[i]) for i, d in enumerate(dims)]
        self.sdf = NodeBoxSDF(body, self.O, dx, dims, self.res)
        ctr = (blo + bhi) / 2
        half = np.array(dims) * dx / 2
        self.sdf.fill((ctr - half).tolist(), (ctr + half).tolist())
        self.vscene = VoxelScene(self.res, tt([dx]), tt([[0.0, -G, 0.0]]), tt([self.lp.density]), tt([self.lp.viscosity]),
                                 tt([self.lp.bulk_modulus]), tt([self.lp.surface_tension]), tt([self.lp.adhesion]), self.sdf)
        self.hi_s = torch.tensor([(r - 1) * dx for r in self.res], device=dev)
        say('lattice: %d x %d x %d cells of %.1f mm, origin %s (game frame, z negated); signed distance on %d x %d x %d nodes '
            '(%.0f MB) in %.2f s; her meshes %s; the floor at y %.3f' % (
                *self.res, dx * 1e3, np.round(self.O, 3).tolist(), *dims, np.prod(dims) * 10 / 2**20, self.sdf.fill_s, kinds, floor_y))
        self.clear()
        self.windows = 0
        self.brick_age = []

    def place(self, nozzle_game):
        """(no export) The lattice round a jet's nozzle (game frame): the box's middle over it in x and z, a metre below
        it (the floor, the bed) and the rest above; no solid until the game's bricks come"""
        c = flip(nozzle_game)
        E = np.array([(r - 1) * self.dx for r in self.res])
        self.O = np.array([c[0] - E[0] / 2, c[1] - 1.0, c[2] - E[2] / 2])
        self.sdf.O = self.O
        self.sdf.phi.fill_(BRICK_REACH)
        self.sdf.nrm.zero_()
        self.sdf.nrm[:, 1] = 1.0
        if self.sdf.vel is not None:
            self.sdf.vel.zero_()
        self.sdf.live = False
        self.placed = True
        say('the lattice placed round the jet at %s (game frame): origin %s' % (np.round(nozzle_game, 3).tolist(), np.round(self.game_origin(), 3).tolist()))

    def floor(self, y_s):
        """(no export, the warm-up) a floor at simulation height y_s over the node box (centred in the lattice)"""
        torch = self.torch
        d = self.sdf.dims
        off = [(r - k) // 2 for r, k in zip(self.res, d)]
        self.sdf.off.copy_(torch.tensor(off, dtype=torch.long))
        if y_s is None:
            y_s = (off[1] + d[1] / 2) * self.dx - 0.1
        y = (torch.arange(d[1], device=self.dev, dtype=torch.float32) + off[1]) * self.dx - y_s
        self.sdf.phi.view(*d).copy_(y.clamp(-BRICK_REACH, BRICK_REACH)[None, :, None].expand(*d))
        self.sdf.nrm.zero_()
        self.sdf.nrm[:, 1] = 1.0
        return [(o + k / 2) * self.dx for o, k in zip(off, d)]

    def game_origin(self):
        """The lattice's node (0, 0, 0) of the game's frame (its z the simulation's last node's, negated): the bricks'
        lattice, node for node the simulation's (simulation k = res_z - 1 - game k)"""
        return (float(self.O[0]), float(self.O[1]), float(-(self.O[2] + (self.res[2] - 1) * self.dx)))

    def warmup(self, start, direction, seconds=5.0, jet_seconds=3.0, rate=12e-6, speed=1.2):
        """Before the game's liquid: a jet of the size the game's finish pours, from above her (game frame), for a few
        windows, then nothing kept but the runner's capacities and its CUDA graph (HeadroomRunner: they only grow). Each
        capacity a window first needs costs a planning pass and a capture (0.5 - 8 s, the first with Triton's compile): in
        the game they would be stalls of the liquid, here they are paid before it starts."""
        t0 = time.perf_counter()
        # (as the game's finish does it, about its volume: a jet from over her crotch along her body. Smaller - one jet
        # straight down, 2 mL - and the game's finish (450 - 530 thousand active voxels) planned again in the game, 0.5 - 2 s
        # each; much larger - three jets, 147 mL - and every window ran at its capacity, a second a window: the runner's
        # capacities only grow)
        t, k = 0.0, 0
        while t < seconds - 1e-9:
            ems = [(9999, 0, list(start), list(direction), rate, speed, 0.0, [0.0, 0.0, 0.0], -self.W, 0.0)] if 0 < t <= jet_seconds else []
            self.window(t, self.W, self.caps, ems, -1e9)
            t += self.W
            k += 1
        n = self.X.shape[0]
        self.clear()
        self.torch.cuda.empty_cache()
        say('warm-up: %d windows, %d particles at its end, %d plans, %d captures, %.1f s; the liquid cleared' % (
            k, n, getattr(self.runner, 'plans', -1), getattr(self.runner, 'captures', -1), time.perf_counter() - t0))

    def clear(self):
        torch = self.torch
        dev = self.dev
        self.X = torch.zeros(0, 3, device=dev)
        self.V = torch.zeros(0, 3, device=dev)
        self.C = torch.zeros(0, 3, 3, device=dev)
        self.J = torch.zeros(0, device=dev)
        self.M = torch.zeros(0, device=dev)
        self.S = torch.zeros(0, 6, device=dev)
        self.LAM = torch.zeros(0, device=dev)
        self.B = np.zeros(0, np.float64)  # birth times (game clock)
        self.Wc = torch.zeros(0, device=dev)  # (contact weight and the surface's velocity at the last window's end)
        self.Vc = torch.zeros(0, 3, device=dev)
        self.peak, self.small = getattr(self, 'peak', 0), 0
        self.laid_out = getattr(self, 'laid_out', 0)  # (jets' particles that would have been laid outside the lattice)
        self.carry = {}
        self.kind = 0

    def emit(self, t0, W, emitters):
        """Each jet's liquid of its part [t0 + a, t0 + b] of the window before (the game's history of it), laid at the
        window's start on its ballistic path ahead of the nozzle: a particle that left at tau is where it is s = t0 - tau
        later, with its velocity then. The game draws the same liquid the same way until this window has it (neural_rt.rs:
        no jump at the hand-over). (--emit-mode behind: the window's own jet laid behind the nozzle, drawn from its birth
        time: in the open-legged missionary that stretch went through her thigh and the network held the jet back.)"""
        dx, vp = self.dx, self.dx ** 3 / self.ppc
        g = np.array([0.0, -G, 0.0])
        xs, vs, bs = [], [], []
        for e in emitters:
            eid, kind, pos, d, rate, speed, _spread, vel, ea, eb = e
            if rate <= 0 or speed <= 0 or eb <= ea:
                continue
            self.kind = kind
            span = eb - ea
            vol = rate * span + self.carry.get(eid, 0.0)
            # (12-06, b2: a window that started late - the network behind the game - brings a jet's share of 0.8 s; laid on
            # its ballistic path the oldest of it was 3 m down, outside the lattice, and the network's gather went out of
            # bounds) at most a window of path: what poured before lies on its last window's stretch, denser
            ea = max(ea, -W)
            span = eb - ea
            n = int(vol / vp)
            self.carry[eid] = vol - n * vp
            if n <= 0:
                continue
            p = flip(pos) - self.O
            d = flip(d)
            d = d / max(np.linalg.norm(d), 1e-9)
            u = flip(vel) + d * speed
            area = rate / speed
            r = math.sqrt(area / math.pi)
            nper = max(1, int(round(area / (dx / 2) ** 2)))
            layers = max(1, int(math.ceil(n / nper)))
            a1 = np.cross(d, [0.0, 1.0, 0.0])
            if np.linalg.norm(a1) < 1e-6:
                a1 = np.cross(d, [1.0, 0.0, 0.0])
            a1 /= np.linalg.norm(a1)
            a2 = np.cross(d, a1)
            i = np.arange(n)
            layer, k = i // nper, i % nper
            if self.emit_mode == 'forward':  # (s < 0: it left at t0 + s, ahead of the nozzle by now)
                s = ea + (layer + 0.5) / layers * span
            else:
                s = (layer + 0.5) / layers * W
            rr = r * np.sqrt((k + 0.5) / nper) if nper > 1 else np.zeros(n)
            th = (k + layer) * 2.399963229728653
            off = rr[:, None] * (np.cos(th)[:, None] * a1 + np.sin(th)[:, None] * a2)
            x0 = p + off - u * s[:, None] + 0.5 * g * (s * s)[:, None]
            v0 = u - g * s[:, None]
            xs.append(x0)
            vs.append(v0)
            bs.append(t0 + s)
        if not xs:
            return 0
        torch = self.torch
        dev = self.dev
        xa, va, ba = np.concatenate(xs), np.concatenate(vs), np.concatenate(bs)
        hi = np.array([(r - 1) * self.dx for r in self.res])
        inside = (xa > 3 * self.dx).all(1) & (xa < hi - 3 * self.dx).all(1) & np.isfinite(xa).all(1) & np.isfinite(va).all(1)
        if not inside.all():
            self.laid_out += int((~inside).sum())
            xa, va, ba = xa[inside], va[inside], ba[inside]
            if not len(xa):
                return 0
        bs = [ba]
        x = torch.from_numpy(xa.astype(np.float32)).to(dev)
        v = torch.from_numpy(va.astype(np.float32)).to(dev)
        n = x.shape[0]
        self.X = torch.cat([self.X, x])
        self.V = torch.cat([self.V, v])
        self.C = torch.cat([self.C, torch.zeros(n, 3, 3, device=dev)])
        self.J = torch.cat([self.J, torch.ones(n, device=dev)])
        self.M = torch.cat([self.M, torch.full((n,), vp * self.lp.density, device=dev)])
        self.S = torch.cat([self.S, torch.zeros(n, 6, device=dev)])
        self.LAM = torch.cat([self.LAM, torch.ones(n, device=dev)])
        self.B = np.concatenate([self.B, np.concatenate(bs)])
        return n

    def remove(self, kill_y):
        torch = self.torch
        if not self.X.shape[0]:
            return 0
        dx = self.dx
        bad = ~torch.isfinite(self.X).all(1) | ~torch.isfinite(self.V).all(1) | (self.X < 3 * dx).any(1) | (self.X > self.hi_s - 3 * dx).any(1)
        if kill_y > -1e3:
            bad |= self.X[:, 1] + float(self.O[1]) < kill_y
        nb = int(bad.sum())
        if nb:
            keep = ~bad
            self.X, self.V, self.C, self.J, self.M, self.S, self.LAM = (t[keep] for t in (self.X, self.V, self.C, self.J, self.M, self.S, self.LAM))
            self.B = self.B[keep.cpu().numpy()]
            if self.Wc.shape[0] == keep.shape[0]:
                self.Wc, self.Vc = self.Wc[keep], self.Vc[keep]
        return nb

    def contact(self, phi):
        """How much of a particle moves with the solid it lies on (its frame the solid's): 1 within 3 cells of the
        surface - a film or a pool on the skin, as thick as the semen lies -, none beyond 5 (in the air)"""
        return ((5.0 * self.dx - phi) / (2.0 * self.dx)).clamp(0.0, 1.0)

    def window(self, t0, W, caps, emitters, kill_y, bricks=None, gap=None):
        torch = self.torch
        dev = self.dev
        tw0 = time.perf_counter()
        # (the game skipped time since the last window: the solid under each particle moved meanwhile - the game's frame,
        # this liquid's order as the last answer had it)
        if gap is not None and gap.shape[0] == self.X.shape[0] and gap.shape[0]:
            g = torch.from_numpy(gap).to(dev)
            g[:, 2] = -g[:, 2]
            self.X = self.X + g
            self.gap_moved = float(g.norm(dim=-1).max())
        removed = self.remove(kill_y)
        self.emit(t0, W, emitters)
        n = self.X.shape[0]
        step_ms, active, gscaled, gmin = 0.0, 0, 0, 1.0
        planned = False
        frames = None
        # (12-06, seen: neither liquid is carried through the air by the skin - a lag far longer than the 125 ms
        # window; two-way sync means the game world's state must reach the network's in time) The body as
        # the game has it at the window's start (the bridge's bricks round the liquid), not the export: the network's
        # walls are where she is now. v0.1 knows still walls only, so the moving ones as the package's runtime does
        # (runtime/sim.py KinematicSolid: the liquid pushed out of the solid, no velocity into it), and the liquid on the
        # skin moved in the skin's frame (no slip: what lies on her moves with her): the network steps its velocity
        # relative to the surface under it, and the surface's motion over the window is added to its path; liquid that
        # leaves the skin keeps the skin's velocity (thrown off), liquid that lands on it takes it on
        bricks_ms, used = 0.0, 0
        carry = None
        w_end = torch.zeros(n, device=dev)
        if bricks is not None:
            tb = time.perf_counter()
            used = self.sdf.bricks(*bricks)
            bricks_ms = (time.perf_counter() - tb) * 1e3
        if n and self.sdf.live:
            dx = self.dx
            phi, nrm, vs = self.sdf.sample(self.X)
            inside = phi < 0.25 * dx
            push = (0.25 * dx - phi).clamp(0.0, BRICK_REACH)
            self.X = self.X + torch.where(inside[:, None], push[:, None] * nrm, torch.zeros_like(nrm))
            vn = ((self.V - vs) * nrm).sum(-1)
            fix = inside & (vn < 0)
            self.V = self.V - torch.where(fix[:, None], vn[:, None] * nrm, torch.zeros_like(nrm))
            w0 = self.contact(phi)
            carry = w0[:, None] * vs  # (its displacement over the window: carry W)
            # relative to the surface. What lay on it at the last window's end and still does keeps its velocity relative to
            # it (a film's relative motion is damped in h^2 rho / mu = 14 ms at 4 mm: it moves with her skin as her skin
            # changes speed); what left it keeps the skin's velocity then (thrown off), what landed meets this one
            # (b3: through the world's frame every particle on her took the skin's change of speed over the window as its
            # own, 1 - 2 m/s at the thrusting's turns)
            n_old = self.Wc.shape[0]
            if n_old:
                m_ = min(n_old, n)
                wp = torch.zeros(n, device=dev)
                wp[:m_] = self.Wc[:m_]
                vp = torch.zeros(n, 3, device=dev)
                vp[:m_] = self.Vc[:m_]
                keep = torch.minimum(wp, w0)[:, None]
                self.V = self.V + keep * vp - keep * vs
            self.V = self.V - carry
        if n and self.sdf.live:
            # (pushed out of a solid past the lattice's edge: the network never sees a particle outside it)
            m = 3 * self.dx
            self.X = torch.minimum(self.X.clamp_min(m), self.hi_s - m)
        x_start = self.X.clone()
        tw1 = time.perf_counter()
        if n:
            us = torch.tensor([k / caps for k in range(1, caps)], dtype=torch.float32, device=dev) if caps > 1 else None
            Wt = torch.tensor([W], dtype=torch.float32, device=dev)
            kw = {}
            if self.rheo:
                kw['mat'] = self.row.expand(n, -1).contiguous()
            if self.visco:
                kw.update(S=self.S, lam=self.LAM)
            bid = torch.zeros(n, dtype=torch.long, device=dev)
            e0, e1 = torch.cuda.Event(enable_timing=True), torch.cuda.Event(enable_timing=True)
            plans0 = getattr(self.runner, 'plans', 0)
            e0.record()
            out = self.runner.step(self.X, self.V, self.C, self.J, self.M, bid, self.vscene, Wt, us, **kw)
            e1.record()
            torch.cuda.synchronize()
            step_ms = e0.elapsed_time(e1)
            planned = getattr(self.runner, 'plans', 0) > plans0
            self.X, self.V, self.C, self.J = out.x, out.v, out.C, out.J
            if self.visco and out.S is not None:
                self.S = out.S
            if self.visco and out.lam is not None:
                self.LAM = out.lam
            frames = out.frames
            active = int(out.n_active)
            # (12-06, b3: liquid falling through a gap in the body's bricks reached 2.3 million active voxels; the runner's
            # capacities only grow, and every window after - 200 particles on her - ran at that size, 340 ms) the graph
            # planned again for what the liquid needs once it has needed under a third of its peak for 16 windows
            inner = getattr(self.runner, 'runner', self.runner)
            self.peak = active if planned else max(self.peak, active)
            self.small = self.small + 1 if active * 3 < self.peak else 0
            if self.small >= 16:
                say('the network planned again smaller: %d active voxels against a peak of %d' % (active, self.peak))
                inner.release()
                if hasattr(inner, 'keep'):
                    inner.keep = {}
                self.peak, self.small = 0, 0
            last = getattr(self.runner, 'last', None) or {}
            gscaled = int(last.get('scaled', last.get('bodies_scaled', 0)) or 0)
            gmin = float(last.get('min_scale', last.get('alpha_min', 1.0)) or 1.0)
        self.windows += 1
        tw2 = time.perf_counter()
        # every frame in the game's frame: start, inside, end
        seq = [x_start] + ([frames[k] for k in range(frames.shape[0])] if frames is not None else []) + [self.X]
        if n and len(seq) != caps + 1:
            seq = [x_start] * (caps + 1 - len(seq)) + seq if len(seq) < caps + 1 else seq[:caps + 1]
        if carry is not None:
            # the surface's motion over the window on the liquid's path (frame k at k / caps of it); the velocity back in
            # the world's frame with the surface under each particle where it ended (relative to the same body)
            seq = [s + carry * (k / caps * W) for k, s in enumerate(seq)]
            phi_e, _, vs_e = self.sdf.sample(self.X)
            w_end = self.contact(phi_e)
            self.V = self.V + w_end[:, None] * vs_e
            self.Wc, self.Vc = w_end, vs_e  # (what each lay on at the window's end: the next window's frame for it)
            self.X = seq[-1].clone()
        O = torch.tensor(self.O, dtype=torch.float32, device=dev)
        allf = torch.stack(seq) + O if n else torch.zeros(caps + 1, 0, 3, device=dev)
        allf[..., 2] = -allf[..., 2]
        vmax = float(self.V.norm(dim=-1).max()) if n else 0.0
        return allf.cpu().numpy().astype(np.float32), self.B.astype(np.float32), dict(
            step_ms=step_ms, active=active, removed=removed, gscaled=gscaled, gmin=gmin, vmax=vmax, planned=planned,
            bricks_ms=bricks_ms, bricks=used, contact=w_end.cpu().numpy().astype(np.float32),
            pre_ms=(tw1 - tw0) * 1e3, net_ms=(tw2 - tw1) * 1e3, post_ms=(time.perf_counter() - tw2) * 1e3)


# ----------------------------------------------------------------------------------------------- the socket
def recv_exact(c, n):
    b = bytearray()
    while len(b) < n:
        part = c.recv(n - len(b))
        if not part:
            raise ConnectionError('closed')
        b += part
    return bytes(b)


def serve(sim, port):
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(('127.0.0.1', port))
    srv.listen(1)
    say('READY on 127.0.0.1:%d' % port)
    while True:
        c, addr = srv.accept()
        c.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        say('the game connected (%s:%d): the liquid starts afresh' % addr)
        sim.clear()
        stats = []
        try:
            while True:
                (ln,) = struct.unpack('<I', recv_exact(c, 4))
                tr = time.perf_counter()
                msg = recv_exact(c, ln)
                tw = time.perf_counter()
                magic, seq, t0, W, caps, flags, grav, kill, ne, _ = REQ_HEAD.unpack_from(msg, 0)
                if magic != REQ_MAGIC:
                    raise ValueError('a request without its magic')
                if flags & 1:
                    sim.clear()
                    if sim.body is None:
                        sim.placed = False  # (placed again round the next pour's jet)
                    say('cleared (the game)')
                ems = []
                at = REQ_HEAD.size
                for _ in range(ne):
                    f = EMITTER.unpack_from(msg, at)
                    at += EMITTER.size
                    ems.append((f[0], f[1], f[2:5], f[5:8], f[8], f[9], f[10], f[11:14], f[14], f[15]))
                bricks = None
                if flags & 2:
                    nb, tb = BRICK_HEAD.unpack_from(msg, at)
                    at += BRICK_HEAD.size
                    raw = np.frombuffer(msg, np.uint8, nb * 2004, at).reshape(nb, 2004)
                    tiles = raw[:, :4].copy().view(np.uint32).reshape(nb)
                    vals = raw[:, 4:].copy().view(np.float32).reshape(nb, 125, 4)
                    bricks = (tiles, vals)
                    sim.brick_age.append(t0 - tb)
                    at += nb * 2004
                gap = None
                if flags & 4:
                    (ng,) = struct.unpack_from('<I', msg, at)
                    at += 4
                    gap = np.frombuffer(msg, np.float32, ng * 3, at).reshape(ng, 3).copy()
                    at += ng * 12
                if not sim.placed and ems:
                    sim.place(np.array(ems[0][2], np.float64))
                frames, birth, st = sim.window(t0, W, caps, ems, kill, bricks, gap)
                n = frames.shape[1]
                total = (time.perf_counter() - tw) * 1e3
                vol = n * sim.dx ** 3 / sim.ppc
                og = sim.game_origin()
                head = RESP_HEAD.pack(RESP_MAGIC, n, frames.shape[0], sim.kind, t0, W, sim.dx, sim.dx ** 3 / sim.ppc, st['step_ms'],
                                      total, st['active'], st['gscaled'], st['gmin'], st['removed'], st['bricks_ms'], st['vmax'],
                                      *og, *(sim.res if sim.placed else (0, 0, 0)), st['bricks'], 0, 0)
                body = head + frames.tobytes() + birth.tobytes() + st['contact'].tobytes()
                c.sendall(struct.pack('<I', len(body)) + body)
                stats.append((t0, n, st['step_ms'], total))
                if WINLOG:
                    with open(WINLOG, 'a', encoding='utf-8') as f:
                        f.write('%d %.4f %d %d %.2f %.2f %d %d %d %.1f %d %.1f %.1f %.1f %.1f' % (
                            seq, t0, n, st['active'], st['step_ms'], total, int(st['planned']), len(ems), st['bricks'],
                            sim.brick_age[-1] * 1e3 if bricks is not None else -1.0, int((st['contact'] > 0.5).sum()),
                            st['pre_ms'], st['net_ms'], st['post_ms'], (tw - tr) * 1e3) + chr(10))
                if seq % 8 == 0 or seq < 4:
                    nc = int((st['contact'] > 0.5).sum())
                    say('window %d at %.3f s: %d particles (%.2f mL), %d active voxels, step %.1f ms, all %.1f ms (%.2fx real time), '
                        'guard %d bodies (min %.3f), %d removed, jets %d; the body: %s, %d on it' % (
                            seq, t0, n, vol * 1e6, st['active'], st['step_ms'], total, W * 1e3 / max(total, 1e-3), st['gscaled'], st['gmin'],
                            st['removed'], sum(1 for e in ems if e[4] > 0),
                            ('the game\'s, %d brick points, %.1f ms, traced %.0f ms before the window' % (
                                st['bricks'], st['bricks_ms'], sim.brick_age[-1] * 1e3)) if bricks is not None else
                            ('the game\'s of an earlier window' if sim.sdf.live else 'the export'), nc))
        except (ConnectionError, OSError) as e:
            say('the game went (%s) after %d windows' % (e, len(stats)))
            if stats:
                ms = np.array([s[3] for s in stats])
                say('windows: all-in median %.1f ms, p95 %.1f, max %.1f (window %.0f ms)' % (np.median(ms), np.percentile(ms, 95), ms.max(), sim.W * 1e3))
        finally:
            c.close()


def main():
    global LOG, WINLOG
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument('--export', default='', help='the scene export folder (scene.json, scene.bin); none: the lattice placed round '
                    'the first jet of each pour, the body from the game alone (any scene: the user playing)')
    ap.add_argument('--box', default='2.4,1.8,2.4', help='(no export) the lattice, m')
    ap.add_argument('--sdf-box', default='1.0,0.64,1.15', help='(no export) the node box over the bricks of the game, m (16 bytes a node)')
    ap.add_argument('--port', type=int, default=47613)
    ap.add_argument('--dx', type=float, default=0.004)
    ap.add_argument('--window', type=float, default=0.125)
    ap.add_argument('--caps', type=int, default=8, help='frames a window (the start not counted): 8 at 125 ms = 15.6 ms apart')
    ap.add_argument('--guard', choices=('low', 'all', 'off'), default='low')
    ap.add_argument('--pkg', default=PKG)
    ap.add_argument('--weights', default='')
    ap.add_argument('--sdf-nodes', type=int, default=12_000_000, help='the signed distance box at most (10 bytes a node)')
    ap.add_argument('--log', default='')
    ap.add_argument('--emit-mode', choices=('behind', 'forward'), default='forward',
                    help='behind: the jet of the window laid behind the nozzle (drawn from its birth); forward: the window before, ahead')
    ap.add_argument("--warmup", type=float, default=5.0, help='simulated seconds of a jet before the game (0: none)')
    ap.add_argument('--particles', type=int, default=6144, help='the fixed particle capacity (8 uL each at 4 mm: 6144 = 49 mL)')
    a = ap.parse_args()
    LOG = a.log or None
    WINLOG = (os.path.splitext(a.log)[0] + '_windows.txt') if a.log else None
    sys.path.insert(0, os.path.join(a.pkg, 'src'))
    a.weights = a.weights or os.path.join(a.pkg, 'weights', 's1_creep_v0.1_945000.pt')
    os.environ.setdefault('TRITON_DEFAULT_FP_FUSION', '1')
    t0 = time.perf_counter()
    a.box = [float(v) for v in a.box.split(',')]
    a.sdf_box = [float(v) for v in a.sdf_box.split(',')]
    if not a.export:
        sim = Sim(a, None, 0.0, {})
        if a.warmup > 0:
            # (a floor across the node box, a jet onto it from 12 cm over it: the capacities the game's pours need)
            ctr = sim.floor(None)
            st = np.array(ctr) + np.array([-0.25, 0.12, 0.0])
            d = np.array([0.97, -0.25, 0.0])
            sim.warmup(flip(st).tolist(), flip(d / np.linalg.norm(d)).tolist(), seconds=a.warmup)
            sim.placed = False
        say('ready in %.1f s: dx %.1f mm, window %.1f ms, %d frames a window, guard %s, semen without viscoelasticity (semen_nv), '
            'no export' % (time.perf_counter() - t0, a.dx * 1e3, a.window * 1e3, a.caps, a.guard))
        serve(sim, a.port)
        return
    closed, shell, floor_y, inside, kinds, (hips, chest) = load_body(a.export)
    body = BodySDF(closed, shell, floor_y)
    if inside is not None:
        s = float(body.signs([inside])[0])
        if s > 0:  # (her spine outside her body: the winding the other way round)
            body.turn()
            s = float(body.signs([inside])[0])
        say('her body: %d + %d triangles; the spine is %s (winding number sign %.0f)' % (len(closed[1]), len(shell[1]), 'inside' if s < 0 else 'OUTSIDE', s))
    sim = Sim(a, body, floor_y, kinds)
    if a.warmup > 0 and hips is not None and chest is not None:
        ax = chest - hips
        ax[1] = 0.0
        ax /= max(np.linalg.norm(ax), 1e-9)
        start = hips - 0.05 * ax + np.array([0.0, 0.22, 0.0])
        d = 0.97 * ax + np.array([0.0, -0.25, 0.0])
        sim.warmup(start.tolist(), (d / np.linalg.norm(d)).tolist(), seconds=a.warmup)
    say('ready in %.1f s: dx %.1f mm, window %.1f ms, %d frames a window, guard %s, semen without viscoelasticity (semen_nv)' % (
        time.perf_counter() - t0, a.dx * 1e3, a.window * 1e3, a.caps, a.guard))
    serve(sim, a.port)


if __name__ == '__main__':
    main()
