"""2026-12-12 (the DLSS hang is to be fixed as well): the studio's scene changes, over and over, counting GPU hangs.

Nearly every studio session of November lost the device at a scene change. Scenes loaded one after another, --rounds times
round the list, with the upscaler asked for; a short wait in each, one picture a round. Counts: scene loads, bridge starts,
frames traced without any mesh, device losses, hang dumps, what upscaled.

    python tools/rtbot/scripts/studio_scene_loop.py [--install] [--rounds 5] [--upscale Dlss|Fsr|Off] [--settle 4]
        [--scenes "a.png|b.png"] [--set "Section|Key|value;..."] [--minutes 9] [--heavy] [--pressure MB]
    --minutes: the session ends itself after this long and gives its place up (the lines share the card: no run longer than
    10 minutes; more loads are more runs). --heavy: the big scenes too, the card to itself: only when no other line waits.
    --pressure: this much video memory held beside the game (tools/vram/pressure.py), so that it runs short; with --heavy only.
"""
import contextlib
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, BotError, Session, bot_kwargs  # noqa: E402
from kksbot.losses import verdict  # noqa: E402

# about 6 GB of video memory and 10 s a load; Official/koikatu_cs0006226.png (14 GB, 2 - 4 min a load) only with --heavy
SCENES = 'ill_ss_sample_00.png|ill_ss_sample_01.png|ill_ss_sample_02.png'
HEAVY = SCENES + '|ill_ss_sample_03.png|ill_ss_sample_04.png|Official/koikatu_cs0006226.png'


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    heavy = '--heavy' in sys.argv
    minutes = float(arg('--minutes', '9'))
    scenes = [s for s in arg('--scenes', HEAVY if heavy else SCENES).split('|') if s]
    rounds, settle = int(arg('--rounds', '5')), int(arg('--settle', '4'))
    upscale = arg('--upscale', 'Dlss')
    pressure = int(arg('--pressure', '0'))
    if upscale == 'Dlss':
        os.environ['KKSRT_STREAMLINE'] = '1'  # 2026-12-13: paused in the studio without it (native/Upscale.h)
    if pressure and not heavy:
        sys.exit('--pressure 只能和 --heavy 一起用：会挤掉别的线的显存')
    session = Session(idle=900, install='--install' in sys.argv, studio=True, upscale=upscale, native=upscale == 'Off', load='heavy' if heavy else 'light').start()
    until = time.time() + minutes * 60
    loaded = failed = 0
    held = contextlib.nullcontext()
    if pressure:
        sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'vram'))
        import pressure as vram
        held = vram.hold(pressure, minutes * 60 + 60)
    try:
        with Bot(session=session, name='studio_scene_loop', caps=['config'], **bot_kwargs()) as bot, held:
            for item in [x for x in arg('--set', '').split(';') if x.strip()]:
                section, key, value = item.split('|')
                bot.set(section, key, value)
                print('%s / %s = %s' % (section, key, value))
            for r in range(rounds):
                if time.time() > until:
                    print('到了 %g 分钟，让出名额' % minutes)
                    break
                for i, scene in enumerate(scenes):
                    try:
                        bot.studio_scene(scene, settle=settle)
                        loaded += 1
                    except BotError as e:
                        failed += 1
                        print('第 %d 轮 %s 没载入：%s' % (r + 1, scene, e), flush=True)
                        if 'ended' in str(e):
                            raise
                    if i == 0 and r % 4 == 0:
                        bot.shots('loop_%02d' % (r + 1), shots='default', portraits='', steady=8)
                print('第 %d / %d 轮完成，累计载入 %d 个场景' % (r + 1, rounds, loaded), flush=True)
    except BotError as e:
        print('中断：%s' % e)
    finally:
        session.close()
    text = open(os.path.join(session.folder, 'game.log'), encoding='utf-8', errors='replace').read()

    def count(pattern):
        return len(re.findall(pattern, text))

    print('会话：%s' % session.folder)
    print('场景载入 %d（失败 %d），桥启动 %d，空场景段 %d，设备丢失 %d，挂死转储 %d，DLSS 沿用同一设备 %d 次' % (
        loaded, failed, count(r'\] Ready at'), count('traced without any mesh'), count('device removed, reason'), count('hang dump written'),
        count('DLSS kept on the same device')))
    print(verdict(text))
    for line in sorted(set(re.findall(r'super resolution: (?:DLSS|FSR) running[^\n]*', text))):
        print('  ' + line)
    return 0


if __name__ == '__main__':
    sys.exit(main())
