"""The machine's load while something is measured (2026-11-12: the main game's frame times drifted 15-20 % over an afternoon
with no code to blame; the cause could not be named without this). A thread samples every half second: the whole CPU, the
GPU's power draw (nvidia-smi), and how much CPU each other process took; summary() says it in one line.

    with LoadMonitor('m1_beach10') as load:
        ...measure...
    print(load.summary())

Before a timing measurement, wait for the card to go quiet instead of reading a process list:

    if not gpu_quiet(watts=120):
        print('another line is still on the card')

Why the GPU figure is power and not utilisation (2026-11-13): "utilisation" is the share of the sampling window
in which ANY kernel was resident, so a kernel that computes almost nothing reads 99 % exactly like one that saturates the
card. It cannot tell a working card from an idle one, and on 2026-11-13 it misled three lines in one evening - a 70 %
slowdown was blamed on another process, a clean run was called dirty, and this line read "the GPU is free" off a process
list while the card sat at 285 W. Power draw is a physical quantity. Typical figures for a 4090 (not measured here): idle
near 20-30 W, a desktop with compositing and video 50-100 W, real compute 200-450 W of its 480 W limit. Measured on this
machine: 55 W with a desktop open, 87 W at 40 % "utilisation", 285 W at 99 %. Utilisation is still sampled into
`gpu` for anyone who wants it, but it is kept out of the summary line, because a number that cannot answer the question
should not appear in a report that is used to answer it.
"""
import shutil
import subprocess
import threading
import time

try:
    import psutil
except ImportError:  # the summary then says so
    psutil = None

GAME = {'koikatsusunshine.exe', 'charastudio.exe'}


def _nvidia_smi(query, timeout=2):
    """one nvidia-smi reading as a list of floats (None where it cannot be read)"""
    try:
        r = subprocess.run(['nvidia-smi', '--query-gpu=' + query, '--format=csv,noheader,nounits'],
                           capture_output=True, text=True, timeout=timeout, creationflags=0x08000000)
        out = []
        for field in r.stdout.strip().splitlines()[0].split(','):
            try:
                out.append(float(field.strip()))
            except ValueError:
                out.append(None)
        return out
    except Exception:
        return []


def gpu_power():
    """(watts, utilisation %) now, or (None, None). Power says whether the card is working; see the module's doc."""
    v = _nvidia_smi('power.draw,utilization.gpu')
    return (v[0], v[1]) if len(v) >= 2 else (None, None)


def gpu_power_limit():
    v = _nvidia_smi('power.limit')
    return v[0] if v else None


def gpu_quiet(watts=120.0, seconds=300.0, settle=3, interval=1.0):
    """Waits until the card draws less than `watts` for `settle` readings running: True once it does, False if `seconds`
    run out first. A gate before a timing measurement - a process list cannot tell you this, and utilisation cannot either.
    True at once only when nvidia-smi is not installed (nothing to wait for). A reading that fails - nvidia-smi timing out
    under load - counts as not quiet: the gate fails closed (2026-11-13, the review: it used to pass exactly when the card
    was busiest)."""
    if shutil.which('nvidia-smi') is None:
        return True
    deadline = time.time() + seconds
    quiet = 0
    while time.time() < deadline:
        w = gpu_power()[0]
        quiet = quiet + 1 if (w is not None and w < watts) else 0
        if quiet >= settle:
            return True
        time.sleep(interval)
    return False


class LoadMonitor:
    def __init__(self, label='', interval=0.5):
        self.label = label
        self.interval = interval
        self.cpu = []
        self.gpu = []     # utilisation: sampled, not reported (see the module's doc)
        self.watts = []
        self.limit = None
        self._before = {}
        self._after = {}
        self._names = {}
        self._stop = threading.Event()
        self._thread = None
        self._started = 0.0
        self._seconds = 0.0

    def _times(self):
        out = {}
        if psutil is None:
            return out
        for p in psutil.process_iter(['pid', 'name']):
            try:
                t = p.cpu_times()
                out[p.info['pid']] = t.user + t.system
                self._names[p.info['pid']] = p.info['name'] or '?'
            except (psutil.NoSuchProcess, psutil.AccessDenied):
                pass
        return out

    def _run(self):
        last_gpu = 0.0
        while not self._stop.is_set():
            if psutil is not None:
                self.cpu.append(psutil.cpu_percent(interval=None))
            now = time.time()
            if now - last_gpu >= 1.0:
                last_gpu = now
                w, u = gpu_power()
                if w is not None:
                    self.watts.append(w)
                if u is not None:
                    self.gpu.append(u)
            self._stop.wait(self.interval)

    def __enter__(self):
        if psutil is not None:
            psutil.cpu_percent(interval=None)
        self.limit = gpu_power_limit()
        self._before = self._times()
        self._started = time.time()
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()
        return self

    def __exit__(self, *exc):
        self._stop.set()
        if self._thread:
            self._thread.join(timeout=3)
        self._seconds = max(time.time() - self._started, 1e-3)
        self._after = self._times()
        return False

    def top(self, n=5):
        """the other processes that took the most CPU over the window: (name, share of one core)"""
        used = []
        for pid, t in self._after.items():
            name = self._names.get(pid, '?')
            if name.lower() in GAME or name in ('System Idle Process', 'Idle'):
                continue
            d = t - self._before.get(pid, t)
            if d > 0:
                used.append((name, d / self._seconds))
        merged = {}
        for name, share in used:
            merged[name] = merged.get(name, 0.0) + share
        return sorted(merged.items(), key=lambda x: -x[1])[:n]

    def power(self):
        """(min, median, max) watts over the window, or None: what the card really did."""
        if not self.watts:
            return None
        s = sorted(self.watts)
        return (s[0], s[len(s) // 2], s[-1])

    def summary(self):
        if psutil is None:
            return 'load [%s]: psutil missing' % self.label

        def stats(xs):
            return ('mean %.0f %%, max %.0f %%' % (sum(xs) / len(xs), max(xs))) if xs else 'unknown'
        p = self.power()
        gpu = ('power %.0f W median (%.0f - %.0f%s)' % (p[1], p[0], p[2], ', limit %.0f W' % self.limit if self.limit else '')
               if p else 'power unknown (no nvidia-smi)')
        top = self.top()
        others = ', '.join('%s %.1f cores' % (n, s) for n, s in top)
        busy = sum(s for _, s in self.top(20))
        verdict = (' -- NOT A CLEAN MEASUREMENT: other processes took %.1f cores' % busy) if busy > self.BUSY_CORES else ''
        return 'load [%s] over %.0f s: CPU %s (%d logical); GPU %s; most CPU besides the game: %s%s' % (
            self.label, self._seconds, stats(self.cpu), psutil.cpu_count(), gpu, others or 'none', verdict)

    # more than this many cores busy with other processes (another line's shader build: 13 cores) and frame times mean little
    BUSY_CORES = 3.0

    def clean(self):
        """CPU only: no one can attribute GPU power to a process, so the card is judged by the gate (gpu_quiet) before a
        measurement and by the power in the summary after it, not by a verdict here."""
        return psutil is not None and sum(s for _, s in self.top(20)) <= self.BUSY_CORES
