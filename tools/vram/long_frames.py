# Long frames, each put down to the part of the frame that took the time.
#
# Replaces paged_stutters.py (2026-11-13), which was wrong. It called a long frame "paged" when the per-row MEAN of every
# measured part was small, and it never read loop_top, the one column that carries each player-loop stage's per-frame
# MAXIMUM. In a live session of 11-13 the two three-second frames it held up as having nothing in them had
# "PostLateUpdate.FinishFrameRendering ... (max 3109.2)" and "(max 3147.6)" in loop_top: the time was in Unity's frame
# rendering, the stage that waits for the render thread and the GPU. Something measured took it. (The review,
# <notes>/reports/复查_20261113.md section 5.)
#
# So: for each second whose worst frame is long, find the stage whose per-frame maximum comes closest to it, and group by
# that stage. A frame no stage explains is reported as unexplained - not as paging, because nothing here measures paging.
# For paging from disk see page_reads.ps1, which samples it from outside the process.
#
#   python -I tools\vram\long_frames.py "<test copy>\BepInEx\KKS_RTBridge_perf\perf_*.csv"
import collections
import csv
import glob
import io
import os
import re
import sys

LONG_MS = 500.0       # a frame this long is one the player feels
EXPLAINED = 0.5       # a stage whose per-frame max is at least half the frame explains it
SHARED = 0.8          # the stages' maxima together reaching this much of it: shared between them
SETTLED_S = 10.0      # within this long of a scene change a long frame is loading, reported apart

_STAGE = re.compile(r"([A-Za-z]+\.[A-Za-z]+)\s+[\d.]+\s+\(max\s+([\d.]+)\)")


def number(row, column):
    try:
        return float(row.get(column) or 0)
    except (ValueError, TypeError):
        return 0.0


def stage_maxima(row):
    """The per-frame maxima loop_top carries: [(stage, ms)], largest first."""
    return sorted(((m.group(1), float(m.group(2))) for m in _STAGE.finditer(row.get("loop_top") or "")),
                  key=lambda x: -x[1])


def with_scene_age(rows):
    """Each row with how long its scene has been the scene."""
    since, scene, out = None, None, []
    for r in rows:
        now = number(r, "seconds")
        if (r.get("scene") or "") != scene:
            scene, since = r.get("scene") or "", now
        out.append((r, now - since))
    return out


def classify(rows):
    """Long frames by cause: {stage or 'loading' or 'unexplained': [(row, worst_ms, stage_ms)]}."""
    out = collections.OrderedDict()
    for r, age in with_scene_age(rows):
        worst = number(r, "frame_worst_ms")
        if worst < LONG_MS:
            continue
        stages = stage_maxima(r)
        top = stages[0] if stages else ("", 0.0)
        if age < SETTLED_S:
            key = "loading (scene changed under %.0f s ago)" % SETTLED_S
        elif top[1] >= worst * EXPLAINED:
            key = top[0]
        elif sum(ms for _, ms in stages) >= worst * SHARED:
            # Several stages together. Their maxima may come from different frames of the same second, so the sum
            # bounds the frame rather than proving it; when it lands near the frame they most likely shared it.
            key = "several stages (largest: %s)" % (top[0] or "?")
        else:
            # Nothing in the player loop reaches it. The bridge's render-thread work (rt_cpu_event_max_ms) is not in
            # loop_top, nor is anything outside the process: this says where to look next, not what it was.
            key = "not in the player loop"
        out.setdefault(key, []).append((r, worst, top[1]))
    return out


def report(path, rows=None, prefix=""):
    if rows is None:
        with io.open(path, "r", encoding="utf-8-sig", newline="") as f:
            rows = list(csv.DictReader(f))
    groups = classify(rows)
    total = sum(len(v) for v in groups.values())
    has_loop = any(r.get("loop_top") for r in rows)
    print("%s%s: %d seconds with a frame over %.0f ms%s" % (prefix, os.path.basename(path), total, LONG_MS,
          "" if has_loop else " (this record has no loop_top column: causes cannot be told apart)"))
    for key, items in sorted(groups.items(), key=lambda kv: -len(kv[1])):
        worst = max(items, key=lambda x: x[1])
        print("%s  %3d  %-60s worst %6.0f ms at %s %s" % (prefix, len(items), key[:60], worst[1], worst[0].get("time"),
                                                         (worst[0].get("scene") or "")[:24]))
    private = [number(r, "process_private_mb") for r in rows]
    working = [number(r, "process_working_set_mb") for r in rows]
    if any(private):
        i = max(range(len(rows)), key=lambda k: private[k])
        # stated as numbers only: private bytes above the working set is memory committed and not resident in this
        # process's working set at that instant - it may be in the standby list, in the page file, or on its way in, and
        # one row says nothing about which. The 11-13 run's peak was the moment the last map loaded and fell 6 GB in 20 s.
        print("%s  private bytes peak %.0f MB at %s, working set then %.0f MB; memory load peak %.0f %%"
              % (prefix, private[i], rows[i].get("time"), working[i], max(number(r, "ram_load_pct") for r in rows)))
    return groups


def main():
    pattern = sys.argv[1] if len(sys.argv) > 1 else None
    if not pattern:
        sys.exit("give a perf_*.csv pattern")
    paths = sorted(glob.glob(pattern))
    if not paths:
        sys.exit("no perf CSV matched " + pattern)
    for p in paths:
        report(p)


if __name__ == "__main__":
    main()
