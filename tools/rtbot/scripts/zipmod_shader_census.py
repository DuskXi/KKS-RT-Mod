r"""Zipmod shader census (2026-11-13, docs/release/Mod体验优化路线.md section 2: 全部 zipmod 带的着色器普查（不只是卡片实际用到的），
逐个对协议，对不上的按它自己声明的属性写翻译).
Every shader every installed zipmod ships - not only those the cards use (protocol_census.py) - put to the bridge's unified
shading: for each part it can be (clothes / item, skin, hair, a layer over another, the face's layers and eyes, a map's or a
studio item's material) the target and route it would take, the protocol coverage and the properties it does not understand,
or why it is left. Nothing here reads Unity's files (no UnityPy): the game loads the bundles (the bot's shadercensus command,
the bridge's KKSRTBridge.ShaderCensus).

    python tools/rtbot/scripts/zipmod_shader_census.py [--install] [--build <checkout>] [--limit N] [--match text]
        [--chunk 300] [--chunk-mb 3000] [--stop-mb 0] [--mods "<test copy>\mods"] [--tmp <state root>\kksrt_census_tmp]
        [--resume renders/<time>_shadercensus] [--report-only]

    a first test:  python tools/rtbot/scripts/zipmod_shader_census.py --install --limit 30 --chunk 40

The zipmods are indexed once (index.json in the census folder: every *.unity3d entry with its CRC and size). Bundles alike in
CRC and size are loaded once and counted for every zipmod that ships them; the bot asks the bridge once per shader signature
(name, properties, passes) in a session. --limit N takes N zipmods spread over the whole list, --match only those whose path
holds the text. Each chunk's bundles (--chunk bundles, at most --chunk-mb MB of files) are extracted to <tmp>\<census>\c<NN>
(only files this script makes, removed after the chunk), then one game session reads them (s<NN>: the render lock is let go
between chunks for the other lines). --install puts the build of --build (default this checkout: its bin\KKS_RTBridge and
bin\KKS_RTBot) in before each session. Progress is kept in progress.json; --resume <census folder> carries on where a run
stopped (a bundle the game ended on is marked failed and not tried again). Written to the census folder: census.json and
census.md (shaders by how many zipmods ship them, the route per part, what is left and why, the properties most often not
understood: the to-do list for protocol translations). --report-only with --resume: the report again from what was read.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import os
import re
import shutil
import sys
import time
import zipfile
from collections import Counter, defaultdict

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, BotError, Session  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))  # the checkout
MODS = kks_paths.game(r'mods')
TMP = kks_paths.state(r'kksrt_census_tmp')
KINDS = ('clothes', 'skin', 'hair', 'layer', 'faceLayer', 'faceMeshLayer', 'faceMeshPart', 'iris', 'sclera', 'room')
KIND_NAMES = {'clothes': '衣服 / 物品', 'skin': '皮肤', 'hair': '头发', 'layer': '叠加层', 'faceLayer': '脸上的层', 'faceMeshLayer': '脸网格上的叠加层', 'faceMeshPart': '脸网格里的其他部件',
              'iris': '虹膜', 'sclera': '眼白', 'room': '地图 / 工作室物品'}
OURS = re.compile(r'^[0-9a-f]{8}_\d+\.unity3d$')  # the names this script gives the bundles it extracts

try:
    sys.stdout.reconfigure(errors='replace')  # zipmod names in any script on any console
except (AttributeError, ValueError):
    pass


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def key_of(entry_crc, size):
    return '%08x_%d' % (entry_crc & 0xffffffff, size)


def build_index(mods, path):
    """Every zipmod's *.unity3d entries (name, CRC, size), from the zip directories only (nothing extracted)."""
    if os.path.exists(path):
        with open(path, encoding='utf-8') as f:
            index = json.load(f)
        if os.path.normcase(index.get('mods', '')) == os.path.normcase(mods):
            return index
    found = []
    for folder, _, files in os.walk(mods):
        for name in files:
            if name.lower().endswith(('.zipmod', '.zip')):
                found.append(os.path.join(folder, name))
    found.sort(key=lambda p: os.path.relpath(p, mods).lower())
    zipmods = []
    start = time.time()
    for i, path_ in enumerate(found):
        entry = {'path': os.path.relpath(path_, mods)}
        try:
            with zipfile.ZipFile(path_) as z:
                entry['bundles'] = [[info.filename, info.CRC, info.file_size] for info in z.infolist()
                                    if not info.is_dir() and info.filename.lower().endswith('.unity3d')]
        except Exception as e:  # a broken or unreadable archive is a result
            entry['error'] = '%s: %s' % (type(e).__name__, str(e)[:200])
        zipmods.append(entry)
        if (i + 1) % 500 == 0:
            print('indexed %d / %d zipmods (%.0f s)' % (i + 1, len(found), time.time() - start), flush=True)
    index = {'mods': mods, 'time': time.strftime('%Y-%m-%d %H:%M:%S'), 'zipmods': zipmods}
    with open(path + '.tmp', 'w', encoding='utf-8') as f:
        json.dump(index, f, ensure_ascii=False)
    os.replace(path + '.tmp', path)
    print('indexed %d zipmods, %d bundles' % (len(zipmods), sum(len(z.get('bundles', [])) for z in zipmods)), flush=True)
    return index


