"""液体线：把 rtmpm_sidecar_v2.py --record 录下的游戏请求原样重发给一个 sidecar（不带游戏）。
用来分清"游戏里慢 / 液体没挂住"是对接本身的问题还是与游戏抢显卡：同样的请求，脱离游戏再跑一遍。

    python -I v2_replay.py --record <requests.bin> --port 47641 [--pace] [--dump out.npz]

--pace：按请求里的时间戳实时发送（默认尽快发）。每次交换打印粒子数、往返耗时、末帧的高度分布、贴在固体上的粒子数。
"""
import argparse
import socket
import struct
import sys
import time

import numpy as np

REQ_HEAD = struct.Struct('<IIddIIffII')
RESP_HEAD = struct.Struct('<IIIiddffffIIfIffdddIIIIII')


def recv_exact(c, n):
    b = bytearray()
    while len(b) < n:
        part = c.recv(n - len(b))
        if not part:
            raise ConnectionError('closed')
        b += part
    return bytes(b)


def main():
    sys.stdout.reconfigure(encoding='utf-8')  # （-I 不认 PYTHONUTF8）
    ap = argparse.ArgumentParser(description='重放录下的游戏请求')
    ap.add_argument('--record', required=True)
    ap.add_argument('--port', type=int, default=47641)
    ap.add_argument('--pace', action='store_true')
    ap.add_argument('--dump', default='', help='每次交换末帧的粒子位置存成 npz')
    ap.add_argument('--scene', default='')  # （gpu_probe_run.py 固定会传，忽略）
    a = ap.parse_args()
    raw = open(a.record, 'rb').read()
    reqs, at = [], 0
    while at + 4 <= len(raw):
        (ln,) = struct.unpack_from('<I', raw, at)
        reqs.append(raw[at + 4:at + 4 + ln])
        at += 4 + ln
    print('录制里有 %d 次请求，共 %.1f MB' % (len(reqs), len(raw) / 2**20))
    c = socket.create_connection(('127.0.0.1', a.port))
    c.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    walls, rows, last, ups = [], [], {}, []
    wall0 = time.perf_counter()
    tfirst = None
    for i, msg in enumerate(reqs):
        _, seq, t0, W, caps, flags, _g, kill, ne, _ = REQ_HEAD.unpack_from(msg, 0)
        if tfirst is None and ne:
            tfirst = t0
            wall0 = time.perf_counter()
        if a.pace and tfirst is not None:
            wait = (t0 - tfirst) - (time.perf_counter() - wall0)
            if wait > 0:
                time.sleep(wait)
        ts = time.perf_counter()
        c.sendall(struct.pack('<I', len(msg)) + msg)
        (ln,) = struct.unpack('<I', recv_exact(c, 4))
        body = recv_exact(c, ln)
        ms = (time.perf_counter() - ts) * 1e3
        h = RESP_HEAD.unpack_from(body, 0)
        n, F = h[1], h[2]
        if not n:
            continue
        fr = np.frombuffer(body, np.float32, F * n * 3, RESP_HEAD.size).reshape(F, n, 3)
        contact = np.frombuffer(body, np.float32, n, RESP_HEAD.size + F * n * 12 + n * 4)
        y = fr[-1, :, 1]
        walls.append(ms)
        rows.append((seq, t0, n, ms, int((contact > 0.5).sum())))
        last['seq%d' % seq] = fr[-1].copy()
        if F > 1:
            vy = (fr[1:, :, 1] - fr[:-1, :, 1]) / (W / F)  # 帧间向上速度（一次交换 W 秒、F 帧）
            vmag = np.linalg.norm(fr[1:] - fr[:-1], axis=-1) / (W / F)
            ups.append(vy.max(0))
            if vy.max() > 1.5:
                print('    向上速度 p90 %.2f / p95 %.2f / p99 %.2f / 最大 %.2f m/s；速度大小 p99 %.2f 最大 %.2f；向上超过 1.5 m/s 的粒子 %d' % (
                    *np.percentile(vy.max(0), [90, 95, 99]), vy.max(), np.percentile(vmag.max(0), 99), vmag.max(), int((vy.max(0) > 1.5).sum())))
        if True:
            print('交换 %d（t %.3f）：%d 粒子，往返 %.1f ms，喷口 %d 个，砖块 %s；末帧高度 最低 %.3f / p5 %.3f / 中位 %.3f / 最高 %.3f；贴固体 %d' % (
                seq, t0, n, ms, ne, '有' if flags & 2 else '无', y.min(), np.percentile(y, 5), np.median(y), y.max(), rows[-1][4]))
    if walls:
        u = np.concatenate(ups) if ups else np.zeros(1)
        print('每个粒子每次交换内的最大向上速度：p90 %.2f / p95 %.2f / p99 %.2f / p99.9 %.2f / 最大 %.2f m/s；超过 1.5 m/s 的占 %.2f%%' % (*np.percentile(u, [90, 95, 99, 99.9]), u.max(), 100.0 * (u > 1.5).mean()))
        w = np.array(walls)
        Wms = W * 1e3
        print('汇总：有液体的交换 %d 次；往返耗时 中位 %.1f / p95 %.1f / 最大 %.1f ms（交换长 %.0f ms：中位 %.2f 倍实时）；超过交换长的占 %.0f%%' % (
            len(w), np.median(w), np.percentile(w, 95), w.max(), Wms, Wms / np.median(w), 100.0 * (w > Wms).mean()))
        n_end, c_end = rows[-1][2], rows[-1][4]
        print('结束时 %d 粒子，其中贴在固体上 %d（%.0f%%）' % (n_end, c_end, 100.0 * c_end / max(n_end, 1)))
    if a.dump:
        np.savez_compressed(a.dump, **last)
    return 0


if __name__ == '__main__':
    sys.exit(main())
