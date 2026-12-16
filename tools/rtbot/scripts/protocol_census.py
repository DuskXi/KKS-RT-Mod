"""Shader protocol census (2026-11-12: the protocol of every shader beyond KKS / KKUTS / V+ / Az checked, on many character cards).
The female cards loaded in turn into one kept main-game scene (members replaced where they stand, about a second each), with
[Debug] Highlight what is not taken over on. From the game log:
- each shader's way in: "census: shader 'X' (queue, part) -> Target by route" (UnifiedShading.SwitchToUnified, once per kind);
- the protocol decisions: "by its properties: ..." (coverage, what is not understood);
- what is left on its own shader: "Character material left ..." / "Face overlay on the card's shader ...";
- the highlight's per-character lists of parts left ("Highlight, not taken over: ...").
Written to the session folder as census.json and census.md (shaders by how many cards use them, routes, what is left and on
whom). A group picture with the highlight every --shots-every rounds for looking.

    python tools/rtbot/scripts/protocol_census.py [--install] [--limit N] [--outfit 0] [--group 8] [--shots-every 12]
        [--folders "明日方舟|原神"] [--cards list.txt] [--chunk 200] [--resume renders/<time>_census] [--retry-naked]

Cards go in chunks of --chunk, one game session each, so the render lock is let go between chunks (other lines wait
otherwise for hours). Progress is kept in <census folder>/progress.json; --resume carries on where a run stopped.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import os
import re
import sys
from collections import defaultdict

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, BotError, Session  # noqa: E402

ROOT = kks_paths.card()


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def is_character(path):
    """A character card by what the file holds (the game's own mark after the picture), not by its name or folder: outfit
    cards and plain pictures sit in the same folders."""
    try:
        with open(path, 'rb') as f:
            return b'KoiKatuChara' in f.read()
    except OSError:
        return False


def cards():
    found = sorted(c for c in glob.glob(os.path.join(ROOT, '**', '*.png'), recursive=True) if is_character(c))
    folders = [f for f in arg('--folders', '').split('|') if f]
    if folders:
        found = [c for c in found if any(f in c for f in folders)]
    # --cards <file>: only these cards (one full path a line: a recheck of what an earlier census left)
    listed = arg('--cards', '')
    if listed:
        with open(listed, encoding='utf-8') as f:
            wanted = set(line.strip() for line in f if line.strip())
        found = [c for c in found if c in wanted]
    limit = int(arg('--limit', '0'))
    if limit > 0 and limit < len(found):
        # spread over the whole list (every folder), not its first ones
        step = len(found) / float(limit)
        found = [found[int(i * step)] for i in range(limit)]
    return found


def parse(log_path):
    routes = defaultdict(set)            # shader -> {"Target by route (part)"}
    decisions = defaultdict(set)         # shader -> {"by its properties: ..."}
    left = {}                            # shader -> one example line (renderer, material, properties)
    overlays = {}                        # shader -> one example line
    highlight = defaultdict(lambda: defaultdict(int))   # shader key -> character -> parts
    # what stays on her own shader once she settled: the last highlight before she was replaced (or at the chunk's end),
    # not the most ever seen - the takeover takes a few frames after loading, and the counts of those frames (her hair,
    # skin, clothes not yet switched) read as hundreds of characters left untaken (2026-11-12)
    current = defaultdict(dict)          # character -> {shader key: parts} in the latest highlight line

    def settle(who):
        for key, n in current.pop(who, {}).items():
            highlight[key][who] = n

    with open(log_path, encoding='utf-8', errors='replace') as f:
        for line in f:
            m = re.search(r'census: member \d+: (.+) removed\s*$', line)
            if m:
                settle(m.group(1))
                continue
            m = re.search(r"census: shader '(.+?)' \(queue (\d+), (.+?)\) -> (\S+) by (.+)$", line)
            if m:
                routes[m.group(1)].add('%s by %s (%s, q%s)' % (m.group(4), m.group(5).strip(), m.group(3), m.group(2)))
                continue
            m = re.search(r"Unified shading: shader '(.+?)' \(queue (\d+)\) by its properties: (.+)$", line)
            if m:
                decisions[m.group(1)].add('q%s: %s' % (m.group(2), m.group(3).strip()))
                continue
            m = re.search(r"Character material left on its own shader: '(.+?)' material '(.+?)' shader '(.+?)' queue (\d+) \| (.*)$", line)
            if m:
                left.setdefault(m.group(3), "'%s' / '%s' q%s | %s" % (m.group(1), m.group(2), m.group(4), m.group(5)[:300]))
                continue
            m = re.search(r"Face overlay on the card's shader: '(.+?)' material '(.+?)' shader '(.+?)' queue (\d+) \| (.*)$", line)
            if m:
                overlays.setdefault(m.group(3), "'%s' / '%s' q%s | %s" % (m.group(1), m.group(2), m.group(4), m.group(5)[:300]))
                continue
            m = re.search(r'Highlight, not taken over: \d+ parts: (.*)$', line)
            if m:
                current.clear()
                for part in re.split(r', (?=\[|[A-Z])', m.group(1)):
                    p = re.match(r'(?:\[(.+?)\] )?(.+?) x(\d+)(?: \(e\.g\. .*)?$', part.strip())
                    if p:
                        current[p.group(1) or '(no character)'][p.group(2)] = int(p.group(3))
    for who in list(current):
        settle(who)
    return routes, decisions, left, overlays, highlight


def report(folder, routes, decisions, left, overlays, highlight, loaded, failed):
    data = {
        'cards': loaded, 'failed': failed,
        'routes': {k: sorted(v) for k, v in routes.items()},
        'decisions': {k: sorted(v) for k, v in decisions.items()},
        'left': left, 'face_overlays': overlays,
        'highlight': {k: dict(v) for k, v in highlight.items()},
    }
    with open(os.path.join(folder, 'census.json'), 'w', encoding='utf-8') as f:
        json.dump(data, f, ensure_ascii=False, indent=1)
    lines = ['# 着色器协议普查', '', '%d 张卡载入，%d 张失败。' % (len(loaded), len(failed)), '',
             '## 接管的着色器（原着色器 → 统一着色器，走哪条路）', '']
    for shader in sorted(routes):
        lines.append('- `%s`: %s' % (shader, '; '.join(sorted(routes[shader]))))
    lines += ['', '## 按属性协议的判断', '']
    for shader in sorted(decisions):
        lines.append('- `%s`: %s' % (shader, ' | '.join(sorted(decisions[shader]))))
    lines += ['', '## 留在原着色器上的（角色材质）', '']
    for shader in sorted(left):
        lines.append('- `%s`: %s' % (shader, left[shader]))
    lines += ['', '## 脸上的叠加层留在原着色器上的', '']
    for shader in sorted(overlays):
        lines.append('- `%s`: %s' % (shader, overlays[shader]))
    lines += ['', '## 高亮：没接管的部件（按着色器，涉及的角色数）', '']
    for key in sorted(highlight, key=lambda k: -len(highlight[k])):
        who = highlight[key]
        lines.append('- `%s`: %d 个角色（%s）' % (key, len(who), ', '.join(sorted(who)[:8]) + (' ...' if len(who) > 8 else '')))
    with open(os.path.join(folder, 'census.md'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')


OTHER_OUTFITS = (1, 4, 2, 3, 5, 6, 0)  # swimsuit, school, pajamas, bath, the two more, plain


def dress(bot, who, group, outfit, worn):
    """The kept group dressed again after someone stood naked (an empty outfit of her card; nude is H, a non-H script picks
    another outfit). The bot's check is over the whole group, so one empty outfit failed the next seven cards until her place
    came round again (2026-11-12, 90 of 1200). The places are asked in turn, the place just filled first: the bot's answer
    names who stands there and who is naked; a naked one is put into her card's other outfits until she wears something:
    the swimsuit (1), then the school one (4, the game's 校内 slot, 2026-11-12: for when the swimsuit is empty too), then
    the rest. worn: place -> the outfit it wears. Returns None when no one is naked, else the place whose every outfit is empty."""
    for w in [who] + [x for x in range(group) if x != who]:
        now = worn.get(w, outfit)
        for o in [now] + [x for x in OTHER_OUTFITS if x != now]:
            r = bot.call('outfit', outfit=o, who=w)
            worn[w] = o
            naked = r.get('naked') or []
            if not naked:
                return None
            if r['changed'][0].rsplit(': ', 1)[0] not in naked:
                break  # she is dressed: someone else is the naked one
        else:
            return w
    return None


def run_chunk(folder, chunk, group, outfit, shots_every, install, loaded, failed):
    """One game session over one chunk of cards; the lock is let go between chunks so the other lines' runs get their
    turn (a 1900-card census held it for hours, 2026-11-12)."""
    session = Session(folder=folder, idle=900, timeout=2 * 3600, install=install, fast=True).start()
    crashed = False
    try:
        with Bot(session=session, name='protocol_census', caps=['config']) as bot:
            bot.set('Debug', 'Highlight what is not taken over', 'true')
            first = chunk[:group]
            bot.scene('census', member=[(c, outfit) for c in first], settle=8, map=1, mapmatch='MinsyukuOutside',
                      spawn='1.61,0,-62.27', door='19|18', cycle='Daytime')
            loaded += first
            worn = {}
            if bot.call('outfit', outfit=outfit, who=-1).get('naked'):
                dress(bot, 0, group, outfit, worn)
            last_dressed = first[0]
            rounds = 0
            for i, card in enumerate(chunk[group:]):
                who = i % group
                try:
                    bot.member(who, card, outfit=outfit)
                    worn[who] = outfit
                    loaded.append(card)
                    last_dressed = card
                except BotError as e:
                    if 'has ended' in str(e) or 'no serving game' in str(e):
                        crashed = True  # this card is tried again in the next chunk
                        break
                    if 'naked' in str(e):
                        worn[who] = outfit
                        place = dress(bot, who, group, outfit, worn)
                        if place is None:
                            loaded.append(card)  # her materials were read when she loaded; she now wears another outfit
                        else:
                            failed.append((card, str(e)[:200]))
                            bot.member(place, last_dressed, outfit=outfit)
                            worn[place] = outfit
                    else:
                        failed.append((card, str(e)[:200]))
                if who == group - 1:
                    rounds += 1
                    bot.wait(seconds=1.5)  # the highlight is rebuilt once a second
                    if shots_every > 0 and rounds % shots_every == 0:
                        bot.shots('census_%03d' % rounds, shots='group', groupviews='front', portraits='')
    except BotError as e:
        crashed = True
        print('chunk %s: %s' % (folder, str(e)[:300]), flush=True)
    finally:
        session.close()
    return crashed


def merge(into, part):
    routes, decisions, left, overlays, highlight = part
    for k, v in routes.items():
        into[0][k] |= v
    for k, v in decisions.items():
        into[1][k] |= v
    for k, v in left.items():
        into[2].setdefault(k, v)
    for k, v in overlays.items():
        into[3].setdefault(k, v)
    for k, v in highlight.items():
        for who, n in v.items():
            into[4][k][who] = max(into[4][k][who], n)


def main():
    every = cards()
    group = int(arg('--group', '8'))
    outfit = int(arg('--outfit', '0'))
    shots_every = int(arg('--shots-every', '12'))
    size = int(arg('--chunk', '200'))
    # --resume <census folder>: the cards already done there are skipped
    folder = os.path.abspath(arg('--resume', '') or os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(
        os.path.dirname(os.path.abspath(__file__))))), 'renders', __import__('time').strftime('%Y%m%d_%H%M%S') + '_census'))
    os.makedirs(folder, exist_ok=True)
    progress_path = os.path.join(folder, 'progress.json')
    progress = {'done': [], 'failed': [], 'chunks': 0}
    if os.path.exists(progress_path):
        with open(progress_path, encoding='utf-8') as f:
            progress = json.load(f)
    # cards no longer counted (outfit cards and plain pictures) drop out of the failures; --retry-naked: the cards failed by
    # someone else's empty outfit (before dress()) are tried again
    known = set(every)
    progress['failed'] = [f for f in progress['failed'] if f[0] in known and
                          not ('--retry-naked' in sys.argv and 'naked' in f[1])]
    install = '--install' in sys.argv
    crashes = 0
    while True:
        seen = set(progress['done']) | set(c for c, _ in progress['failed'])
        todo = [c for c in every if c not in seen]
        if not todo or crashes >= 3:
            break
        loaded, failed = [], []
        n = progress['chunks']
        crashed = run_chunk(os.path.join(folder, 's%02d' % n), todo[:size], group, outfit, shots_every, install, loaded, failed)
        # install stays on for every chunk: other lines install their own builds into the same test copy in between
        progress['done'] += loaded
        progress['failed'] += failed
        progress['chunks'] = n + 1
        with open(progress_path, 'w', encoding='utf-8') as f:
            json.dump(progress, f, ensure_ascii=False, indent=0)
        crashes = crashes + 1 if crashed and not loaded else 0
        print('%d / %d cards (%d chunks)' % (len(progress['done']), len(every), n + 1), flush=True)
    merged = (defaultdict(set), defaultdict(set), {}, {}, defaultdict(lambda: defaultdict(int)))
    for log in sorted(glob.glob(os.path.join(folder, 's*', 'game.log'))):
        merge(merged, parse(log))
    report(folder, *merged, loaded=[os.path.relpath(c, ROOT) for c in progress['done']], failed=progress['failed'])
    print(folder)


if __name__ == '__main__':
    main()
