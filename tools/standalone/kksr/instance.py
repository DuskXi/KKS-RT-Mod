"""Standalone renderer instances (docs/standalone/系统设计.md section 2): a private folder that runs the game's own engine and
code with the game's data, never writing into the test copy it was made from.

    python instance.py build <name> [--source "<test copy>"] [--mod C:\\...\\kks_bridge] [--plugins all] [--root <state root>\\kksr_instances]
    python instance.py snapshot <out.json> [--source ...]      the test copy's files (path, size, time) before a run
    python instance.py audit <before.json> [--source ...]      ... and after: every change (must be none)

What is copied (written by the game, the plugins or us): the executables and UnityPlayer, MonoBleedingEdge, *_Data (the mod
rewrites boot.config), BepInEx (core, patchers, plugins, config, cache, Translation), the small files of the root, the small
plugin folders of UserData, UserData\\config and setup.xml. What is linked read-only (directory junctions): abdata, mods,
DefaultData and the big UserData folders (chara, Studio, save, bg, coordinate, ...). Private and empty: UserData\\kks_rt, cap,
kksr_probe. The mod and the bot come from --mod's bin (as run_jobs.ps1 -Install takes them), the probe from this checkout's bin.

Copies go through robocopy (Copy-Item onto G: has stalled before), /MIR for what mirrors the source, so building again brings
an instance up to date. instance.json records the source's files (size, time) and the mod's DLLs (SHA-256).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import shutil
import hashlib
import json
import os
import stat
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))  # this checkout

DEFAULT_ROOT = kks_paths.state(r'kksr_instances')  # beside the test copies, on the same volume (fast copies), but not inside them
DEFAULT_SOURCE = kks_paths.game()

ROOT_FILES = ['KoikatsuSunshine.exe', 'CharaStudio.exe', 'UnityPlayer.dll', 'winhttp.dll', 'doorstop_config.ini', 'version',
              'NotoSansSC-VariableFont_wght.ttf']
COPY_DIRS = ['MonoBleedingEdge', 'KoikatsuSunshine_Data', 'CharaStudio_Data']
BEPINEX_MIRROR = ['core', 'patchers', 'plugins', 'Translation', 'config']
BEPINEX_COPY = ['cache']
LINK_DIRS = ['abdata', 'mods', 'DefaultData']
USERDATA_LINK = ['chara', 'bg', 'coordinate', 'frame', 'pattern', 'pattern_thumb', 'cardframe']
USERDATA_PRIVATE = ['kks_rt', 'cap', 'kksr_probe']
# the plugins replaced from builds: the mod and the bot (--mod), the probe (this checkout)
REPLACED_PLUGINS = ['KKS_RTBridge', 'KKS_RTBot', 'KKSR_Probe', 'KKSR_Host']
OWN_PLUGINS = ('KKSR_Probe', 'KKSR_Host')  # this checkout's: every file of theirs compared, not only the DLLs


DRIVE_S = 30  # a drive's root not listed in this long: it does not answer
COPY_S = 900  # one robocopy at most (the largest mirror takes seconds; a first build's data a few minutes)


def drive_answers(root, seconds=DRIVE_S):
    """the drive lists its root within the time: asked in a thread of its own - a call stuck in a dead drive never comes back and
    cannot be ended, so it is left behind"""
    import threading
    done = threading.Event()

    def look():
        try:
            os.listdir(root)
        except OSError:
            pass  # an answer too (an empty or refused root): the copy that follows says what is wrong
        done.set()

    threading.Thread(target=look, name='kksr-drive', daemon=True).start()
    return done.wait(seconds)


def robocopy(src, dst, files=None, mirror=False, exclude_dirs=(), tolerant=False):
    args = ['robocopy', src, dst] + list(files or []) + ['/R:3', '/W:2', '/NFL', '/NDL', '/NJH', '/NJS', '/NP']
    if mirror:
        args.append('/MIR')
    elif files is None:
        args.append('/E')
    if exclude_dirs:
        args += ['/XD'] + list(exclude_dirs)
    run = subprocess.Popen(args)
    try:
        code = run.wait(timeout=COPY_S)
    except subprocess.TimeoutExpired:
        run.kill()  # not waited for: a process stuck in a dead drive does not end
        raise RuntimeError('robocopy %s -> %s not done in %d s (a drive not answering?): stopped, not tried again' % (src, dst, COPY_S))
    if code >= 8 and tolerant:
        print('WARNING robocopy %s -> %s: some files not copied (%d; in use?)' % (src, dst, code))
    elif code >= 8:
        raise RuntimeError('robocopy %s -> %s failed (%d)' % (src, dst, code))


def is_link(path):
    """The path itself a junction or symbolic link (a reparse point), whatever its parents are."""
    try:
        return bool(os.lstat(path).st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT)
    except OSError:
        return False


def junction(link, target):
    if os.path.lexists(link):
        if os.path.isdir(link) and os.path.realpath(link).lower() == os.path.realpath(target).lower():
            return
        raise RuntimeError('%s exists and is not a junction to %s: not touching it' % (link, target))
    subprocess.check_call(['cmd', '/c', 'mklink', '/J', link, target], stdout=subprocess.DEVNULL)


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for block in iter(lambda: f.read(1 << 20), b''):
            h.update(block)
    return h.hexdigest()


def games_running(folder):
    """KoikatsuSunshine / CharaStudio processes started from this folder"""
    out = subprocess.run(['powershell', '-NoProfile', '-Command',
                          "Get-CimInstance Win32_Process -Filter \"Name='KoikatsuSunshine.exe' or Name='CharaStudio.exe' or Name='KKSR.exe' or Name='KKSRStudio.exe'\" | "
                          "ForEach-Object { $_.ProcessId.ToString() + '|' + $_.ExecutablePath }"], capture_output=True, text=True)
    found = []
    for line in out.stdout.splitlines():
        pid, _, path = line.partition('|')
        if path and os.path.dirname(os.path.abspath(path)).lower() == os.path.abspath(folder).lower():
            found.append(int(pid))
    return found


def _any_game_running():
    out = subprocess.run(['powershell', '-NoProfile', '-Command',
                          "@(Get-Process KoikatsuSunshine,CharaStudio,KKSR,KKSRStudio -ErrorAction SilentlyContinue).Count"], capture_output=True, text=True)
    try:
        return int(out.stdout.strip() or 0) > 0
    except ValueError:
        return True


def ensure_built():
    """2026-11-18 (another line's instance did not start, bin\\KKSR_Probe missing - it is not in build.ps1):
    this checkout's probe and host compiled when missing or older than their sources (standalone\\build_host.ps1, C#: it
    waits only for the user's game and a heavy run); the texture cache's Rust DLL built when missing and no game runs at all
    (a native build waits for none; without it the host runs with the texture cache off)"""
    standalone = os.path.join(ROOT, 'standalone')
    stale = []
    for part, dll in (('probe', os.path.join(ROOT, 'bin', 'KKSR_Probe', 'KKSR.Probe.dll')), ('host', os.path.join(ROOT, 'bin', 'KKSR_Host', 'KKSR.Host.dll'))):
        src = os.path.join(standalone, part)
        if not os.path.isdir(src):
            continue
        newest = max((os.path.getmtime(os.path.join(d, f)) for d, _, fs in os.walk(src) for f in fs if f.endswith(('.cs', '.txt'))), default=0)
        if not os.path.exists(dll) or os.path.getmtime(dll) < newest:
            stale.append(part)
    texcache = os.path.join(ROOT, 'obj', 'texcache', 'release', 'kksr_texcache.dll')
    if not os.path.exists(texcache) and os.path.isdir(os.path.join(standalone, 'texcache')) and shutil.which('cargo'):
        if _any_game_running():
            print('kksr: the texture cache DLL is not built and a game runs (no native build beside a game): the host runs with the cache off', flush=True)
        else:
            print('kksr: building the texture cache DLL (cargo, standalone\\texcache) ...', flush=True)
            if subprocess.call(['cargo', 'build', '--release', '--target-dir', os.path.join(ROOT, 'obj', 'texcache')], cwd=os.path.join(standalone, 'texcache')) == 0:
                stale.append('texcache')
    if stale:
        print('kksr: compiling the probe and the host (%s: missing or older than the sources) ...' % ', '.join(stale), flush=True)
        code = subprocess.call(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', os.path.join(standalone, 'build_host.ps1')])
        if code != 0:
            raise RuntimeError('standalone\\build_host.ps1 failed (%d)' % code)


def held_aside(source):
    """2026-12-13: the plugin folders a vanilla run of run_jobs.ps1 has moved out of the test copy (BepInEx\\_vanilla_hold) - the
    Graphics Port among them. Two instances built at 02:39 that night mirrored the copy without it and ran without its camera
    effects: 1100+ L1 keys and pictures 8 - 11 apart, read at first as the changes under test"""
    hold = os.path.join(source, 'BepInEx', '_vanilla_hold')
    try:
        return sorted(n for n in os.listdir(hold) if os.path.isdir(os.path.join(hold, n)))
    except OSError:
        return []


def wait_plugins_back(source, minutes=15):
    t0, told = time.time(), False
    while held_aside(source):
        if time.time() - t0 > minutes * 60:
            raise RuntimeError('%s held aside in %s for %d min (a vanilla run): an instance built now would lack them' % (
                ', '.join(held_aside(source)), source, minutes))
        if not told:
            print('kksr: %s held aside by a vanilla run in %s: waiting for them to come back before the instance is built' % (
                ', '.join(held_aside(source)), source), flush=True)
            told = True
        time.sleep(5)


def build(name, source=DEFAULT_SOURCE, mod=None, plugins='all', root=DEFAULT_ROOT, late=False):
    start = time.time()
    ensure_built()
    wait_plugins_back(source)
    dst = os.path.join(root, name)
    if games_running(dst):
        raise RuntimeError('a game runs from %s: not rebuilding it now' % dst)
    os.makedirs(dst, exist_ok=True)
    if plugins != 'all':
        raise NotImplementedError('plugin sets other than all come with WP8 (docs/standalone/开发任务书.md)')
    # the root's files and the engine
    robocopy(source, dst, [f for f in ROOT_FILES if os.path.exists(os.path.join(source, f))])
    for d in COPY_DIRS:
        if os.path.isdir(os.path.join(source, d)):
            robocopy(os.path.join(source, d), os.path.join(dst, d), mirror=True)
    # BepInEx: the source's own (its config is the test copy's: the style and every setting as the game has them)
    bep_src, bep_dst = os.path.join(source, 'BepInEx'), os.path.join(dst, 'BepInEx')
    for d in BEPINEX_MIRROR:
        if os.path.isdir(os.path.join(bep_src, d)):
            excl = [os.path.join(bep_dst, 'plugins', p) for p in REPLACED_PLUGINS] if d == 'plugins' else []
            robocopy(os.path.join(bep_src, d), os.path.join(bep_dst, d), mirror=True, exclude_dirs=excl)
    for d in BEPINEX_COPY:
        if os.path.isdir(os.path.join(bep_src, d)):
            robocopy(os.path.join(bep_src, d), os.path.join(bep_dst, d), tolerant=True)  # a cache: a file in use is fine
    # the mod and the bot as run_jobs.ps1 -Install leaves them in a test copy: the copy's own folder (the vendor DLLs - FSR,
    # Streamline, DLSS - the web panel, whatever build.ps1 -Install put there) with the build's top-level files over it; the
    # probe and the host from this checkout's bin, as they are
    mod = mod or ROOT
    parts = [(os.path.join(mod, 'bin', 'KKS_RTBridge'), 'KKS_RTBridge', True), (os.path.join(mod, 'bin', 'KKS_RTBot'), 'KKS_RTBot', True),
             (os.path.join(ROOT, 'bin', 'KKSR_Probe'), 'KKSR_Probe', False), (os.path.join(ROOT, 'bin', 'KKSR_Host'), 'KKSR_Host', False)]
    # 2026-11-18 (the reload leak's Graphics Port fix, tested before it is installed anywhere): KKSR_GP_BIN=<its bin folder>
    # lays that build's KKS_GraphicsPort.dll over the test copy's in this instance only
    if gp_bin():
        parts.append((gp_bin(), 'KKS_GraphicsPort', True))
    hashes = {}
    for src, plug, overlay in parts:
        if not os.path.isdir(src):
            raise RuntimeError('not built: %s' % src)
        late_plug = late and plug in ('KKS_RTBridge', 'KKS_RTBot')
        out = os.path.join(bep_dst, 'late' if late_plug else 'plugins', plug)
        other = os.path.join(bep_dst, 'plugins' if late_plug else 'late', plug)
        if os.path.isdir(other):
            shutil.rmtree(other)  # the instance's own copy from the other placement (never a test copy's folder)
        if overlay:
            base = os.path.join(bep_src, 'plugins', plug)
            if os.path.isdir(base):
                robocopy(base, out, mirror=True)
            files = [f for f in os.listdir(src) if os.path.isfile(os.path.join(src, f))]
            if plug == 'KKS_GraphicsPort':
                files = ['KKS_GraphicsPort.dll']  # its bin also holds a studio check build: not a plugin
            robocopy(src, out, files)
        else:
            robocopy(src, out, mirror=True)
        for f in sorted(os.listdir(out)):
            if f.lower().endswith(('.dll', '.unity3d')) or plug in OWN_PLUGINS:  # 2026-11-18: the probe's / host's lists too
                hashes[plug + '/' + f] = sha256(os.path.join(out, f))
    # the default rule pack as run_jobs.ps1 -Install refreshes it (its copy in config overrides the DLL's built-in rules)
    rules = os.path.join(mod, 'rules', 'kksrt-default')
    for pack in (os.path.join(bep_dst, 'config', 'kks.rtbridge.materials', 'kksrt-default'),
                 os.path.join(bep_dst, 'config', 'kks.rtbridge.materials', '_examples', 'kksrt-default')):
        if os.path.isdir(rules) and os.path.isdir(pack):
            robocopy(rules, pack)
    # 2026-12-13 (WP9 stage 2): our own program and the engine's data folder under its name (standalone/app/kksr_app.cpp); the
    # patcher that names the game to the plugins. The game's exes stay: KKSR_APP=1 chooses ours (launch.py)
    app = os.path.join(mod, 'bin', 'KKSR_App')
    if os.path.exists(os.path.join(app, 'KKSR.exe')):
        robocopy(app, dst, ['KKSR.exe', 'KKSRStudio.exe'])
        robocopy(app, os.path.join(bep_dst, 'patchers'), ['KKSR.AppPatcher.dll'])
        for own, game in (('KKSR_Data', 'KoikatsuSunshine_Data'), ('KKSRStudio_Data', 'CharaStudio_Data')):
            if os.path.isdir(os.path.join(dst, game)):
                junction(os.path.join(dst, own), os.path.join(dst, game))
        for f in ('KKSR.exe', 'KKSR.AppPatcher.dll'):
            hashes['KKSR_App/' + f] = sha256(os.path.join(app, f))
    # read-only data
    for d in LINK_DIRS:
        if os.path.isdir(os.path.join(source, d)):
            junction(os.path.join(dst, d), os.path.join(source, d))
    ud_src, ud_dst = os.path.join(source, 'UserData'), os.path.join(dst, 'UserData')
    os.makedirs(ud_dst, exist_ok=True)
    for name_ in sorted(os.listdir(ud_src)):
        s, d = os.path.join(ud_src, name_), os.path.join(ud_dst, name_)
        # 2026-12-13: asked of the folder itself, not of its resolved path: since G: was rebuilt, <state root>\kksr_instances is itself a
        # junction (to <state root>\KKS\Instances), so every real folder here resolved elsewhere and was taken for an old link
        if os.path.isdir(d) and name_ not in USERDATA_LINK and is_link(d):
            # a junction left by an older layout: copying into it would write into the test copy. Only the link goes
            os.rmdir(d)
        if os.path.isfile(s):
            robocopy(ud_src, ud_dst, [name_])
        elif name_ in USERDATA_LINK:
            junction(d, s)
        elif name_ in USERDATA_PRIVATE:
            os.makedirs(d, exist_ok=True)
        elif name_ in ('save', 'Studio'):
            # the game writes its small files here (checkitem, read.dat, global.dat): a private copy of those; the big save
            # folders under it linked read-only (2026-11-17: the audit saw checkitem / read.dat change during an instance run)
            os.makedirs(d, exist_ok=True)
            robocopy(s, d, [f for f in os.listdir(s) if os.path.isfile(os.path.join(s, f))])
            for sub in sorted(os.listdir(s)):
                if os.path.isdir(os.path.join(s, sub)):
                    junction(os.path.join(d, sub), os.path.join(s, sub))
        else:
            robocopy(s, d, mirror=name_ == 'config')
    for p in USERDATA_PRIVATE:
        os.makedirs(os.path.join(ud_dst, p), exist_ok=True)
    # and once more after: a vanilla run may have begun while this one copied
    if held_aside(source) or os.path.isdir(os.path.join(source, 'BepInEx', 'plugins', 'KKS_GraphicsPort')) != \
            os.path.isdir(os.path.join(bep_dst, 'plugins', 'KKS_GraphicsPort')):
        os.remove(os.path.join(dst, 'instance.json')) if os.path.exists(os.path.join(dst, 'instance.json')) else None
        raise RuntimeError('the test copy changed while %s was built (a vanilla run moved plugins aside): built again next time' % dst)
    no_splash(dst)
    no_ui_translation(dst)
    cfg_overrides(dst)
    manifest = dict(name=name, source=source, mod=mod, plugins=plugins, late=late, cfg=os.environ.get('KKSR_CFG', ''), built=time.strftime('%Y-%m-%dT%H:%M:%S'),
                    seconds=round(time.time() - start, 1), dlls=hashes, plugins_fp=plugins_fingerprint(source),
                    source_files={f: [os.path.getsize(os.path.join(source, f)), int(os.path.getmtime(os.path.join(source, f)))]
                                  for f in ROOT_FILES if os.path.exists(os.path.join(source, f))})
    with open(os.path.join(dst, 'instance.json'), 'w', encoding='utf-8') as f:
        json.dump(manifest, f, indent=1, ensure_ascii=False)
    print('instance %s built in %.0f s from %s (mod %s)' % (dst, time.time() - start, source, mod))
    return dst


# ---------------------------------------------------------------- audit: nothing written into the test copy

# what an instance reaches of its test copy: the folders linked into it (everything else it has its own copy of). Other runs of
# that test copy write elsewhere (its BepInEx, output_log, saves put back): those are not this instance's doing
AUDIT_DIRS = LINK_DIRS + [os.path.join('UserData', d) for d in USERDATA_LINK] + [os.path.join('UserData', 'save', 'game'),
                                                                                 os.path.join('UserData', 'Studio', 'scene')]


def plugins_fingerprint(source):
    """2026-12-12: the test copy's plugins as an instance mirrors them (all but the ones replaced from builds): the path, size
    and time of each DLL / bundle, hashed. A plugin updated in the test copy (the Graphics Port, da9ca36) changes it, and the
    instance is built again (needs_build) - before, only the mod / bot / probe / host were compared, so an instance kept an
    old Graphics Port until something else rebuilt it"""
    base = os.path.join(source, 'BepInEx', 'plugins')
    h = hashlib.sha256()
    for dirpath, dirs, files in os.walk(base):
        rel = os.path.relpath(dirpath, base)
        if rel.split(os.sep)[0] in REPLACED_PLUGINS:
            dirs[:] = []
            continue
        dirs.sort()
        for f in sorted(files):
            if f.lower().endswith(('.dll', '.unity3d')):
                st = os.stat(os.path.join(dirpath, f))
                h.update(('%s|%d|%d\n' % (os.path.join(rel, f).lower(), st.st_size, int(st.st_mtime))).encode('utf-8'))
    return h.hexdigest()


def gp_bin():
    """2026-11-18: a Graphics Port build folder to lay over the test copy's (KKSR_GP_BIN), or None"""
    p = os.environ.get('KKSR_GP_BIN')
    return p if p and os.path.isfile(os.path.join(p, 'KKS_GraphicsPort.dll')) else None


def needs_build(dst, mod, late=False):
    """an instance to (re)build: missing, built from another checkout, or its mod / bot DLLs not those of the checkout's bin"""
    ensure_built()  # 2026-11-18: a probe / host compiled just now differs from the instance's: rebuilt below
    try:
        with open(os.path.join(dst, 'instance.json'), encoding='utf-8') as f:
            manifest = json.load(f)
    except (OSError, ValueError):
        return True
    if os.path.normcase(os.path.abspath(manifest.get('mod') or '')) != os.path.normcase(os.path.abspath(mod)):
        return True
    if bool(manifest.get('late')) != bool(late):
        return True  # the warm pool needs the mod loaded at the title (late); the plain switch loads it with the process
    have = manifest.get('dlls') or {}
    # 2026-11-17: the probe and the host (this tool's own bin) too - a line instance kept the host from before the texture
    # cache and ran without it, silently
    if manifest.get('cfg', '') != os.environ.get('KKSR_CFG', ''):
        return True  # 2026-11-18: the instance's config overrides changed (KKSR_CFG)
    if bool(gp_bin()) != any(k.startswith('KKS_GraphicsPort/') for k in have):
        return True  # 2026-11-18: the Graphics Port overlay switched on or off
    if held_aside(manifest.get('source') or DEFAULT_SOURCE):
        return False  # a vanilla run has plugins aside: the instance as it is (it was built whole), not rebuilt from a copy missing them
    if manifest.get('plugins_fp') != plugins_fingerprint(manifest.get('source') or DEFAULT_SOURCE):
        return True  # 2026-12-12: a plugin of the test copy changed (an older manifest has none: built again once)
    for plug, root in (('KKS_RTBridge', mod), ('KKS_RTBot', mod), ('KKSR_Probe', ROOT), ('KKSR_Host', ROOT), ('KKS_GraphicsPort', None)):
        src = os.path.join(root, 'bin', plug) if root else gp_bin()
        if not src:
            continue
        if not os.path.isdir(src):
            continue
        for f in (os.listdir(src) if root else ['KKS_GraphicsPort.dll']):
            # 2026-11-18: for the probe and the host every file (a changed timers.txt with a byte-identical deterministic DLL
            # left an instance on the old timer list)
            if (f.lower().endswith(('.dll', '.unity3d')) or plug in OWN_PLUGINS) and have.get(plug + '/' + f) != sha256(os.path.join(src, f)):
                return True
    return False


def same_settings(dst, source=DEFAULT_SOURCE):
    """2026-12-12: an instance used again starts with the test copy's bridge settings as they are now. A build mirrors the whole
    config folder, but a rebuild is asked for by the DLLs only: an instance kept the settings of its last build, or those a
    session that ended badly (or ran across a change of the test copy's) had written back. Returns whether it copied."""
    name = 'kks.rtbridge.cfg'
    s, d = (os.path.join(r, 'BepInEx', 'config', name) for r in (source, dst))
    if not os.path.isfile(s):
        return False
    with open(s, 'rb') as f:
        want = f.read()
    have = None
    if os.path.isfile(d):
        with open(d, 'rb') as f:
            have = f.read()
    if have == want:
        return False
    os.makedirs(os.path.dirname(d), exist_ok=True)
    with open(d, 'wb') as f:
        f.write(want)
    cfg_overrides(dst)  # KKSR_CFG's values again, over the fresh copy
    return True


def cfg_overrides(dst):
    """2026-11-18 (the reload leak's controls): KKSR_CFG="<file in BepInEx/config>|<section>|<key>|<value>;..." sets values in the
    instance's own copy of a plugin's config after it was mirrored from the test copy (never the test copy's). For settings that
    take effect only at a start (the bridge's General/Enabled); the bot's set() covers the rest."""
    spec = os.environ.get('KKSR_CFG', '')
    for item in filter(None, spec.split(';')):
        name, section, key, value = item.split('|')
        path = os.path.join(dst, 'BepInEx', 'config', name)
        lines = open(path, encoding='utf-8-sig').read().split('\n')
        current, done = None, False
        for i, line in enumerate(lines):
            t = line.strip()
            if t.startswith('[') and t.endswith(']'):
                current = t[1:-1]
            elif current == section and '=' in t and not t.startswith('#') and t.split('=', 1)[0].strip() == key:
                lines[i] = key + ' = ' + value
                done = True
        if not done:
            raise RuntimeError('KKSR_CFG: %s [%s] %s not found' % (name, section, key))
        with open(path, 'w', encoding='utf-8') as f:
            f.write('\n'.join(lines))
        print('instance config: %s [%s] %s = %s' % (name, section, key, value))


def no_splash(dst):
    """2026-11-17 (seen in use): BepInEx's loading splash is a window of its own that pops up in front of everything at every
    instance start; an instance has no use for it. Off in the instance's own BepInEx.cfg (the test copy's is not touched)."""
    cfg = os.path.join(dst, 'BepInEx', 'config', 'BepInEx.cfg')
    if not os.path.exists(cfg):
        return
    lines = open(cfg, encoding='utf-8-sig').read().split('\n')
    section = None
    for i, line in enumerate(lines):
        t = line.strip()
        if t.startswith('[') and t.endswith(']'):
            section = t
        elif section == '[SplashScreen]' and t.replace(' ', '').lower() == 'enabled=true':
            lines[i] = 'Enabled = false'
    with open(cfg, 'w', encoding='utf-8', newline='') as f:
        f.write('\n'.join(lines))


def no_ui_translation(dst):
    """2026-11-18 (WP9 9F): XUnity AutoTranslator's translation of uGUI text off in the instance's own config (the test copy's
    is not touched). Measured on the 33-person Studio scene: each workspace tree node (9520 of them) had its text looked up as
    it was made. No picture shows uGUI text (the shots render the cameras, not the screen overlay); texture translation (map
    signs and the like, which do show) stays on."""
    cfg = os.path.join(dst, 'BepInEx', 'config', 'AutoTranslatorConfig.ini')
    if not os.path.exists(cfg):
        return
    lines = open(cfg, encoding='utf-8-sig').read().split('\n')
    section = None
    for i, line in enumerate(lines):
        t = line.strip()
        if t.startswith('[') and t.endswith(']'):
            section = t
        elif section == '[TextFrameworks]' and t.replace(' ', '').lower() == 'enableugui=true':
            lines[i] = 'EnableUGUI=False'
    with open(cfg, 'w', encoding='utf-8', newline='') as f:
        f.write('\n'.join(lines))


def refresh_late(dst, mod=None):
    """WP8 8c (the warm pool): the newest mod and bot build into an instance's BepInEx\\late, top-level files over what is there
    (as build() lays them out). For an instance waiting in the pool at the title: the host has not loaded them yet, so the
    files are free. Returns the DLLs' SHA-256 by plugin/file."""
    mod = mod or ROOT
    hashes = {}
    for plug in ('KKS_RTBridge', 'KKS_RTBot'):
        src = os.path.join(mod, 'bin', plug)
        out = os.path.join(dst, 'BepInEx', 'late', plug)
        if not os.path.isdir(src) or not os.path.isdir(out):
            raise RuntimeError('refresh_late: no %s or %s (instance.py build --late)' % (src, out))
        robocopy(src, out, [f for f in os.listdir(src) if os.path.isfile(os.path.join(src, f))])
        for f in sorted(os.listdir(out)):
            if f.lower().endswith(('.dll', '.unity3d')):
                hashes[plug + '/' + f] = sha256(os.path.join(out, f))
    return hashes


def snapshot(source=DEFAULT_SOURCE):
    files = {}
    for d in AUDIT_DIRS:
        top = os.path.join(source, d)
        for root_, dirs, names in os.walk(top):
            for n in names:
                p = os.path.join(root_, n)
                try:
                    st = os.stat(p)
                except OSError:
                    continue
                files[os.path.relpath(p, source)] = [st.st_size, int(st.st_mtime)]
    return files


def audit(before, source=DEFAULT_SOURCE, ignore=('output_log.txt',)):
    after = snapshot(source)
    changed = sorted(k for k in set(before) | set(after) if before.get(k) != after.get(k) and os.path.basename(k) not in ignore)
    return changed


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest='cmd', required=True)
    b = sub.add_parser('build')
    b.add_argument('name')
    b.add_argument('--source', default=DEFAULT_SOURCE)
    b.add_argument('--mod')
    b.add_argument('--plugins', default='all')
    b.add_argument('--root', default=DEFAULT_ROOT)
    b.add_argument('--late', action='store_true', help='the mod and the bot in BepInEx\late (loaded by the host after the title)')
    s = sub.add_parser('snapshot')
    s.add_argument('out')
    s.add_argument('--source', default=DEFAULT_SOURCE)
    a = sub.add_parser('audit')
    a.add_argument('before')
    a.add_argument('--source', default=DEFAULT_SOURCE)
    args = ap.parse_args()
    if args.cmd == 'build':
        build(args.name, args.source, args.mod, args.plugins, args.root, args.late)
    elif args.cmd == 'snapshot':
        snap = snapshot(args.source)
        with open(args.out, 'w', encoding='utf-8') as f:
            json.dump(snap, f)
        print('%d files of %s' % (len(snap), args.source))
    else:
        with open(args.before, encoding='utf-8') as f:
            before = json.load(f)
        changed = audit(before, args.source)
        for k in changed[:200]:
            print('changed: %s' % k)
        print('%d files changed in %s' % (len(changed), args.source))
        sys.exit(1 if changed else 0)


if __name__ == '__main__':
    main()
