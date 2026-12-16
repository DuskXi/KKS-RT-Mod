"""The liquid line, 2026-12-13: RTMPM v0.2 (the sparse model, solids push liquid natively; the package
rtmpm_v02_semen) beside the game, as a process of its own on the same GPU - in place of rtmpm_sidecar.py (v0.1).

The engine is at v0.2, the sparse model this time, not the U-Net; solid -> liquid coupling is native (enough for
the two-way sync; liquid deforming flesh waits for the cloth and flesh-collision lines); only the 15.6 ms and 31 ms windows
are trained. The package's README: one entry, rtmpm.runtime.session.LiquidSession, which does itself what v0.1's sidecar
did round the network - the solids' frame, the push out of solids, the graphs' capacities, the energy guard and the hold;
none of that is done here again (the README: doing it twice goes wrong; v0.1's HeadroomRunner on v0.2 runs out of memory).

The wire is v0.1's (neural_rt.rs unchanged): the game asks for one exchange of `window` seconds with `caps` frames (125 ms
and 8 by default: LIQUID_NEURAL_WINDOW / LIQUID_NEURAL_CAPS). Here that exchange is a BATCH of the network's own windows
(--net-window 0.015625: 8 of them; the README: "communicate by the batch, step by the window; never a longer window to
save exchanges"), each window's end one of the answer's frames.

  the jets     the liquid that left each nozzle over the exchange before, laid at the batch's start on its flight ahead of
               the nozzle (as v0.1's forward mode: the game draws the same liquid the same way until the answer has it),
               through LiquidSession.add; its birth times kept by particle id
  the solids   the game's ray-traced bricks round the liquid (phi and the surface's velocity on 5^3 points a tile of 4
               cells; her, the male, the bed), written in place into the session's SolidBox: phi, the velocity as the
               nearest moving solid's, the moving solids' distance = phi (a wall at rest is a moving one of velocity 0).
               The README wants the solids at EVERY window's start; the game traces them once an exchange, so inside a
               batch they are carried along their own velocity: phi(t) = phi(traced) - (t - traced) v . n on the bricks'
               nodes (first order; the shift kept under half the bricks' reach)
  the frame    the game's (left-handed, y up): the package takes either handedness, so nothing is mirrored and the
               lattice's node (0, 0, 0) is the bricks' tile lattice's origin as it is
  the lattice  placed round the first jet of each pour (the session's origin moved while it holds no liquid)
  at load      the rehearsal the README demands (a jet of the game's size onto a capsule moving to and fro over a floor,
               twice): every graph captured before the game's liquid; stats['plans'] must stay as it is in play

12-13, the package at v0.2.3 (the same folder, the same entry and weights; a window's ~2500 small GPU launches fused into
~560: about half the time a window): nothing changes on the wire or in what is written into the SolidBox (the fused
kernels read the same tensors in place). Its new rule - cuBLAS without a workspace before the first CUDA matmul - is set in
main() before torch is imported; --gpu-class for its advice on sharing the GPU with the game.

    <RTMPM venv>/Scripts/python.exe -I tools/liquid_neural/rtmpm_sidecar_v2.py [--port 47613] [--net-window 0.015625]
        [--liquid semen_nv] [--box 2.4,1.8,2.4] [--sdf-box 1.0,0.64,1.15] [--particles 6144] [--warmup 4] [--pkg <dir>]
"""
from __future__ import annotations

import os, sys
HERE = os.path.dirname(os.path.abspath(__file__))
# 2026-12-16: the same file runs in the repository (tools/liquid_neural, the machine's paths from tools/kks_paths.py) and in the
# KKS_RTMPM release archive (sidecar/, the package in ../rtmpm and the rules in ./rules beside it, no kks_paths)
try:
    sys.path.append(os.path.join(HERE, '..'))
    import kks_paths
except ImportError:
    kks_paths = None
import argparse
import math
import os
import socket
import struct
import sys
import time

import numpy as np

PACKED = os.path.isfile(os.path.join(HERE, '..', 'rtmpm', 'pyproject.toml'))  # inside the KKS_RTMPM archive
PKG = os.path.normpath(os.path.join(HERE, '..', 'rtmpm')) if PACKED or kks_paths is None else kks_paths.sibling(r'rtmpm_fix\release\pkg\rtmpm_v02_semen')
RULES = os.path.join(HERE, 'rules') if os.path.isdir(os.path.join(HERE, 'rules')) else \
    os.path.join(os.path.dirname(os.path.dirname(HERE)), 'rules', 'kksrt-default')
G = 9.81
REQ_MAGIC, RESP_MAGIC = 0x5154524B, 0x5254524B  # 'KRTQ', 'KRTR'
# (rtmpm_sidecar.py: the same messages)
REQ_HEAD = struct.Struct('<IIddIIffII')  # magic, seq, t0, window, caps, flags, gravity, kill height, emitters, -
EMITTER = struct.Struct('<ii3f3ffff3fff')  # id, kind, pos, dir, rate, speed, spread, vel, its part of [t0 - W, t0]: a, b
RESP_HEAD = struct.Struct('<IIIiddffffIIfIffdddIIIIII')  # magic, n, frames, kind, t0, window, dx, volume, step ms, total ms,
#                                   active, guard scaled, guard min, removed, bricks ms, vmax, the lattice's node (0, 0, 0)
#                                   (game frame), its cells (0, 0, 0: not placed), the bricks used (tiles), -
BRICK_HEAD = struct.Struct('<Id')  # tiles, the game time they were traced at; then per tile u32 index + 125 x (phi, v) f32
BRICK_REACH = 0.04  # (ampm_rt::BRICK_REACH: no solid within it)
SHIFT_MAX = 0.5 * BRICK_REACH  # the most a surface is carried along its velocity from where it was traced
LOG = None
DIAG = True
WIN_DIAG = bool(os.environ.get('SIDECAR_WIN_DIAG'))
GRAV_SEEN = None
DROPS = None  # the drops of the game's films in the request being answered (parse)
GRAVITY = 9.81
# (a finish recorded in the game: the rehearsal's material; not in git - made with --record, copied here)
DEFAULT_REHEARSAL = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'rehearsal_requests.bin')
RECORD = None  # (--record: the game's requests, raw)
WINLOG = None  # (every exchange: seq t0 particles windows step_ms total_ms plans jets brick_points brick_age_ms on_solid
#                 pre_ms net_ms post_ms recv_ms shift_mm)


def say(m):
    line = time.strftime('%H:%M:%S ') + m
    print(line, flush=True)
    if LOG:
        with open(LOG, 'a', encoding='utf-8') as f:
            f.write(line + '\n')