def select(index):
    mods = index['zipmods']
    match = arg('--match', '')
    if match:
        mods = [z for z in mods if match.lower() in z['path'].lower()]
    limit = int(arg('--limit', '0'))
    if 0 < limit < len(mods):
        # spread over the whole list (every folder), not its first ones
        step = len(mods) / float(limit)
        mods = [mods[int(i * step)] for i in range(limit)]
    return mods


def bundles_of(mods):
    """unique: bundle key -> (zipmod, entry, size) of the first that ships it; shipped: key -> every (zipmod, entry)."""
    unique, shipped = {}, defaultdict(list)
    for z in mods:
        for entry, crc, size in z.get('bundles', []):
            key = key_of(crc, size)
            shipped[key].append((z['path'], entry))
            unique.setdefault(key, (z['path'], entry, size))
    return unique, shipped


def next_chunk(todo, unique, count, max_bytes):
    chunk, total = [], 0
    for key in todo:
        size = unique[key][2]
        if chunk and (len(chunk) >= count or total + size > max_bytes):
            break
        chunk.append(key)
        total += size
    return chunk


def clear_ours(folder):
    """Removes the bundles this script extracted into folder (its own names only), then the folder if it is empty."""
    if not os.path.isdir(folder):
        return
    for name in os.listdir(folder):
        if OURS.match(name):
            try:
                os.remove(os.path.join(folder, name))
            except OSError as e:
                print('could not remove %s: %s' % (name, e), flush=True)
    try:
        os.rmdir(folder)
    except OSError:
        pass  # something else is in it: left


def extract(chunk, unique, mods_root, folder):
    """The chunk's bundles into folder, as <key>.unity3d; returns the bot's list lines and the bundles that failed."""
    os.makedirs(folder, exist_ok=True)
    lines, failed = [], {}
    by_zip = defaultdict(list)
    for key in chunk:
        by_zip[unique[key][0]].append(key)
    for zrel, keys in by_zip.items():
        try:
            with zipfile.ZipFile(os.path.join(mods_root, zrel)) as z:
                for key in keys:
                    entry = unique[key][1]
                    target = os.path.join(folder, key + '.unity3d')
                    try:
                        with z.open(entry) as src, open(target, 'wb') as out:
                            shutil.copyfileobj(src, out, 1 << 20)
                        lines.append('\t'.join((target, zrel, entry)))
                    except Exception as e:
                        failed[key] = 'extract: %s: %s' % (type(e).__name__, str(e)[:200])
        except Exception as e:
            for key in keys:
                failed[key] = 'extract: %s: %s' % (type(e).__name__, str(e)[:200])
    return lines, failed


def read_lines(path):
    records = []
    if not os.path.exists(path):
        return records
    with open(path, encoding='utf-8', errors='replace') as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            try:
                records.append(json.loads(line))
            except ValueError:
                pass  # a line cut off when the game ended
    return records


def bundle_key(path):
    name = os.path.basename(path or '')
    return name[:-len('.unity3d')] if name.endswith('.unity3d') else name


def run_chunk(folder, list_path, install, checkout, stop_mb, count):
    """One game session over one chunk; returns the bot's answer (None when the session or the command failed)."""
    try:
        session = Session(folder=folder, idle=900, timeout=max(2 * 3600, 600 + 90 * count), install=install, fast=True,
                          checkout=checkout).start()
    except BotError as e:
        print('chunk %s: the session did not start: %s' % (folder, str(e)[:300]), flush=True)
        return None
    try:
        with Bot(session=session, name='zipmod_shader_census') as bot:
            return bot.shader_census(list_path, out='shaders.jsonl', unload_every=20, stop_mb=stop_mb)
    except BotError as e:
        print('chunk %s: %s' % (folder, str(e)[:300]), flush=True)
        return None
    finally:
        session.close()


