# Makes a second test copy of the game for a second line of work (another branch's plugin build), next to
# <test copy> on the same volume:
#   python -I make_test_copy.py "<test copy>" "<user game>"
# What the game or our scripts write into is copied for real: BepInEx (plugins, config, cache), KoikatsuSunshine_Data,
# UserData's save, config, MaterialEditor and setup.xml, the small files in the game's root. Everything else (mods,
# abdata, cards: ~218 GB) is hard-linked: the same file twice, no extra space. Never write into a hard-linked file of the
# copy (it is the original's file too): only into the folders copied for real. Both copies share the game's Unity
# settings in the registry and run as one instance: run_jobs.ps1 takes turns with a lock file (G:\.rtbot_run.lock).
import os
import shutil
import sys
import time

src, dst = os.path.abspath(sys.argv[1]), os.path.abspath(sys.argv[2])
sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths
kks_paths.assert_game_root(src); kks_paths.assert_game_root(dst)
if os.path.splitdrive(src)[0].upper() != os.path.splitdrive(dst)[0].upper():
    sys.exit('both copies on one volume (hard links do not cross volumes)')
if os.path.exists(dst):
    sys.exit(dst + ' exists already')

REAL_DIRS = ['BepInEx', 'KoikatsuSunshine_Data', os.path.join('UserData', 'save'), os.path.join('UserData', 'config'),
             os.path.join('UserData', 'MaterialEditor')]
REAL_FILES = [os.path.join('UserData', 'setup.xml')]
ROOT_COPY_LIMIT = 30 * 1024 * 1024  # root files below this are copied (settings, scripts); larger ones linked


def real(rel):
    if rel in REAL_FILES:
        return True
    if os.path.dirname(rel) == '':
        return True  # decided by size below
    return any(rel == d or rel.startswith(d + os.sep) for d in REAL_DIRS)


start = time.time()
linked = copied = 0
linked_bytes = copied_bytes = 0
for root, dirs, files in os.walk(src):
    rel_root = os.path.relpath(root, src)
    out_root = dst if rel_root == '.' else os.path.join(dst, rel_root)
    os.makedirs(out_root, exist_ok=True)
    for name in files:
        rel = name if rel_root == '.' else os.path.join(rel_root, name)
        a, b = os.path.join(root, name), os.path.join(out_root, name)
        size = os.path.getsize(a)
        if real(rel) and not (os.path.dirname(rel) == '' and size >= ROOT_COPY_LIMIT):
            shutil.copy2(a, b)
            copied += 1
            copied_bytes += size
        else:
            os.link(a, b)
            linked += 1
            linked_bytes += size
print('copied %d files (%.1f GB), linked %d files (%.1f GB) in %.0f s' % (copied, copied_bytes / 2**30, linked, linked_bytes / 2**30, time.time() - start))
