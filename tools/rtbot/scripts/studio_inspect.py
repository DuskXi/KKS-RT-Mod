"""The photoreal style in the studio (2026-11-17: the studio counts as much as the main game, and photoreal was
looked at in the main game almost only). Three studio scenes the bot has used (props, several people): each the studio's own
camera and the first person's face, the photoreal style, the studio's own lights. Look only: materials not taken over (Unity's
own shine, all-white or all-black parts), missing models, exposure and white balance, glass / metal / cloth on the props.
Heavy (a studio scene's people are not known before it loads).

    python tools/rtbot/scripts/studio_inspect.py [--install] [--scenes a.png|b.png]
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scenes = [s for s in arg('--scenes', 'Official/koikatu_cs0006226.png|Official/koikatu_cs0005956.png|ill_ss_sample_02.png').split('|') if s]
    vanilla = '--vanilla' in sys.argv  # 2026-11-17: the game alone (no bridge), to tell an asset from a material not taken over
    sweep = arg('--sweep', '')  # e.g. Photoreal|Meter subjects in view only|true|false
    debugviews = arg('--debugviews', '')  # e.g. 14,1: the bridge's debug views after each picture
    checkout = arg('--checkout', None)  # another checkout's run_jobs and build (e.g. the main one's)
    styles = arg('--styles', 'Photoreal').split('|')  # e.g. Photoreal|Anime: each scene in each style
    frametimes = arg('--frametimes', '')  # Section|Key: every frame's time with it true / false / true (15 s each), the scene kept
    session = Session(idle=900, install='--install' in sys.argv, studio=True, vanilla=vanilla, checkout=checkout).start()
    try:
        with Bot(session=session, caps=['config'], name='studio_inspect' + ('_vanilla' if vanilla else ''),
                 dirty='ignore' if vanilla else 'clean') as bot:
            for i, scene in enumerate(scenes):
                info = bot.studio_scene(scene, settle=30)
                print(scene, {k: info.get(k) for k in ('characters', 'people')}, flush=True)
                for style in ([''] if vanilla else styles):
                    if style:
                        bot.set('Style', 'Rendering style', style)
                        bot.wait(4)
                    name = 's%d_%s%s' % (i, os.path.splitext(os.path.basename(scene))[0], '_' + style if style else '')
                    more = {'sweep': sweep, 'pershot': 8} if sweep and not vanilla else {}
                    if debugviews and not vanilla:
                        more.update(debugshot='*', debugviews=debugviews)
                    print(bot.shots(name, shots='default', portraits='', faceviews='front', facedist=0.6, steady=12, **more)['pictures'], flush=True)
                if frametimes and not vanilla:
                    section, key = frametimes.split('|')
                    for k, on in enumerate((True, False, True)):
                        bot.set(section, key, on)
                        bot.wait(8)
                        bot.shots('s%d_ft%d_%s' % (i, k, 'on' if on else 'off'), shots='', portraits='', frametimes=15)
                    bot.set(section, key, True)
    finally:
        session.close()
    print(session.folder)


if __name__ == '__main__':
    main()
