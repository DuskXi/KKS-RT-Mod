"""液体线：不带游戏的显卡探针（RTMPM v0.2.x）。启动 rtmpm_sidecar_v2.py（彩排建图），用 sidecar_probe.py 像游戏那样驱动它，
然后结束自己启动的 sidecar，汇总：彩排用时、每次交换耗时、运行中规划次数、显存峰值。

通过 gpu_slot.py 排队运行（低优先级，显存预留 --mb）：
    python tools/standalone/kksr/gpu_slot.py --mb 6144 --priority low --name rtmpm_probe -- \
        python tools/liquid_neural/gpu_probe_run.py --tag a1 [--sidecar-args "..."] [--probe-args "..."]

上限：sidecar 300 秒内不就绪就失败；探针有总超时；显存超过 --vram-cap-mb（本进程启动后的增量）立即结束。
只结束本脚本自己启动的进程。后台进程一律不弹窗口（CREATE_NO_WINDOW）。
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import re
import subprocess
import sys
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
VENV_PY = kks_paths.sibling(r'RTMPM\.venv\Scripts\python.exe')
NO_WINDOW = 0x08000000


def gpu_used_mb():
    try:
        out = subprocess.run(['nvidia-smi', '--query-gpu=memory.used', '--format=csv,noheader,nounits'], capture_output=True,
                             text=True, timeout=10, creationflags=NO_WINDOW).stdout
        return int(out.strip().splitlines()[0])
    except Exception:
        return -1


def end_tree(pid):
    subprocess.run(['taskkill', '/PID', str(pid), '/T', '/F'], capture_output=True, creationflags=NO_WINDOW)


def main():
    ap = argparse.ArgumentParser(description='RTMPM sidecar 的显卡探针')
    ap.add_argument('--tag', default='probe')
    ap.add_argument('--port', type=int, default=47641)
    ap.add_argument('--sidecar-args', default='')
    ap.add_argument('--probe-args', default='--seconds 8 --emit 0,1.2,0,0.3,-1,0,1.2,10,3 --plane 1.001,0.1,0,4.5')
    ap.add_argument('--client', default='sidecar_probe.py', help='驱动 sidecar 的脚本（v2_replay.py：重放录制）')
    ap.add_argument('--probe-timeout', type=float, default=240.0)
    ap.add_argument('--vram-cap-mb', type=int, default=8192)
    a = ap.parse_args()
    out = os.path.join(REPO, 'obj', 'check', 'gpu_probe', time.strftime('%Y%m%d_%H%M%S_') + a.tag)
    os.makedirs(out, exist_ok=True)
    log = os.path.join(out, 'sidecar.log')
    env = dict(os.environ, PYTHONDONTWRITEBYTECODE='1', PYTHONUTF8='1', PYTHONIOENCODING='utf-8', TRITON_DEFAULT_FP_FUSION='1')
    base = gpu_used_mb()
    peak = [base]
    stop = threading.Event()
    over = threading.Event()

    def watch():
        while not stop.wait(1.0):
            u = gpu_used_mb()
            peak[0] = max(peak[0], u)
            if base >= 0 and u - base > a.vram_cap_mb:
                over.set()

    threading.Thread(target=watch, daemon=True).start()
    side = subprocess.Popen([VENV_PY, '-I', os.path.join(HERE, 'rtmpm_sidecar_v2.py'), '--port', str(a.port), '--log', log]
                            + a.sidecar_args.split(), stdout=open(os.path.join(out, 'sidecar.out'), 'w', encoding='utf-8'),
                            stderr=subprocess.STDOUT, env=env, creationflags=NO_WINDOW)
    code = 1
    try:
        t0 = time.time()
        while True:
            text = open(log, encoding='utf-8').read() if os.path.exists(log) else ''
            if 'READY' in text:
                break
            if side.poll() is not None:
                print('失败：sidecar 启动中退出（%s）' % os.path.join(out, 'sidecar.out'))
                return 2
            if time.time() - t0 > 300 or over.is_set():
                print('失败：sidecar %s' % ('显存超过上限' if over.is_set() else '300 秒内未就绪'))
                return 3
            time.sleep(1.0)
        ready_s = time.time() - t0
        after_load = gpu_used_mb()
        print('sidecar 就绪用时 %.0f 秒；显卡总占用 %d -> %d MB（增量 %d MB，含其他程序的变化）' % (ready_s, base, after_load, after_load - base))
        probe = subprocess.Popen([VENV_PY, '-I', os.path.join(HERE, a.client), '--scene', 'none', '--port', str(a.port)]
                                 + a.probe_args.split(), stdout=open(os.path.join(out, 'probe.out'), 'w', encoding='utf-8'),
                                 stderr=subprocess.STDOUT, env=env, creationflags=NO_WINDOW)
        t1 = time.time()
        while probe.poll() is None:
            if time.time() - t1 > a.probe_timeout or over.is_set() or side.poll() is not None:
                why = '显存超过上限' if over.is_set() else ('sidecar 中途退出' if side.poll() is not None else '探针超时')
                print('失败：%s' % why)
                end_tree(probe.pid)
                return 4
            time.sleep(0.5)
        code = probe.returncode
        print('探针退出码 %d，用时 %.0f 秒' % (code, time.time() - t1))
    finally:
        stop.set()
        if side.poll() is None:
            end_tree(side.pid)
        time.sleep(1.0)
    print('显卡总占用峰值 %d MB（起始 %d MB，增量 %d MB）' % (peak[0], base, peak[0] - base))
    print('---- 探针输出（末尾）')
    for ln in open(os.path.join(out, 'probe.out'), encoding='utf-8', errors='replace').read().splitlines()[-22:]:
        print(ln)
    print('---- sidecar 日志（要点）')
    lines = open(log, encoding='utf-8', errors='replace').read().splitlines()
    for ln in lines:
        if re.search(r'package|network:|rehearsal|ready in|WARNING|went|exchanges:|placed|was .* in the environment', ln):
            print(ln[:420])
    ex = [ln for ln in lines if ' exchange ' in ln]
    for ln in ex[:2] + ex[len(ex) // 2:len(ex) // 2 + 2] + ex[-2:]:
        print(ln[:420])
    # 每次交换的窗口日志：耗时分布和运行中规划次数
    win = os.path.splitext(log)[0] + '_windows.txt'
    if os.path.exists(win):
        import statistics

        rows = [ln.split() for ln in open(win, encoding='utf-8').read().splitlines() if ln.strip()]
        live = [r for r in rows if int(r[2]) > 0]
        if live:
            tot = sorted(float(r[5]) for r in live)
            per = sorted(float(r[4]) / max(int(r[3]), 1) for r in live if int(r[3]) > 0)
            print('---- 汇总：有液体的交换 %d 次；每次交换总耗时 中位 %.1f / p95 %.1f / 最大 %.1f ms；每个网络窗 中位 %.2f / p95 %.2f / 最大 %.2f ms；'
                  '运行中规划 %d 次；最多粒子 %d' % (len(live), statistics.median(tot), tot[int(len(tot) * 0.95) - 1], tot[-1],
                                           statistics.median(per), per[int(len(per) * 0.95) - 1], per[-1],
                                           sum(int(r[6]) for r in rows), max(int(r[2]) for r in rows)))
    print('输出目录：%s' % out)
    return code


if __name__ == '__main__':
    sys.exit(main())
