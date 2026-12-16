"""The user's own picture settings, for a bot session (2026-12-12). The shared test copy's bridge config - every instance is
made from it - had drifted from what the user plays with: the AgX film curve (played with: Neutral), exposure for the face on
(off), the matrix meter's subject weight 2 (0.5), all left by old trials, so every line's pictures of 11-14 .. 12-12 showed a
picture the user never saw. Read (never written) from the user's game; nothing of it is kept in the repository.

    from kksbot.user_look import apply
    apply(bot)                      # caps=['config']; set back by the script's end
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os

CONFIG = kks_paths.user_game(r'BepInEx\config\kks.rtbridge.cfg')
# what decides the picture; the style is the script's own choice
SECTIONS = ('Ambient occlusion', 'Shadows', 'Reflections', 'Indirect light', 'Eye adaptation', 'Air', 'Glare', 'Look', 'Photoreal', 'Clouds',
            'Unified lighting', 'Unified shading', 'Skin', 'Style')
# defaults changed since that file was written: the bridge gives each config file the new one once, where it still holds the old
# (its version key says whether it has) - what the user will see is the new one. (version section, key), setting: old -> new
MOVED = {(('Look', 'Look settings version'), ('Look', 'Grade: black level')): ('0.015', '0'),
         (('Look', 'Look settings version'), ('Unified lighting', 'Neutral look: contrast')): ('1.25', '1'),
         (('Look', 'Look settings version'), ('Style', 'Realistic film contrast')): ('1.5', '1'),
         (('Skin', 'Skin settings version'), ('Skin', 'Skin reflectance scale')): ('0.6', '0.9'),
         (('Skin', 'Skin settings version'), ('Skin', 'Drawn shade colour')): ('0', '1'),
         (('Skin', 'Skin settings version'), ('Skin', 'Skin colour hue shift')): ('0', '-12'),
         (('Skin', 'Skin settings version'), ('Skin', 'Skin colour saturation')): ('1', '1.5')}
LEAVE = ('rendering style', 'depth of field', 'converged', 'semen', 'ejaculation', 'liquid', 'sperm')


def read(path=CONFIG):
    """{(section, key): value} of a BepInEx config."""
    out, section = {}, ''
    with open(path, encoding='utf-8-sig', errors='replace') as f:
        for line in f:
            line = line.strip()
            if line.startswith('['):
                section = line.strip('[]')
            elif '=' in line and not line.startswith('#'):
                key, value = line.split('=', 1)
                out[section, key.strip()] = value.strip()
    return out


def picture(path=CONFIG):
    every = read(path)
    out = {k: v for k, v in every.items() if k[0] in SECTIONS and not any(w in k[1].lower() for w in LEAVE) and 'settings version' not in k[1].lower()}
    for (version, key), (old, new) in MOVED.items():
        if every.get(version, '0') == '0' and out.get(key) == old:
            out[key] = new
    return out


def apply(bot, path=CONFIG, quiet=False):
    """Every picture setting of the user's set in this session. Returns [(section, key, before, now)] of those that differed."""
    changed, missing = [], 0
    for (section, key), value in sorted(picture(path).items()):
        try:
            before = bot.set(section, key, value).get('before')
        except Exception:     # a key this build does not have
            missing += 1
            continue
        if str(before).strip().lower() != value.strip().lower():
            changed.append((section, key, before, value))
    if not quiet:
        print('user look: %d settings differed from this copy (%d unknown to this build)' % (len(changed), missing), flush=True)
        for c in changed:
            print('   %s | %s: %s -> %s' % c, flush=True)
    return changed


if __name__ == '__main__':
    print(len(picture()), 'picture settings in', CONFIG, '(%s)' % ('there' if os.path.exists(CONFIG) else 'missing'))