def outcome(kind):
    """One part's answer in a few words: 'MainItemPlus by its properties' protocol', 'left: ...', 'error: ...'."""
    if not isinstance(kind, dict):
        return 'no answer'
    if kind.get('error'):
        return 'error: ' + kind['error']
    if kind.get('target'):
        return '%s by %s' % (kind['target'].replace('KKSUnified/', ''), kind.get('route'))
    return 'left: %s' % kind.get('left')


def report(folder, mods, unique, shipped, progress):
    selected = set(z['path'] for z in mods)
    shaders = {}     # name -> {'zipmods': set, 'variants': {signature: {...}}}
    bundles = {}     # key -> its bundle line
    for path in sorted(glob.glob(os.path.join(folder, 's*', 'shaders.jsonl'))):
        for rec in read_lines(path):
            kind = rec.get('type')
            if kind == 'bundle':
                bundles[bundle_key(rec.get('bundle'))] = rec
            elif kind == 'shader':
                key = bundle_key(rec.get('bundle'))
                zips = set(z for z, _ in shipped.get(key, [])) & selected or {rec.get('zipmod', '?')}
                s = shaders.setdefault(rec.get('name', '?'), {'zipmods': set(), 'variants': {}})
                s['zipmods'] |= zips
                v = s['variants'].setdefault(rec.get('signature') or rec.get('error') or '?', {
                    'zipmods': set(), 'queue': rec.get('queue'), 'supported': rec.get('supported'),
                    'renderType': rec.get('renderType'), 'passes': None, 'loaded': rec.get('loaded'), 'properties': None,
                    'bridge': None, 'error': rec.get('error'), 'example': '%s | %s' % (rec.get('zipmod'), rec.get('entry'))})
                v['zipmods'] |= zips
                # a reused line (a signature met before in its session) has no properties, passes or answer: the first one has
                if v['properties'] is None and rec.get('properties') is not None:
                    v['properties'] = [(p.get('name'), p.get('type')) for p in rec['properties']]
                    v['passes'] = rec.get('passes')
                if v['bridge'] is None and rec.get('bridge') is not None:
                    v['bridge'] = rec['bridge']

    # per part: outcomes weighted by the zipmods shipping each shader; the properties not understood (the to-do list)
    per_kind = {k: Counter() for k in KINDS}
    left = {k: [] for k in KINDS}
    todo = defaultdict(lambda: {'zipmods': set(), 'shaders': set(), 'kinds': Counter()})
    shader_rows = []
    for name, s in shaders.items():
        kinds_out = {}
        for k in KINDS:
            counts = Counter()
            for v in s['variants'].values():
                bridge = v['bridge'] if isinstance(v['bridge'], dict) else {}
                answer = (bridge.get('kinds') or {}).get(k) if not bridge.get('error') else {'error': bridge['error']}
                text = outcome(answer) if bridge else 'not asked'
                counts[text] += len(v['zipmods'])
                if isinstance(answer, dict):
                    # taken over: what its target has no place for (RoomStandard: the textures that keep a material on its own
                    # shader once set); left: what the nearest protocol had no place for
                    if answer.get('target') == 'KKSUnified/RoomStandard':
                        missing = answer.get('withoutPlace')
                    elif answer.get('target'):
                        missing = answer.get('notUnderstood')
                    else:
                        missing = answer.get('protocolNotUnderstood')
                    for prop in missing or []:
                        t = todo[prop]
                        t['zipmods'] |= v['zipmods']
                        t['shaders'].add(name)
                        t['kinds'][k] += 1
            kinds_out[k] = dict(counts)
            main = counts.most_common(1)[0][0] if counts else 'not asked'
            per_kind[k][main.split(' by ')[0] if not main.startswith('left') else main] += len(s['zipmods'])
            if main.startswith('left: '):
                left[k].append((len(s['zipmods']), name, main[len('left: '):]))
        shader_rows.append((len(s['zipmods']), name, kinds_out))
    shader_rows.sort(key=lambda r: (-r[0], r[1].lower()))

    failed = progress.get('failed', {})
    not_loaded = {k: b.get('error') for k, b in bundles.items() if b.get('loaded') == 'no'}
    held = sum(1 for b in bundles.values() if b.get('loaded') == 'held')
    scenes = sum(1 for b in bundles.values() if b.get('scene'))  # a map's scene bundle: its shaders come only with its scene
    data = {
        'mods': arg('--mods', MODS), 'zipmods': len(mods), 'zipmodErrors': {z['path']: z['error'] for z in mods if z.get('error')},
        'bundles': {'entries': sum(len(z.get('bundles', [])) for z in mods), 'unique': len(unique), 'read': len(bundles),
                    'heldByTheGame': held, 'scenes': scenes, 'notLoaded': not_loaded, 'failed': failed},
        'shaders': {name: {
            'zipmods': sorted(s['zipmods']),
            'variants': [{'signature': sig, 'zipmods': len(v['zipmods']), 'queue': v['queue'], 'supported': v['supported'],
                          'renderType': v['renderType'], 'passes': v['passes'], 'properties': v['properties'], 'example': v['example'],
                          'bridge': v['bridge'], 'error': v['error']} for sig, v in s['variants'].items()],
            'kinds': kinds_out} for (_, name, kinds_out), s in ((r, shaders[r[1]]) for r in shader_rows)},
        'todo': sorted(({'property': p, 'zipmods': len(t['zipmods']), 'shaders': sorted(t['shaders']), 'kinds': dict(t['kinds'])}
                        for p, t in todo.items()), key=lambda x: (-x['zipmods'], -len(x['shaders']), x['property'])),
    }
    with open(os.path.join(folder, 'census.json'), 'w', encoding='utf-8') as f:
        json.dump(data, f, ensure_ascii=False, indent=1)

    lines = ['# Zipmod 着色器普查', '',
             '%d 个 zipmod（%d 个读不了），%d 个 unity3d 包（内容不同的 %d 个），读了 %d 个（%d 个是游戏已载入的，%d 个是地图场景包、着色器没读），%d 个载不进，%d 个失败；'
             '%d 种着色器（按名字）。数字是带它的 zipmod 数。' % (
                 len(mods), len(data['zipmodErrors']), data['bundles']['entries'], len(unique), len(bundles), held, scenes, len(not_loaded),
                 len(failed), len(shaders)), '',
             '注意：每个着色器按它自己的默认值问（它的队列，没设贴图）；真实材质的队列、关键字、贴图可能让结果不同。', '',
             '## 按部件：接到哪里 / 留下', '']
    for k in KINDS:
        top = ', '.join('%s %d' % (o, n) for o, n in per_kind[k].most_common(8))
        lines.append('- **%s**（%s）: %s' % (k, KIND_NAMES[k], top))
    lines += ['', '## 翻译待办：最常见的不懂的属性', '',
              '目标着色器没有位置、也不在“已懂”名单里的属性（接管了的按目标算，留下的按最接近的协议算）。', '']
    for t in data['todo'][:80]:
        lines.append('- `%s`: %d 个 zipmod，%d 种着色器（%s）；例：%s' % (
            t['property'], t['zipmods'], len(t['shaders']), ', '.join('%s %d' % kv for kv in sorted(t['kinds'].items())),
            ', '.join('`%s`' % s for s in t['shaders'][:5]) + (' ...' if len(t['shaders']) > 5 else '')))
    for k in ('clothes', 'hair', 'room', 'skin', 'layer'):
        rows = sorted(left[k], key=lambda r: (-r[0], r[1].lower()))
        if not rows:
            continue
        reasons = Counter(r[2] for r in rows)
        lines += ['', '## 留在原着色器上的：%s（%s），%d 种' % (k, KIND_NAMES[k], len(rows)), '',
                  '原因：' + '; '.join('%s %d' % (why, n) for why, n in reasons.most_common(10)), '']
        for n, name, why in rows[:150]:
            lines.append('- `%s` (%d): %s' % (name, n, why))
        if len(rows) > 150:
            lines.append('- ... 还有 %d 种（census.json）' % (len(rows) - 150))
    lines += ['', '## 全部着色器（按带它的 zipmod 数）', '']
    for n, name, kinds_out in shader_rows:
        s = shaders[name]
        parts = []
        for k in KINDS:
            counts = kinds_out.get(k) or {}
            if counts:
                best = max(counts.items(), key=lambda kv: kv[1])[0]
                parts.append('%s: %s%s' % (k, best, ' (+%d 种别的)' % (len(counts) - 1) if len(counts) > 1 else ''))
        unsupported = any(v['supported'] is False for v in s['variants'].values())
        lines.append('- `%s` (%d 个 zipmod，%d 个变体%s): %s' % (name, n, len(s['variants']), '，这块显卡不支持' if unsupported else '',
                                                           '; '.join(parts)))
    if not_loaded or failed:
        lines += ['', '## 没读到的包', '']
        for key, why in sorted(failed.items()):
            z, e, _ = unique.get(key, ('?', '?', 0))
            lines.append('- %s | %s: %s' % (z, e, why))
        for key, why in sorted(not_loaded.items()):
            z, e, _ = unique.get(key, ('?', '?', 0))
            lines.append('- %s | %s: %s' % (z, e, why))
    with open(os.path.join(folder, 'census.md'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')


def main():
    mods_root = arg('--mods', MODS)
    folder = os.path.abspath(arg('--resume', '') or os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_shadercensus'))
    os.makedirs(folder, exist_ok=True)
    index = build_index(mods_root, os.path.join(folder, 'index.json'))
    mods = select(index)
    unique, shipped = bundles_of(mods)
    print('%d zipmods, %d bundles (%d unlike in content)' % (len(mods), sum(len(z.get('bundles', [])) for z in mods), len(unique)), flush=True)
    progress_path = os.path.join(folder, 'progress.json')
    progress = {'done': [], 'failed': {}, 'chunks': 0}
    if os.path.exists(progress_path):
        with open(progress_path, encoding='utf-8') as f:
            progress = json.load(f)
    install = '--install' in sys.argv
    checkout = arg('--build', None)
    count = int(arg('--chunk', '300'))
    max_bytes = int(float(arg('--chunk-mb', '3000')) * 1024 * 1024)
    stop_mb = float(arg('--stop-mb', '0'))
    tmp = os.path.join(arg('--tmp', TMP), os.path.basename(folder))
    crashes = 0
    while '--report-only' not in sys.argv:
        seen = set(progress['done']) | set(progress['failed'])
        todo = [k for k in unique if k not in seen]
        if not todo or crashes >= 3:
            break
        n = progress['chunks']
        chunk = next_chunk(todo, unique, count, max_bytes)
        chunk_tmp = os.path.join(tmp, 'c%03d' % n)
        session_folder = os.path.join(folder, 's%03d' % n)
        os.makedirs(session_folder, exist_ok=True)
        clear_ours(chunk_tmp)  # a run stopped before its cleanup
        answer = None
        try:
            lines, extract_failed = extract(chunk, unique, mods_root, chunk_tmp)
            progress['failed'].update(extract_failed)
            list_path = os.path.join(session_folder, 'bundles.txt')
            with open(list_path, 'w', encoding='utf-8') as f:
                f.write('\n'.join(lines) + '\n')
            print('chunk %d: %d bundles extracted (%.0f MB)' % (n, len(lines), sum(unique[k][2] for k in chunk) / 1048576.0), flush=True)
            if lines:
                answer = run_chunk(session_folder, list_path, install, checkout, stop_mb, len(lines))
        finally:
            clear_ours(chunk_tmp)
        # what the game read: a bundle line each; one begun and not ended is where the game stopped
        records = read_lines(os.path.join(session_folder, 'shaders.jsonl'))
        ended = set(bundle_key(r.get('bundle')) for r in records if r.get('type') == 'bundle')
        begun = [bundle_key(r.get('bundle')) for r in records if r.get('type') == 'begin']
        done_now = [k for k in chunk if k in ended]
        crashed_on = [k for k in begun if k not in ended]
        for key in crashed_on:
            progress['failed'][key] = 'the game ended while reading it'
        progress['done'] += done_now
        progress['chunks'] = n + 1
        with open(progress_path + '.tmp', 'w', encoding='utf-8') as f:
            json.dump(progress, f, ensure_ascii=False, indent=0)
        os.replace(progress_path + '.tmp', progress_path)
        crashes = crashes + 1 if not done_now else 0
        print('%d / %d bundles read, %d failed (%d chunks)%s' % (
            len(progress['done']), len(unique), len(progress['failed']), n + 1,
            '; this chunk: %s shaders, %s asked, %s s' % (answer.get('shaders'), answer.get('asked'), answer.get('seconds')) if answer else
            '; this chunk did not finish'), flush=True)
    for path in (tmp, os.path.dirname(tmp)):
        try:
            os.rmdir(path)  # only when empty: nothing but what this script made was ever there
        except OSError:
            pass
    report(folder, mods, unique, shipped, progress)
    print(folder)


if __name__ == '__main__':
    main()
