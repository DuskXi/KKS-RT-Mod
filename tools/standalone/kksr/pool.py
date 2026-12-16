"""The warm pool (WP8 8c, depth 1; docs/standalone/加载与并行.md 4.2): an instance started ahead to the title and left waiting,
the mod not yet loaded. A job later takes it (InstanceSession(..., pool='use'), reference.py --pool use): the newest mod build
is copied into its BepInEx\\late and the host attaches the mod and the bot - the engine's start and the title are already done.

    python tools/standalone/kksr/pool.py t2            # start t2 into the pool (needs instance.py build t2 --late)

The waiting instance (2026-11-17): its window under the others, never taking the focus; it holds
the render lock as a light run does, so every line and the user see it (run_jobs.ps1 names the holder: -kksr-pool in its
command line); it quits by itself after 10 min without a job, or at once when a heavy run is queued. It takes about 3.4 GB
of memory and 1.6 GB of video memory. One waiting process per instance (pool.json in the instance folder).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from launch import InstanceSession  # noqa: E402


def main():
    name = sys.argv[1] if len(sys.argv) > 1 else 't2'
    instance = name if os.path.isabs(name) else os.path.join(kks_paths.state(r'kksr_instances'), name)
    InstanceSession(instance, pool='start').start()


if __name__ == '__main__':
    main()
