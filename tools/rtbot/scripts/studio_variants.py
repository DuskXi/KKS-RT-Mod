"""One studio scene pictured under several settings (2026-11-12: a portrait's girl dark in the rays - is it the geometric
light rules, or a prop the rays should not see?). Each variant sets its keys, lets the eye settle free and takes the default
shot plus the asked debug views; every key goes back as it was (the bot's restore) before the next variant and at the end.

    python tools/rtbot/scripts/studio_variants.py [--install] [--build <checkout>] [--pin <settings.json>] [--scene Official/koikatu_cs0002750.png] [--views 3]
        [--variants "as_is;geometric_off:Unified lighting|Geometric light rules|false"]

A variant is name or name:Section|Key|Value[,Section|Key|Value...]; variants are split by ";".
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def parse_variants(text):
    variants = []
    for part in [p for p in text.split(';') if p.strip()]:
        name, _, keys = part.partition(':')
        settings = []
        for item in [k for k in keys.split(',') if k.strip()]:
            section, key, value = item.split('|')
            settings.append((section.strip(), key.strip(), value.strip()))
        variants.append((name.strip(), settings))
    return variants


def main():
    scene = arg('--scene', 'Official/koikatu_cs0002750.png')
    views = arg('--views', '3')
    variants = parse_variants(arg('--variants', 'as_is;geometric_off:Unified lighting|Geometric light rules|false'))
    build = arg('--build', '')  # 2026-11-13: whose bin is installed (a tools-only worktree has none of its own)
    session = Session(idle=600, install='--install' in sys.argv, studio=True, fast=True,
                      checkout=os.path.abspath(build) if build else None).start()
    pictures = []
    try:
        with Bot(session=session, name='studio_variants', caps=['config'], dirty='clean') as bot:  # 2026-11-13 (review): clean first, then the pins
            bot.studio_scene(scene, settle=20)
            # 2026-11-13: --pin <json> ({"Section|Key": value}): held under every variant (set again after each restore) - the
            # test copy's config is whatever the last run left (a run killed in an outage left the reference path tracer on)
            pins = {}
            if arg('--pin', ''):
                import json
                with open(arg('--pin', ''), encoding='utf-8') as f:
                    pins = json.load(f)
            for name, settings in variants:
                bot.restore()  # the variant before this one's keys back as they were
                for k, v in pins.items():
                    section, key = k.split('|', 1)
                    bot.set(section, key, str(v).lower() if isinstance(v, bool) else str(v))
                for section, key, value in settings:
                    bot.set(section, key, value)
                pictures += bot.shots(name, shots='default', portraits='', holdeye=0, steady=10, debugshot='*' if views else '',
                                      debugviews=views)['pictures']
            bot.restore()
    finally:
        session.close()
    main_pictures = [os.path.join(session.folder, p) for p in pictures if p.endswith('.png')]
    if main_pictures:
        sheet(main_pictures, os.path.join(session.folder, '_variants.png'), columns=2, width=960)
    print(session.folder)


if __name__ == '__main__':
    main()
