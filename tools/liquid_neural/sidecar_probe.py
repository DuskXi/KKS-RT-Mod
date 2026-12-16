"""The liquid line, 2026-12-06: rtmpm_sidecar.py driven as the game would (its socket, its messages), without the game:
a jet from one of a scene's shots (emitters.json of kp/liquid_scenes/<pose>: the realistic spurt train or a constant jet),
windows requested in time, every window's frames checked (counts, finite, the step between frames, births in order).

    python -I tools/liquid_neural/sidecar_probe.py --scene <notes>/liquid_scenes/missionary --seconds 6
        [--port 47613] [--shot belly] [--out frames.npz]
"""
import argparse
import json
import math
import os
import socket
import struct
import time

import numpy as np

REQ_HEAD = struct.Struct('<IIddIIffII')
BRICK_REACH_P = 0.04
EMITTER = struct.Struct('<ii3f3ffff3fff')
RESP_HEAD = struct.Struct('<IIIiddffffIIfIffdddIIIIII')
BRICK_HEAD = struct.Struct('<Id')


def recv_exact(c, n):
    b = bytearray()
    while len(b) < n:
        part = c.recv(n - len(b))
        if not part:
            raise ConnectionError('closed')
        b += part
    return bytes(b)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--scene', required=True)
    ap.add_argument('--port', type=int, default=47613)
    ap.add_argument('--seconds', type=float, default=6.0)
    ap.add_argument('--window', type=float, default=0.125)
    ap.add_argument('--caps', type=int, default=8)
    ap.add_argument('--shot', default='lower_belly')
    ap.add_argument('--out', default='')
    ap.add_argument('--plane', default='', help='y,vx,vz,from: the body replaced by a floor at height y (game frame) moving at (vx, 0, vz) '
                    'from game time `from` on, sent as the game sends its bricks (each window)')
    ap.add_argument('--late', type=int, default=0, help='every k-th window starts 0.8 s late (the game skipping ahead while the '
                    'network is behind): its jets share the 0.8 s')
    ap.add_argument('--emit', default='', help='x,y,z,dx,dy,dz,speed,rate mL/s,seconds: one jet (the game frame) instead of the scene shots')
    a = ap.parse_args()
    if a.emit:
        f = [float(v) for v in a.emit.split(',')]
        em = {'shots': [{'mode': 'given', 'target': a.shot, 'position': f[0:3], 'direction': f[3:6], 'speed': f[6]}],
              'spurtTrain': {'spurts': [{'start': 0.2, 'seconds': f[8], 'millilitres': f[7] * f[8], 'peakSpeed': f[6], 'const': True}]}}
    else:
        em = json.load(open(os.path.join(a.scene, 'emitters.json'), encoding='utf-8'))
    shots = em['shots']
    shot = next((s for s in shots if a.shot in s.get('target', '')), shots[0])
    p, d = np.array(shot['position']), np.array(shot['direction'])
    spurts = em['spurtTrain']['spurts']
    print('shot: %s %s from %s along %s; %d spurts, %.1f mL' % (shot.get('mode'), shot.get('target'), np.round(p, 3).tolist(),
                                                                 np.round(d, 3).tolist(), len(spurts), sum(s['millilitres'] for s in spurts)))

    def jets(t0, W):
        out = []
        for i, s in enumerate(spurts):
            mid = t0 + 0.5 * W
            u = (mid - s['start']) / s['seconds']
            if 0 <= u < 1 and s.get('const'):
                out.append((i, 0, p.tolist(), d.tolist(), s['millilitres'] * 1e-6 / s['seconds'], s['peakSpeed'], 0.0, [0.0, 0.0, 0.0]))
            elif 0 <= u < 1:
                speed = s['peakSpeed'] * math.sin(math.pi * u)
                area = s['millilitres'] * 1e-6 / (s['peakSpeed'] * s['seconds'] * 2 / math.pi)
                out.append((i, 0, p.tolist(), d.tolist(), area * speed, max(speed, 0.05), 0.0, [0.0, 0.0, 0.0]))
        return out

    lattice = {}
    pl = [float(v) for v in a.plane.split(',')] if a.plane else None
    last_x = [None]

    def plane_bricks(t):
        # the floor at y, moving from `from` on: phi = y - floor, its velocity; tiles round the liquid's last frame (or the
        # nozzle) and 3 tiles more, on the game-frame tile lattice the sidecar's answers give
        if 'og' not in lattice:
            return None
        og, res, dx = lattice['og'], lattice['res'], lattice['dx']
        nt = [-(-r // 4) for r in res]
        moving = t >= pl[3]
        off = np.array([pl[1], 0.0, pl[2]]) * max(t - pl[3], 0.0)
        pts = last_x[0] if last_x[0] is not None and len(last_x[0]) else p[None, :]
        tq = np.floor((pts - og) / (4 * dx)).astype(int)
        lo, hi = tq.min(0) - 3, tq.max(0) + 3
        lo[1] = min(lo[1], int((pl[0] - og[1]) / (4 * dx)) - 1)
        lo, hi = np.maximum(lo, 0), np.minimum(hi, np.array(nt) - 1)
        g = np.stack(np.meshgrid(*[np.arange(lo[i], hi[i] + 1) for i in range(3)], indexing='ij'), -1).reshape(-1, 3)
        g = g[:4096]
        cq = np.stack(np.meshgrid(np.arange(5), np.arange(5), np.arange(5), indexing='ij'), -1).reshape(-1, 3)
        P = og + (g[:, None, :] * 4 + cq[None]) * dx
        phi = np.clip(P[..., 1] - pl[0], -BRICK_REACH_P, BRICK_REACH_P)
        vals = np.zeros((len(g), 125, 4), np.float32)
        vals[..., 0] = phi
        if moving:
            vals[..., 1], vals[..., 3] = pl[1], pl[2]
        idx = ((g[:, 0] * nt[1] + g[:, 1]) * nt[2] + g[:, 2]).astype(np.uint32)
        rec = np.zeros(len(g), np.dtype([('t', '<u4'), ('v', '<f4', (500,))]))
        rec['t'] = idx
        rec['v'] = vals.reshape(len(g), 500)
        _ = off
        return BRICK_HEAD.pack(len(g), t) + rec.tobytes()

    c = socket.create_connection(('127.0.0.1', a.port))
    c.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    W, t, k = a.window, 0.0, 0
    walls, ns, keep = [], [], []
    while t < a.seconds - 1e-9:
        lag = 0.8 if a.late and k and k % a.late == 0 else 0.0
        t += lag
        ems = jets(t - W, W)  # (the jets of the window before: the network lays them ahead of the nozzle at t)
        bricks = plane_bricks(t) if a.plane else None
        msg = REQ_HEAD.pack(0x5154524B, k, t, W, a.caps, 2 if bricks else 0, 9.81, -1e9, len(ems), 0)
        for e in ems:
            msg += EMITTER.pack(e[0], e[1], *e[2], *e[3], e[4], e[5], e[6], *e[7], -W - lag, 0.0)
        if bricks:
            msg += bricks
        t0 = time.perf_counter()
        c.sendall(struct.pack('<I', len(msg)) + msg)
        (ln,) = struct.unpack('<I', recv_exact(c, 4))
        body = recv_exact(c, ln)
        walls.append((time.perf_counter() - t0) * 1e3)
        h = RESP_HEAD.unpack_from(body, 0)
        n, F = h[1], h[2]
        lattice.update(og=np.array(h[16:19]), res=h[19:22], dx=h[6])
        fr = np.frombuffer(body, np.float32, F * n * 3, RESP_HEAD.size).reshape(F, n, 3)
        birth = np.frombuffer(body, np.float32, n, RESP_HEAD.size + F * n * 12)
        ns.append(n)
        contact = np.frombuffer(body, np.float32, n, RESP_HEAD.size + F * n * 12 + n * 4)
        if n:
            last_x[0] = fr[-1]
            if pl and k % 4 == 0:
                on = contact > 0.5
                print('  t %.3f: %d on the floor, their x mean %.4f (the floor moved %.4f), y p50 %.4f' % (
                    t + W, on.sum(), fr[-1][on, 0].mean() if on.any() else float('nan'), pl[1] * max(t + W - pl[3], 0), np.median(fr[-1][:, 1])))
            assert np.isfinite(fr).all(), 'non-finite frames at window %d' % k
            step = np.linalg.norm(np.diff(fr, axis=0), axis=-1)
            born = birth <= t + W
            if k % 8 == 0:
                print('window %d t %.3f: %d particles (%d born by its end), frames %d, step between frames p50 %.2f p99 %.2f max %.2f mm, '
                      'sidecar %.1f ms all %.1f ms, round trip %.1f ms' % (k, t, n, born.sum(), F, np.median(step) * 1e3,
                                                                            np.percentile(step, 99) * 1e3, step.max() * 1e3, h[9], h[8], walls[-1]))
            if a.out:
                keep.append((t, fr.copy(), birth.copy()))
        t += W
        k += 1
    c.close()
    if n:
        last = fr[-1][birth <= t]
        print('the liquid at the end (game frame): %d particles; y p5/50/95 %.3f %.3f %.3f; x %.3f..%.3f; z %.3f..%.3f' % (
            len(last), *np.percentile(last[:, 1], [5, 50, 95]), last[:, 0].min(), last[:, 0].max(), last[:, 2].min(), last[:, 2].max()))
        np.save(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'obj', 'check', 'probe_last.npy'), last)
    w = np.array(walls)
    print('%d windows: round trip median %.1f ms, p95 %.1f, max %.1f (window %.0f ms: %.2fx real time at the median); particles at the end %d' % (
        len(w), np.median(w), np.percentile(w, 95), w.max(), W * 1e3, W * 1e3 / np.median(w), ns[-1]))
    if a.out and keep:
        np.savez_compressed(a.out, t=np.array([x[0] for x in keep]), frames=np.array([x[1] for x in keep], dtype=object),
                            birth=np.array([x[2] for x in keep], dtype=object), allow_pickle=True)


if __name__ == '__main__':
    main()