class Sim:
    def __init__(self, a):
        import torch

        from rtmpm.runtime.session import LiquidSession

        self.torch = torch
        t0 = time.perf_counter()
        self.w = float(a.net_window)
        liquid = a.liquid
        if a.liquid.startswith('rules:'):
            liquid, read = rules_liquid(a.rules, a.liquid[6:], a.wall, a.dx)
            say('the liquid from the game\'s rules (%s, %s on %s): read %s' % (a.rules, a.liquid[6:], a.wall, read))
            say('  passed to the network: %s; friction %.0e (no slip), gravity %.2f' % (liquid, a.friction, a.gravity))
            if 'coagulationTime' in read and read['coagulationTime']:
                say('  not passed: coagulationTime %.0f s (the package has no field for a network that builds up after the jet)' % read['coagulationTime'])
        if getattr(a, 'film', 'off') == 'on':
            # (12-14, after the game's two runs side by side: kept - on by default, on polymer liquids where their
            # stress has relaxed: the game's semen has the elastic network, and the limiter's own default leaves those alone)
            try:
                import rtmpm.runtime.film as film_module
                if getattr(a, 'film_polymer', ''):
                    film_module.POLYMER = a.film_polymer
                say('the wall-film limiter: on, polymer liquids: %s' % film_module.POLYMER)
            except ImportError:
                a.film = 'off'
                say('the wall-film limiter: OFF - this package has no rtmpm.runtime.film (needs v0.2.5 or later, --pkg)')
        self.s = s = LiquidSession(a.weights, origin=(0.0, 0.0, 0.0), size=a.box, solid_box=a.sdf_box, capacity=a.particles,
                                   liquid=liquid, dx=a.dx, window=self.w, frames=a.frames, guard=a.guard != 'off',
                                   hold=a.hold != 'off', device=a.device, friction=getattr(a, 'friction', 1e6), gravity=getattr(a, 'gravity', 9.81),
                                   **({'film_limit': True} if getattr(a, 'film', 'off') == 'on' else {}))
        self.gravity = getattr(a, 'gravity', 9.81)
        # (to_film) thinner than the yield stress holds on a vertical wall: film
        ty = float(read.get('yieldStress') or 0.0) if a.liquid.startswith('rules:') else 0.0
        rho = float(read.get('density') or 1000.0) if a.liquid.startswith('rules:') else 1000.0
        self.film_on = getattr(a, 'to_film', 'off') == 'on'
        self.film_speed, self.film_dwell, self.film_reach = getattr(a, 'film_speed', 0.01), getattr(a, 'film_dwell', 0.375), getattr(a, 'film_reach', 0.014)
        self.film_thin = getattr(a, 'film_thin', 0.0) or (ty / (rho * max(self.gravity, 1.0)) if ty > 0.0 else 4.0e-4)
        self.filmed = 0
        self.from_film = 0
        self.still = None
        if self.film_on:
            say('to film: slower than %.0f mm/s on a solid (within %.0f mm) for %.2f s and thinner than %.2f mm' % (
                self.film_speed * 1e3, self.film_reach * 1e3, self.film_dwell, self.film_thin * 1e3))
        self.dev = s.device
        self.dx, self.res, self.fpw = s.dx, s.res, s.frames
        self.O = np.zeros(3)
        self.placed = False
        self.extrapolate = a.extrapolate != 'off'
        c = torch.arange(125, device=self.dev)
        self._cq = torch.stack([c // 25, (c // 5) % 5, c % 5], -1)
        self.windows = 0
        self.brick_age = []
        self.kind = 0
        self.clear()
        self.no_solids(all_of_it=True)
        say('network: %s through LiquidSession (%s), %s, window %.1f ms, %d frame(s) a window, capacity %d particles (%.0f mL), '
            'guard %s, hold %s; lattice %d x %d x %d cells of %.1f mm; the solids\' box %d x %d x %d nodes (%.0f MB); loaded in %.1f s' % (
                os.path.basename(a.weights), self.dev, a.liquid, self.w * 1e3, self.fpw, s.capacity,
                s.capacity * s.particle_volume * 1e6, a.guard, a.hold, *self.res, self.dx * 1e3, *s.solids.dims,
                np.prod(s.solids.dims) * 24 / 2**20, time.perf_counter() - t0))

    # ---------------------------------------------------------------------------------------- the liquid
    def clear(self):
        self.s.clear()
        self.birth = np.zeros(0, np.float64)  # by particle id (the game's clock)
        self.still = None  # by particle id: seconds it has lain slow on a solid (to_film)
        self.carry = {}
        self.laid_out = getattr(self, 'laid_out', 0)

    def place(self, nozzle):
        """The lattice round a jet's nozzle (game frame): its middle over it in x and z, a metre of it below (the floor,
        the bed); no solid until the game's bricks come. Only while the session holds no liquid."""
        torch = self.torch
        s = self.s
        E = np.array([(r - 1) * self.dx for r in self.res])
        c = np.asarray(nozzle, np.float64)
        O = np.array([c[0] - E[0] / 2, c[1] - 1.0, c[2] - E[2] / 2]).astype(np.float32)
        s.origin.copy_(torch.from_numpy(O).to(self.dev))
        self.O = O.astype(np.float64)
        s.solids.world = tuple(float(v) for v in self.O)
        self.no_solids(all_of_it=True)
        self.placed = True
        say('the lattice placed round the jet at %s (game frame): origin %s' % (np.round(c, 3).tolist(), np.round(self.O, 3).tolist()))

    def emit(self, t0, W, emitters):
        """Each jet's liquid of its part [t0 + a, t0 + b] of the exchange before, laid at t0 on its ballistic path ahead of
        the nozzle (rtmpm_sidecar.py Sim.emit, forward): a particle that left at t0 + s (s < 0) is where it is -s later, with
        its velocity then. At most an exchange of path (a late one brings more: laid denser on the last stretch)."""
        s_ = self.s
        dx, vp = self.dx, s_.particle_volume
        g = np.array([0.0, -G, 0.0])
        xs, vs, bs = [], [], []
        for e in emitters:
            eid, kind, pos, d, rate, speed, _spread, vel, ea, eb = e
            if rate <= 0 or speed <= 0 or eb <= ea:
                continue
            self.kind = kind
            vol = rate * (eb - ea) + self.carry.get(eid, 0.0)
            ea = max(ea, -W)
            span = eb - ea
            n = int(vol / vp)
            self.carry[eid] = vol - n * vp
            if n <= 0:
                continue
            p = np.asarray(pos, np.float64)
            d = np.asarray(d, np.float64)
            d = d / max(np.linalg.norm(d), 1e-9)
            u = np.asarray(vel, np.float64) + d * speed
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
            s = ea + (layer + 0.5) / layers * span
            rr = r * np.sqrt((k + 0.5) / nper) if nper > 1 else np.zeros(n)
            th = (k + layer) * 2.399963229728653
            off = rr[:, None] * (np.cos(th)[:, None] * a1 + np.sin(th)[:, None] * a2)
            xs.append(p + off - u * s[:, None] + 0.5 * g * (s * s)[:, None])
            vs.append(u - g * s[:, None])
            bs.append(t0 + s)
        if not xs:
            return 0
        xa, va, ba = np.concatenate(xs), np.concatenate(vs), np.concatenate(bs)
        lo = self.O + 3 * dx
        hi = self.O + np.array([(r - 1) * dx for r in self.res]) - 3 * dx
        inside = (xa > lo).all(1) & (xa < hi).all(1) & np.isfinite(xa).all(1) & np.isfinite(va).all(1)
        if not inside.all():
            self.laid_out += int((~inside).sum())
            xa, va, ba = xa[inside], va[inside], ba[inside]
            if not len(xa):
                return 0
        n = s_.add(xa.astype(np.float32), self.torch.from_numpy(va.astype(np.float32)).to(self.dev))
        # (ids run on from next_id: the births by id; what found no room in the capacity is counted in stats['refused'])
        self.birth = np.concatenate([self.birth[:s_.next_id - n], ba[:n]])
        return n

    # ---------------------------------------------------------------------------------------- the solids
    def no_solids(self, all_of_it=False):
        """Nothing within the bricks' reach: over the whole box, or where the last bricks were written."""
        sol = self.s.solids
        if all_of_it or getattr(self, 'lin', None) is None:
            sol.phi.fill_(BRICK_REACH)
            sol.vm[:, :3] = 0.0
            sol.vm[:, 3] = BRICK_REACH
        else:
            sol.phi[self.lin] = BRICK_REACH
            sol.vm[self.lin, :3] = 0.0
            sol.vm[self.lin, 3] = BRICK_REACH
        self.lin = self.phi0 = self.vn = None
        self.traced = 0.0

    def bricks(self, tiles, vals, traced):
        """The body as the game traced it at `traced` (game clock): tile indices on the lattice's tiles of 4 cells
        ((tx * nt.y + ty) * nt.z + tz), 5^3 points each (phi, the surface's velocity), into the session's SolidBox in
        place - the captured graphs read its tensors. The box moved over the bricks if they leave it. Which bricks and
        where the box goes on the host by brick (a few thousand), their points on the device with no sync."""
        torch = self.torch
        dev = self.dev
        sol = self.s.solids
        res, dims = self.res, sol.dims
        nt = [-(-r // 4) for r in res]
        t = tiles.astype(np.int64)
        tq = np.stack([t // (nt[1] * nt[2]), (t // nt[2]) % nt[1], t % nt[2]], -1)
        tlo = tq * 4
        thi = np.minimum(tq * 4 + 4, np.array(res) - 1)
        inres = (tq < np.array(nt)).all(1) & (tlo < np.array(res) - 1).all(1)
        if not inres.any():
            return 0
        lo, hi = tlo[inres].min(0), thi[inres].max(0)
        off = list(sol.off_host)
        moved = False
        if any(lo[i] < off[i] or hi[i] > off[i] + dims[i] - 1 for i in range(3)):
            old = list(sol.off_host)
            # (12-13, seen in the game: not a failure to hang - the liquid is thrown up, 2 - 3 torso depths. The box went to the
            # middle of THIS exchange's bricks: a build of the jets' path alone took it off the liquid lying on her - 1700
            # of 1729 particles outside the solids' box from one window to the next, thrown up at 2.6 m/s by the box's
            # edge values) the box goes the least that holds these bricks, and never off the liquid: the liquid's own
            # extent (2 % - 98 %, 6 cells round it) first, the bricks as far as the box then reaches
            need_lo, need_hi = [int(v) for v in lo], [int(v) for v in hi]
            if self.s.n:
                q = torch.quantile(self.s.x, torch.tensor([0.02, 0.98], device=dev), dim=0).cpu().numpy() / self.dx
                plo, phi_ = np.floor(q[0]).astype(int) - 6, np.ceil(q[1]).astype(int) + 6
            else:
                plo = phi_ = None
            off = []
            for i in range(3):
                o = old[i]
                o = min(o, need_lo[i])                      # the bricks' low side in
                o = max(o, need_hi[i] - dims[i] + 1)        # their high side in (wins over the low side if both cannot)
                if plo is not None:                         # the liquid in, over the bricks
                    if phi_[i] - plo[i] < dims[i]:
                        o = max(min(o, int(plo[i])), int(phi_[i]) - dims[i] + 1)
                    else:
                        o = int((plo[i] + phi_[i]) // 2 - dims[i] // 2)
                off.append(int(max(0, min(o, res[i] - dims[i]))))
            # (12-13: what the box held goes with it - emptied at every move, the liquid lying outside this exchange's
            # bricks had no solid under it: 3282 of 3877 particles at a finish's end, after the liquid had run off her
            # side and the bricks reached past the box) the old values at rest, where the old and the new box overlap
            if self.lin is not None:
                sol.phi[self.lin] = self.phi0
                sol.vm[self.lin, 3] = self.phi0
            keep_phi = sol.phi.view(*dims).clone()
            sol.place([float(self.O[i]) + off[i] * self.dx for i in range(3)])
            off = list(sol.off_host)
            self.no_solids(all_of_it=True)
            d = [off[i] - old[i] for i in range(3)]
            src = tuple(slice(max(0, d[i]), min(dims[i], dims[i] + d[i])) for i in range(3))
            dst = tuple(slice(max(0, -d[i]), min(dims[i], dims[i] - d[i])) for i in range(3))
            if all(q.stop > q.start for q in src):
                sol.phi.view(*dims)[dst] = keep_phi[src]
                sol.vm.view(*dims, 4)[dst + (3,)] = keep_phi[src]
            del keep_phi
            moved = True
            self.moves = getattr(self, 'moves', 0) + 1
        # (12-13, the replay of a game's requests: most of the liquid had no solid within reach and fell through her and the
        # bed - the solids were only where THIS exchange's bricks were, and an exchange without bricks, or with bricks
        # round where the liquid had been, left the rest bare) what was traced before stays where it was traced, at rest,
        # until its tile is traced again; all of it goes only when the box moves
        if moved:
            pass
        elif self.lin is not None:
            sol.phi[self.lin] = self.phi0
            sol.vm[self.lin, 3] = self.phi0
            sol.vm[self.lin, :3] = 0.0
            self.lin = self.phi0 = self.vn = None
        offa, dimsa = np.array(off), np.array(dims)
        keep = inres & ((tlo - offa) >= 0).all(1) & ((thi - offa) < dimsa).all(1)
        nk = int(keep.sum())
        if not nk:
            return 0
        tqd = torch.from_numpy(tq[keep]).to(dev)
        node = (tqd[:, None, :] * 4 + self._cq[None, :, :]).reshape(-1, 3)
        node = torch.minimum(node, torch.tensor([r - 1 for r in res], device=dev))  # (a tile past the lattice's last node)
        loc = node - torch.tensor(off, device=dev)
        lin = (loc[:, 0] * dims[1] + loc[:, 1]) * dims[2] + loc[:, 2]
        val = torch.from_numpy(vals[keep]).to(dev).reshape(-1, 4)
        val = torch.nan_to_num(val, nan=BRICK_REACH, posinf=BRICK_REACH, neginf=-BRICK_REACH)
        phi0 = val[:, 0].clamp(-BRICK_REACH, BRICK_REACH).contiguous()
        sol.phi[lin] = phi0
        sol.vm[lin, :3] = val[:, 1:4]
        sol.vm[lin, 3] = phi0
        # the surface's normal speed on the bricks' nodes: what carries phi through the batch's windows. The normal from
        # each brick's own 5^3 points (one-sided at its faces) - through the box, the bricks at the edge of the traced
        # region took the step to "nothing within reach" beside them for a surface (the probe: a floor sliding in its own
        # plane carried 20 mm at its edge)
        n = torch.stack(torch.gradient(phi0.view(nk, 5, 5, 5), dim=(1, 2, 3)), -1).reshape(-1, 3)
        ln = n.norm(dim=-1, keepdim=True)
        n = torch.where(ln > 1e-6, n / ln.clamp_min(1e-12), torch.zeros_like(n))
        self.lin, self.phi0, self.vn = lin, phi0, (val[:, 1:4] * n).sum(-1)
        self.traced = float(traced)
        return nk * 125

    def solids_at(self, t):
        """The solids at game time t: where they were traced, carried along their velocity (first order, the shift
        bounded). The largest shift [m] as a tensor (no sync)."""
        if self.lin is None or not self.extrapolate:
            return None
        sol = self.s.solids
        # (a build older than a few windows is not carried on: its velocity then says little of now)
        dt = t - self.traced
        if abs(dt) > 0.25:
            return None
        sh = (self.vn * dt).clamp(-SHIFT_MAX, SHIFT_MAX)
        p = self.phi0 - sh
        sol.phi[self.lin] = p
        sol.vm[self.lin, 3] = p
        return sh.abs().max()

    # ---------------------------------------------------------------------------------------- an exchange
    def to_film(self, W):
        """(2026-12-14: the network's liquid that has slowed down and is thin turns into film; a film that has
        gathered into a drop goes back to the network) The particles that lie on a solid (within `film_reach` of it), have
        moved slower than `film_speed` against it for `film_dwell` seconds, and whose liquid there is thinner than
        `film_thin` (the particles of the 27 cells round it over those cells' 9 dx^2: the layer's thickness) leave the
        network; the game lays each on the surface under it as that surface's film (32 bytes: where, its volume, the
        solid's normal there, the liquid's type | the layer's thickness in steps of 20 um << 4 - the ring AMPM hands its
        leftovers on with, LiquidAmpmBridge.hlsli). film_thin: what the yield stress holds on a vertical wall,
        tau_y / (rho g) (the rules: 3.9 Pa -> 0.39 mm) - thinner, it would not run; thicker stays the network's."""
        torch = self.torch
        s = self.s
        if not self.film_on or not s.n:
            return b''
        dev, dx, sol = self.dev, self.dx, s.solids
        if self.still is None or self.still.shape[0] < s.next_id:
            grown = torch.zeros(max(int(s.next_id) * 2, 4096), device=dev)
            if self.still is not None:
                grown[:self.still.shape[0]] = self.still
            self.still = grown
        cn = sol._clamp(torch.round(s.x / dx).long())
        li = sol._lin(cn)
        slow = ((s.v - sol.vm.index_select(0, li)[:, :3]).norm(dim=-1) < self.film_speed) & (sol.phi.index_select(0, li) < self.film_reach)
        lain = torch.where(slow, self.still[s.ids] + W, torch.zeros((), device=dev))
        self.still[s.ids] = lain
        cand = lain >= self.film_dwell
        if not bool(cand.any()):
            return b''
        self.report_turn = (getattr(self, 'report_turn', 0) + 1) % 8
        c = torch.floor(s.x / dx).long()
        key = (c[:, 0] * 2048 + c[:, 1]) * 2048 + c[:, 2]
        cells, count = torch.unique(key, return_counts=True)
        near = torch.zeros_like(key)
        for ox in (-1, 0, 1):
            for oy in (-1, 0, 1):
                for oz in (-1, 0, 1):
                    k2 = key + (ox * 2048 + oy) * 2048 + oz
                    at = torch.searchsorted(cells, k2).clamp_max(cells.shape[0] - 1)
                    near += count[at] * (cells[at] == k2)
        thick = near.float() * float(s.particle_volume) / (9.0 * dx * dx)
        take = cand & (thick < self.film_thin)
        # (12-14, seen in a live test: the dry traces after the H were dots - the thick liquid, the network's still, left none) the
        # resting liquid that stays the network's is REPORTED (kind bit 12: not handed on, not removed): an eighth of it an
        # exchange in turn, each particle about once a second; the game marks the layer's thickness on the surface under it
        # for the dry trace it keeps (AtlasTypes' b, 8 s without a report: gone)
        told = cand & ~take & ((s.ids % 8) == self.report_turn)
        report = b''
        m = int(told.sum())
        if m:
            if m > 1024:
                told = told & (torch.cumsum(told.long(), 0) <= 1024)
                m = 1024
            rep = np.zeros(m, dtype=[('x', '<f4', 3), ('vol', '<f4'), ('n', '<f4', 3), ('kind', '<u4')])
            cn2 = cn[told]
            rep['x'] = (s.x[told] + torch.tensor(self.O, device=dev, dtype=s.x.dtype)).float().cpu().numpy()
            rep['vol'], rep['n'] = float(s.particle_volume), sol._normal(cn2, li[told]).float().cpu().numpy()
            rep['kind'] = (int(self.kind) & 15) | (torch.clamp(torch.round(thick[told] / 2e-5), 1, 255).int().cpu().numpy().astype(np.uint32) << 4) | 0x1000
            report = rep.tobytes()
        n = int(take.sum())
        if not n:
            return report
        nrm = sol._normal(cn[take], li[take]).float()
        pos = (s.x[take] + torch.tensor(self.O, device=dev, dtype=s.x.dtype)).float()
        col = torch.clamp(torch.round(thick[take] / 2e-5), 1, 255).int()
        rec = np.zeros(n, dtype=[('x', '<f4', 3), ('vol', '<f4'), ('n', '<f4', 3), ('kind', '<u4')])
        rec['x'], rec['vol'], rec['n'] = pos.cpu().numpy(), float(s.particle_volume), nrm.cpu().numpy()
        rec['kind'] = (int(self.kind) & 15) | (col.cpu().numpy().astype(np.uint32) << 4)
        self.still[s.ids[take]] = 0.0
        s.remove(take)
        self.filmed += n
        return rec.tobytes() + report

    def take_drops(self, t0, drops):
        """(2026-12-14: a film that has gathered into a drop goes to the network) The drops the game's films
        made (each one particle's volume, the game told it this process' own): particles at rest where they are; the solid
        under them moves them as any."""
        s_ = self.s
        dx = self.dx
        xa = drops[:, :3].astype(np.float64)
        lo = self.O + 3 * dx
        hi = self.O + np.array([(r - 1) * dx for r in self.res]) - 3 * dx
        inside = (xa > lo).all(1) & (xa < hi).all(1) & np.isfinite(xa).all(1)
        xa = xa[inside]
        if not len(xa):
            return 0
        n = s_.add(xa.astype(np.float32), self.torch.zeros(len(xa), 3, device=self.dev))
        self.birth = np.concatenate([self.birth[:s_.next_id - n], np.full(n, t0)])
        self.from_film += n
        say('%d drops of the films taken (%d so far; %d as film so far)' % (n, self.from_film, self.filmed))
        return n

    def window(self, t0, W, caps, emitters, kill_y, bricks=None, gap=None):
        """One exchange with the game: `W` seconds from t0 as round(W / w) windows of the network, caps + 1 frames back
        (the start, each window's frames). The frames (caps + 1, n, 3), the births (n,), the timings."""
        torch = self.torch
        s = self.s
        dev = self.dev
        tw0 = time.perf_counter()
        removed0 = s.removed
        plans0 = s.stats['plans']
        # (the game skipped time since the last answer: the solid under each particle moved meanwhile - that answer's order)
        if gap is not None and gap.shape[0] == s.n and s.n:
            s.x = s.x + torch.from_numpy(gap).to(dev)
        if s.n and kill_y > -1e3:
            s.removed += s.remove(s.x[:, 1] + float(self.O[1]) < kill_y)
        film = self.to_film(W) if self.placed else b''
        if DROPS is not None and len(DROPS) and self.placed:
            self.take_drops(t0, DROPS)
        self.emit(t0, W, emitters)
        used, bricks_ms = 0, 0.0
        if bricks is not None:
            tb = time.perf_counter()
            used = self.bricks(bricks[0], bricks[1], bricks[2])
            bricks_ms = (time.perf_counter() - tb) * 1e3
        nw = max(1, int(round(W / self.w)))
        tw1 = time.perf_counter()
        seq = [(s.ids, s.positions().clone())]
        shift = None
        if s.n:
            for k in range(nw):
                sh = self.solids_at(t0 + k * self.w)
                shift = sh if shift is None or sh is None else torch.maximum(shift, sh)
                if WIN_DIAG:  # (a diagnosis with syncs: each window, the solids at the particles before it and the fastest rise after)
                    sol = s.solids
                    g = torch.round((s.x - torch.tensor(sol.off_host, device=dev) * self.dx) / self.dx).long()
                    dd = torch.tensor(sol.dims, device=dev)
                    ok = ((g >= 0) & (g < dd)).all(1)
                    li = ((g[:, 0] * sol.dims[1] + g[:, 1]) * sol.dims[2] + g[:, 2])[ok]
                    if not int(ok.sum()):
                        li = torch.zeros(1, dtype=torch.long, device=dev)
                    ph, vv = sol.phi[li], sol.vm[li]
                    x_before = s.x.clone()
                    ids_before = s.ids.clone()
                f = s.step()
                if WIN_DIAG:
                    m = torch.isin(ids_before, s.ids)
                    vy = (s.x[torch.isin(s.ids, ids_before)][:, 1] - x_before[m][:, 1]) / self.w if int(m.sum()) == s.n or True else None
                    say('  window %d of the exchange at %.3f (solids %s): at %d particles phi min %.1f mm / p1 %.1f / median %.1f, under -8 mm: %d, the solids\' speed there max %.2f m/s (up %.2f), vm distance min %.1f mm; after it the rise p99 %.2f max %.2f m/s, over 1.5 m/s: %d' % (
                        k, t0, 'as traced' if sh is None else 'carried %.1f mm at most, dt %.0f ms' % (float(sh) * 1e3, (t0 + k * self.w - self.traced) * 1e3), int(ok.sum()),
                        float(ph.min()) * 1e3, float(ph.quantile(0.01)) * 1e3, float(ph.median()) * 1e3, int((ph < -0.008).sum()), float(vv[:, :3].norm(dim=-1).max()), float(vv[:, 1].max()),
                        float(vv[:, 3].min()) * 1e3, float(vy.quantile(0.99)), float(vy.max()), int((vy > 1.5).sum())))
                seq.extend((f.ids, f.x[j]) for j in range(f.x.shape[0]))
            self.windows += nw
        n = s.n
        ids = s.ids
        # every frame over the particles that are left, in their order (a window takes out what left the lattice: the
        # frames before it had them)
        out = []
        for i_, x_ in seq:
            if x_.shape[0] != n:
                x_ = x_[torch.isin(i_, ids)]
            out.append(x_)
        if len(out) != caps + 1:  # (the game's frames a window are not this batch's: the nearest of them)
            pick = [min(len(out) - 1, round(j * (len(out) - 1) / caps)) for j in range(caps + 1)]
            out = [out[j] for j in pick]
        allf = torch.stack(out) if n else torch.zeros(caps + 1, 0, 3, device=dev)
        contact = s.solids.sample(s.x)[1] if n else torch.zeros(0, device=dev)
        # (a diagnosis, 12-13: where the liquid is against the solids as the network has them - inside one, or with none
        # within the bricks' reach; the question: why liquid that should hang on the wall did not)
        inside = nosolid = 0
        if n and DIAG:
            sol = s.solids
            cn = sol._clamp(torch.round(s.x / self.dx).long())
            ph = sol.phi.index_select(0, sol._lin(cn))
            inside, nosolid = int((ph < -0.5 * self.dx).sum()), int((ph >= BRICK_REACH - 1e-6).sum())
        vmax = float(s.v.norm(dim=-1).max()) if n else 0.0
        frames = allf.cpu().numpy().astype(np.float32)  # (the batch's one wait for the device)
        tw2 = time.perf_counter()
        birth = self.birth[ids.cpu().numpy()].astype(np.float32) if n else np.zeros(0, np.float32)
        return frames, birth, dict(
            step_ms=(tw2 - tw1) * 1e3, windows=nw if n else 0, removed=s.removed - removed0, vmax=vmax,
            plans=s.stats['plans'] - plans0, bricks_ms=bricks_ms, bricks=used, contact=contact.cpu().numpy().astype(np.float32),
            shift=float(shift) if shift is not None else 0.0, film=film,
            inside=inside, nosolid=nosolid,
            pre_ms=(tw1 - tw0) * 1e3, net_ms=(tw2 - tw1) * 1e3, post_ms=(time.perf_counter() - tw2) * 1e3)

    # ---------------------------------------------------------------------------------------- at load
    def rehearse_record(self, path, rounds=2):
        """The rehearsal on a game's own requests (--record of an earlier finish): the jets, her body's bricks and the
        exchanges as the game sent them, twice - the graphs are captured for the sizes the game really brings (12-13,
        the graphs compile at the start, not at the first forward; after the capsule's rehearsal a finish still planned
        4 - 10 times in play, 50 - 700 ms each)."""
        t0w = time.perf_counter()
        raw = open(path, 'rb').read()
        reqs, at = [], 0
        while at + 4 <= len(raw):
            (ln,) = struct.unpack_from('<I', raw, at)
            reqs.append(raw[at + 4:at + 4 + ln])
            at += 4 + ln
        del raw
        peak = n_ex = 0
        with self.s.rehearsal():
            for _ in range(rounds):
                self.clear()
                self.placed = False
                for msg in reqs:
                    _seq, t0, W, caps, flags, kill, ems, bricks, _gap = parse(msg)
                    if flags & 1:
                        self.clear()
                        self.placed = False
                    if not self.placed and ems:
                        self.place(np.array(ems[0][2], np.float64))
                    self.window(t0, W, caps, ems, kill, bricks if self.placed else None, None)
                    peak = max(peak, self.s.n)
                    n_ex += 1
        self.clear()
        self.no_solids(all_of_it=True)
        self.placed = False
        self.brick_age = []
        if self.dev.type == 'cuda':
            self.torch.cuda.empty_cache()
        say('rehearsal on %s: %d x %d exchanges of a game, %d particles at most, %d planning passes, %.1f s; the liquid cleared' % (
            os.path.basename(path), rounds, len(reqs), peak, self.s.stats['plans'], time.perf_counter() - t0w))

    def rehearse(self, seconds, batch, rounds=3, rate=12e-6, speed=1.2, jet_seconds=3.0):
        """The README's rehearsal: liquid like the game's through its life - a jet of the finish's size (36 mL) onto a
        capsule that moves to and fro over a floor (a quarter of a cell above a node plane), driven as the game drives an
        exchange (the jet's share laid at each batch's start) - so that every graph the play needs is captured here."""
        torch = self.torch
        s, sol, dx, w = self.s, self.s.solids, self.dx, self.w
        t0 = time.perf_counter()
        sol.place([float(self.O[i]) + ((self.res[i] - sol.dims[i]) // 2) * dx for i in range(3)])
        nodes = sol.nodes()
        cn = sol.corner
        ext = [(d - 1) * dx for d in sol.dims]
        yf = cn[1] + (round(0.25 * ext[1] / dx) + 0.25) * dx
        mid = (cn[0] + ext[0] / 2, yf + 0.16, cn[2] + ext[2] / 2)
        floor = nodes[..., 1] - yf
        half = max(0.02, min(0.2, ext[0] / 2 - 0.12))

        def centre(t):
            return 0.05 * math.sin(2 * math.pi * 1.5 * t)

        def solids(t):
            q = nodes.clone()
            q[..., 0] -= mid[0]
            q[..., 0] -= q[..., 0].clamp(-half, half)
            q[..., 1] -= mid[1]
            q[..., 2] -= mid[2] + centre(t)
            capsule = q.norm(dim=-1) - 0.09
            sol.fill(torch.minimum(capsule, floor), (0.0, 0.0, (centre(t + w) - centre(t)) / w), moving_phi=capsule)

        d = np.array([0.97, -0.25, 0.0])
        d /= np.linalg.norm(d)
        nozzle = [mid[0] - half - 0.05, mid[1] + 0.09 + 0.12, mid[2]]
        W = batch * w
        peak = 0
        with s.rehearsal():
            for _ in range(rounds):  # (twice, as the package's example: a splashing liquid never spreads the same way)
                self.clear()
                t = 0.0
                while t < seconds - 1e-9:
                    if 0 < t <= jet_seconds:
                        # (the first round a slow jet; the others as the game's finish: three jets at 3.5 m/s that
                        # scatter over the capsule and the floor - the replay of a game planned 4-6 times in play
                        # after a rehearsal of the slow jet alone)
                        if _ == 0:
                            js = [(9999, 0, nozzle, d.tolist(), rate, speed, 0.0, [0.0, 0.0, 0.0], -W, 0.0)]
                        else:
                            js = [(9990 + j, 0, nozzle, [0.97, -0.25 - 0.2 * j, 0.25 * (j - 1)], rate * 0.6, 3.5, 0.0,
                                   [0.0, 0.0, 0.0], -W, 0.0) for j in range(3)]
                        self.emit(t, W, js)
                    for k in range(batch):
                        solids(t + k * w)
                        s.step()
                    t += W
                peak = max(peak, s.n)
        self.clear()
        self.no_solids(all_of_it=True)
        self.placed = False
        del nodes, floor
        if self.dev.type == 'cuda':
            torch.cuda.empty_cache()
        say('rehearsal: %d x %.1f s, %d particles at its end, %d planning passes, %.1f s; the liquid cleared' % (
            rounds, seconds, peak, self.s.stats['plans'], time.perf_counter() - t0))


# ----------------------------------------------------------------------------------------------- the socket
def recv_exact(c, n):
    b = bytearray()
    while len(b) < n:
        part = c.recv(n - len(b))
        if not part:
            raise ConnectionError('closed')
        b += part
    return bytes(b)


def rules_liquid(rules_dir, name='semen', wall='skin', dx=0.004):
    """The game's own liquid (rules/kksrt-default/body-fluids.yaml profiles.liquids.<name>: real values, fixed) and the
    wall's wetting (wetting.yaml profiles.wetting.<wall>) as the package's LiquidParams fields, and what was read (12-13,
    all the physical parameters are passed before a run - until then the sidecar passed the name semen_nv alone: no
    surface tension, no elastic network, half the measured yield stress). No YAML reader in the network's environment:
    the block's own "key: number" lines.
      density, viscosity (Cross zero-shear), shearThinning.viscosityInfinite / time / exponent (flow_index = 1 - exponent,
      the package's Cross form), surfaceTension -> the fields of the same meaning;
      elasticity.shearModulus G, relaxationTime -> polymer_viscosity = G x relaxationTime, relaxation_time;
      elasticity.breakingStress + yieldStress -> network_yield (the package's own sum for the coagulum: its semen is
      breaking 40 + yield 3.9 = 43.9 Pa); no elasticity: yieldStress -> yield_stress;
      the wall's receding contact angle -> adhesion = surfaceTension (1 + cos) / dx [Pa] (the work of adhesion over a
      cell: this line's estimate - the rules have no adhesion pressure)."""
    import re

    def block(path, key):
        lines = open(path, encoding='utf-8').read().splitlines()
        out, on = [], False
        for ln in lines:
            if re.match(r'^    %s:\s*$' % re.escape(key), ln):
                on = True
                continue
            if on and re.match(r'^    \S', ln):
                break
            if on:
                out.append(ln.split('#')[0])
        return out

    def num(lines, key):
        for ln in lines:
            m = re.match(r'^\s+%s:\s*([-+0-9.eE]+)\s*$' % re.escape(key), ln)
            if m:
                return float(m.group(1))
        return None

    b = block(os.path.join(rules_dir, 'body-fluids.yaml'), name)
    if not b:
        raise SystemExit('no liquid %r in %s' % (name, rules_dir))
    read = {k: num(b, k) for k in ('density', 'viscosity', 'yieldStress', 'viscosityInfinite', 'time', 'exponent', 'shearModulus',
                                   'relaxationTime', 'breakingStress', 'coagulationTime', 'surfaceTension')}
    lp = dict(density=read['density'], viscosity=read['viscosity'])
    if read['viscosityInfinite'] is not None:
        lp.update(viscosity_inf=read['viscosityInfinite'], cross_time=read['time'], flow_index=1.0 - read['exponent'])
    ty = read['yieldStress'] or 0.0
    if read['shearModulus']:
        lp.update(polymer_viscosity=read['shearModulus'] * read['relaxationTime'], relaxation_time=read['relaxationTime'],
                  network_yield=(read['breakingStress'] or 0.0) + ty)
    elif ty:
        lp.update(yield_stress=ty)
    if read['surfaceTension']:
        lp.update(surface_tension=read['surfaceTension'])
    w = block(os.path.join(rules_dir, 'wetting.yaml'), wall)
    angle = None
    for ln in w:
        m = re.match(r'^\s+contactAngle:\s*\[\s*([0-9.]+)\s*,\s*([0-9.]+)\s*\]', ln)
        if m:
            angle = (float(m.group(1)), float(m.group(2)))
    if angle and read['surfaceTension']:
        lp.update(adhesion=read['surfaceTension'] * (1.0 + math.cos(math.radians(angle[1]))) / dx)
    read['contactAngle'] = angle
    return lp, read


def parse(msg):
    """A request of the game: seq, t0, W, caps, flags, kill height, the jets, the bricks (tiles, values, traced at) or None,
    the gap or None."""
    magic, seq, t0, W, caps, flags, _grav, kill, ne, _ = REQ_HEAD.unpack_from(msg, 0)
    if magic != REQ_MAGIC:
        raise ValueError('a request without its magic')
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
        bricks = (tiles, vals, tb)
        at += nb * 2004
    gap = None
    if flags & 4:
        (ng,) = struct.unpack_from('<I', msg, at)
        at += 4
        gap = np.frombuffer(msg, np.float32, ng * 3, at).reshape(ng, 3).copy()
        at += ng * 12
    global DROPS
    DROPS = None
    if flags & 8:  # (12-14) the drops the game's films gathered: x y z (the world), the volume
        (nd,) = struct.unpack_from('<I', msg, at)
        at += 4
        DROPS = np.frombuffer(msg, np.float32, nd * 4, at).reshape(nd, 4).copy()
    global GRAV_SEEN
    if GRAV_SEEN is None or abs(_grav - GRAV_SEEN) > 1e-3:
        GRAV_SEEN = _grav
        say('the game\'s gravity: %.3f m/s2%s' % (_grav, '' if abs(_grav - GRAVITY) < 0.01 else ' - NOT the network\'s %.3f (start the sidecar with --gravity)' % GRAVITY))
    return seq, t0, W, caps, flags, kill, ems, bricks, gap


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
        sim.placed = False
        stats = []
        plans_play = 0
        warned = False
        try:
            while True:
                (ln,) = struct.unpack('<I', recv_exact(c, 4))
                tr = time.perf_counter()
                msg = recv_exact(c, ln)
                tw = time.perf_counter()
                if RECORD:  # (every request as it came: tools/liquid_neural/v2_replay.py sends them again with no game)
                    with open(RECORD, 'ab') as rf:
                        rf.write(struct.pack('<I', ln) + msg)
                seq, t0, W, caps, flags, kill, ems, bricks, gap = parse(msg)
                if not warned and (abs(W / sim.w - round(W / sim.w)) > 1e-3 or caps != max(1, round(W / sim.w)) * sim.fpw):
                    say('WARNING: the game asks for %.1f ms with %d frames; the network steps %.2f ms windows of %d frame(s): '
                        'the nearest frames are sent (set LIQUID_NEURAL_WINDOW to a multiple of the window, LIQUID_NEURAL_CAPS '
                        'to its windows x frames)' % (W * 1e3, caps, sim.w * 1e3, sim.fpw))
                    warned = True
                if flags & 1:
                    sim.clear()
                    sim.placed = False  # (placed again round the next pour's jet)
                    say('cleared (the game)')
                if bricks is not None:
                    sim.brick_age.append(t0 - bricks[2])
                if not sim.placed and ems:
                    sim.place(np.array(ems[0][2], np.float64))
                frames, birth, st = sim.window(t0, W, caps, ems, kill, bricks if sim.placed else None, gap)
                n = frames.shape[1]
                total = (time.perf_counter() - tw) * 1e3
                pv = sim.s.particle_volume
                plans_play += st['plans']
                head = RESP_HEAD.pack(RESP_MAGIC, n, frames.shape[0], sim.kind, t0, W, sim.dx, pv, st['step_ms'], total, 0, 0, 1.0,
                                      st['removed'], st['bricks_ms'], st['vmax'], *(float(v) for v in sim.O),
                                      *(sim.res if sim.placed else (0, 0, 0)), st['bricks'], 0, 0)
                # (after the contacts: the particles handed on as film - their count, 32 bytes each; an older game stops reading before)
                body = head + frames.tobytes() + birth.tobytes() + st['contact'].tobytes() + struct.pack('<I', len(st['film']) // 32) + st['film']
                c.sendall(struct.pack('<I', len(body)) + body)
                stats.append((t0, n, st['step_ms'], total))
                nc = int((st['contact'] > 0.5).sum())
                age = sim.brick_age[-1] * 1e3 if bricks is not None else -1.0
                if WINLOG:
                    with open(WINLOG, 'a', encoding='utf-8') as f:
                        f.write('%d %.4f %d %d %.2f %.2f %d %d %d %.1f %d %.1f %.1f %.1f %.1f %.2f' % (
                            seq, t0, n, st['windows'], st['step_ms'], total, st['plans'], len(ems), st['bricks'], age, nc,
                            st['pre_ms'], st['net_ms'], st['post_ms'], (tw - tr) * 1e3, st['shift'] * 1e3) + chr(10))
                if seq % 8 == 0 or seq < 4 or st['plans'] or RECORD is None:
                    say('exchange %d at %.3f s: %d particles (%.2f mL), %d windows in %.1f ms, all %.1f ms (%.2fx real time), %d removed, '
                        'jets %d, planning passes %d (in play so far %d), refused %d; the body: %s, %d on it' % (
                            seq, t0, n, n * pv * 1e6, st['windows'], st['step_ms'], total, W * 1e3 / max(total, 1e-3), st['removed'],
                            sum(1 for e in ems if e[4] > 0), st['plans'], plans_play, sim.s.stats['refused'],
                            ('%d brick points in %.1f ms, traced %.0f ms before, carried at most %.1f mm' % (
                                st['bricks'], st['bricks_ms'], age, st['shift'] * 1e3)) if bricks is not None else
                            ('of an earlier exchange' if sim.lin is not None else 'none'), nc)
                        + '; inside a solid %d, no solid within reach %d' % (st['inside'], st['nosolid']))
        except (ConnectionError, OSError) as e:
            say('the game went (%s) after %d exchanges; planning passes in play %d' % (e, len(stats), plans_play))
            if stats:
                ms = np.array([q[3] for q in stats])
                say('exchanges: all-in median %.1f ms, p95 %.1f, max %.1f' % (np.median(ms), np.percentile(ms, 95), ms.max()))
        finally:
            c.close()


def gpu_priority(cls):
    """This process's GPU scheduling priority class (D3DKMT: 0 idle .. 2 normal, 3 above normal, 4 high) set; the class
    read back (None: not Windows, or refused)."""
    try:
        import ctypes
        from ctypes import wintypes

        k, g = ctypes.windll.kernel32, ctypes.windll.gdi32
        k.GetCurrentProcess.restype = wintypes.HANDLE
        h = k.GetCurrentProcess()
        g.D3DKMTSetProcessSchedulingPriorityClass.argtypes = [wintypes.HANDLE, ctypes.c_int]
        g.D3DKMTSetProcessSchedulingPriorityClass(h, int(cls))
        now = ctypes.c_int(-1)
        g.D3DKMTGetProcessSchedulingPriorityClass.argtypes = [wintypes.HANDLE, ctypes.POINTER(ctypes.c_int)]
        g.D3DKMTGetProcessSchedulingPriorityClass(h, ctypes.byref(now))
        return now.value
    except (AttributeError, OSError):
        return None


def main():
    global LOG, WINLOG, RECORD
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument('--port', type=int, default=47613)
    ap.add_argument('--dx', type=float, default=0.004)
    ap.add_argument('--net-window', type=float, default=0.015625, help='the network\'s window: 0.015625 (the README: use this one) '
                    'or 0.03125 (liquid on moving skin slides 12 mm); longer ones are not trained')
    ap.add_argument('--frames', type=int, default=1, help='frames a window of the network (the game\'s LIQUID_NEURAL_CAPS = the '
                    'exchange\'s windows x this)')
    ap.add_argument('--batch', type=int, default=8, help='windows an exchange in the rehearsal (the game: 125 ms = 8)')
    ap.add_argument('--liquid', default='rules:semen', help='rules:<name>: the game\'s own liquid, every physical value from the rules (the default); or a liquid of the package: semen_nv, semen, semen_thin, ...')
    ap.add_argument('--rules', default=RULES)
    ap.add_argument('--wall', default='skin', help='the wetting profile of the walls (wetting.yaml): its receding contact angle gives the adhesion')
    ap.add_argument('--friction', type=float, default=1e6, help='the walls\' friction (1e6: no slip, skin - the package\'s default)')
    ap.add_argument('--gravity', type=float, default=9.81, help='as the game sends it (a request with another value is logged)')
    ap.add_argument('--box', default='2.4,1.8,2.4', help='the lattice, m (its size costs nothing)')
    ap.add_argument('--sdf-box', default='1.0,0.64,1.15', help='the solids\' node box over the game\'s bricks, m (24 bytes a node)')
    ap.add_argument('--particles', type=int, default=10240, help='the particle capacity (8 uL each at 4 mm: 10240 = 82 mL; a finish of the game pours about 77 mL)')
    ap.add_argument('--guard', choices=('on', 'off'), default='on')
    ap.add_argument('--hold', choices=('on', 'off'), default='on')
    ap.add_argument('--to-film', choices=('on', 'off'), default='on', help='slow, thin liquid lying on a solid leaves the network as that surface\'s film (to_film)')
    ap.add_argument('--film-speed', type=float, default=0.01, help='m/s against the solid under it')
    ap.add_argument('--film-dwell', type=float, default=0.375, help='seconds that slow (three exchanges of the game)')
    ap.add_argument('--film-thin', type=float, default=0.0, help='m: thinner than this turns into film (0: tau_y / (rho g) of the liquid, 0.4 mm without one)')
    ap.add_argument('--film-reach', type=float, default=0.014, help='m from the solid (the network rests liquid ~10 mm over a surface, 12-13)')
    ap.add_argument('--film-polymer', choices=('', 'skip', 'relaxed', 'all'), default='relaxed', help='with --film on: rtmpm.runtime.film.POLYMER (the package\'s default skip: a liquid with the elastic network, the game\'s semen, is not limited)')
    ap.add_argument('--film', choices=('on', 'off'), default='on', help='the wall-film limiter (rtmpm.runtime.film, 2026-12-14: optional; needs a package that has it, --pkg)')
    ap.add_argument('--extrapolate', choices=('on', 'off'), default='on', help='the solids carried along their velocity inside a batch')
    ap.add_argument('--warmup', type=float, default=4.0, help='the rehearsal: simulated seconds a round, two rounds (0: none - stalls '
                    'of 80 - 170 ms in play)')
    ap.add_argument('--device', default='cuda', help='cpu: only to check the wiring (no graphs, slow)')
    ap.add_argument('--gpu-class', type=int, default=-1, help='GPU scheduling priority class of this process (2 normal, 3 above '
                    'normal, 4 high; -1: as started). The README (v0.2.3): beside a game that fills the GPU a window is held '
                    '0.3 - 0.6 s whatever the liquid - Windows shares the GPU by time slices')
    ap.add_argument('--pkg', default=PKG)
    ap.add_argument('--weights', default='')
    ap.add_argument('--log', default='')
    ap.add_argument('--rehearse-record', default=DEFAULT_REHEARSAL, help='a game\'s recorded requests (--record) to rehearse on at load, after the capsule')
    ap.add_argument('--record', default='', help='every request of the game, raw, into this file (v2_replay.py replays it)')
    a = ap.parse_args()
    LOG = a.log or None
    RECORD = a.record or None
    global GRAVITY
    GRAVITY = a.gravity
    WINLOG = (os.path.splitext(a.log)[0] + '_windows.txt') if a.log else None
    sys.path.insert(0, os.path.join(a.pkg, 'src'))
    a.weights = a.weights or os.path.join(a.pkg, 'weights', 's1_moving_v0.2_1600000.pt')
    os.environ.setdefault('TRITON_DEFAULT_FP_FUSION', '1')
    # (the package's README 9: the kernels' compile cache in a directory nothing cleans - compiled once, at a load)
    os.environ.setdefault('TRITON_CACHE_DIR', os.path.join(os.path.expanduser('~'), '.cache', 'rtmpm_triton'))
    # (v0.2.3, the README's rule 5) cuBLAS without a workspace, set before the process's first CUDA matmul - torch is not
    # imported yet here: the workspace's address is baked into every captured graph and a later capture frees it, so an
    # earlier graph's replay wrote into freed memory (on Windows an illegal access now and then, v0.2.1 and before). Not
    # setdefault: a value from the environment that started this process would bring the fault back.
    for key, want in (('CUBLAS_WORKSPACE_CONFIG', ':0:0'), ('CUBLASLT_WORKSPACE_SIZE', '0')):
        had = os.environ.get(key)
        os.environ[key] = want
        if had not in (None, want):
            say('%s was %r in the environment: set to %r (the CUDA graphs need it)' % (key, had, want))
    if 'torch' in sys.modules:
        say('WARNING: torch was imported before the cuBLAS workspace was switched off')
    version = '?'
    try:
        with open(os.path.join(a.pkg, 'pyproject.toml'), encoding='utf-8') as f:
            version = next((ln.split('"')[1] for ln in f if ln.startswith('version')), '?')
    except OSError:
        pass
    say('the package: %s, version %s' % (a.pkg, version))
    if a.gpu_class >= 0:
        say('GPU scheduling class of this process: asked %d, now %s' % (a.gpu_class, gpu_priority(a.gpu_class)))
    import warnings

    warnings.showwarning = lambda m, c, fn, ln, *r: say('WARNING (%s:%s): %s' % (os.path.basename(str(fn)), ln, m))
    t0 = time.perf_counter()
    a.box = [float(v) for v in a.box.split(',')]
    a.sdf_box = [float(v) for v in a.sdf_box.split(',')]
    if not any(abs(a.net_window - v) < 1e-9 for v in (0.015625, 0.03125)):
        say('WARNING: a window of %.2f ms: v0.2 is trained for 15.6 and 31.3 ms only' % (a.net_window * 1e3))
    sim = Sim(a)
    if a.warmup > 0:
        sim.rehearse(a.warmup, a.batch)
        if a.rehearse_record and os.path.exists(a.rehearse_record):
            sim.rehearse_record(a.rehearse_record)
        elif a.rehearse_record:
            say('no recording at %s: the capsule rehearsal alone (a finish may plan in play)' % a.rehearse_record)
    else:
        say('no rehearsal: the first windows of each size will stall (planning)')
    say('ready in %.1f s: RTMPM v0.2, dx %.1f mm, window %.2f ms, %s' % (time.perf_counter() - t0, a.dx * 1e3, a.net_window * 1e3, a.liquid))
    serve(sim, a.port)


if __name__ == '__main__':
    main()
