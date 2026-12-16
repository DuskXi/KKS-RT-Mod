"""The studio (CharaStudio.exe, 2026-11-11: a test of the studio's stability and look, real time and the full-quality
rendering while a video is recorded). Scene files loaded one after another (switching scenes is part of the stability test);
in each, from the camera the scene left: the session's mode (real time; 2026-11-12: native, the bot's default, or DLSS quality
with --dlss), the other one of the two (native, or DLSS quality: switching super resolution off and on again inside a scene
is part of the test too), and with Unity's fixed capture frame rate set as VideoExport sets it while recording ([Performance]
Full quality while recording takes over: native resolution): a picture and the frame times for each. --hold s: after the first
scene the session waits (the web controller can be looked at meanwhile).

    python tools/rtbot/scripts/studio_check.py [--install] [--dlss] [--scenes "ill_ss_sample_00.png|Official/koikatu_cs0006226.png"]
        [--seconds 8] [--hold 0] [--fps 30] [--gate 120]
    --gate: 2026-11-13, the power gate's watts before the studio starts (kksbot/load.py); 0: none. Printed with the timings.
"""
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session, bot_kwargs  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402
from kksbot.load import LoadMonitor  # noqa: E402

SCENES = 'ill_ss_sample_00.png|ill_ss_sample_02.png|Official/koikatu_cs0006226.png|Timeline/1620047645628.png'


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scenes = [s for s in arg('--scenes', SCENES).split('|') if s]
    seconds = int(arg('--seconds', '8'))
    hold = int(arg('--hold', '0'))
    fps = int(arg('--fps', '30'))
    # 2026-11-13: the power gate (kksbot/load.py): the card under 120 W before the studio starts, or the run is marked
    session = Session(idle=900, install='--install' in sys.argv, studio=True, fast='--fast' in sys.argv,
                      power_gate=int(arg('--gate', '120'))).start()
    pictures, report, loads = [], [], []
    try:
        with Bot(session=session, name='studio_check', caps=['config'], **bot_kwargs()) as bot:
            for i, scene in enumerate(scenes):
                tag = 's%d' % i
                try:
                    got = bot.studio_scene(scene, settle=15)
                except Exception as e:  # a scene that does not load is a result too
                    report.append('%s %s: NOT LOADED (%s)' % (tag, scene, e))
                    continue
                report.append('%s %s: %s characters' % (tag, scene, got.get('characters')))
                shot = dict(shots='default', portraits='', steady=8, frametimes=seconds)
                with LoadMonitor(tag + '_realtime') as load:  # 2026-11-12: the machine's load beside each measurement
                    pictures += bot.shots(tag + '_realtime', **shot)['pictures']
                loads.append(load.summary())
                if i == 0 and hold > 0:
                    print('HOLD %d s (the web controller can be looked at now)' % hold, flush=True)
                    time.sleep(hold)
                # 2026-11-12: the other mode of the two, then the session's again (the session itself puts its mode back at the end)
                other, back, label = ('Dlss', 'Off', '_dlss') if session.native else ('Off', session.upscale, '_native')
                bot.set('Performance', 'Super resolution', other)
                with LoadMonitor(tag + label) as load:  # 2026-11-12: the machine's load beside each measurement
                    pictures += bot.shots(tag + label, **shot)['pictures']
                loads.append(load.summary())
                bot.set('Performance', 'Super resolution', back)
                bot.capture_fps(fps)
                with LoadMonitor(tag + '_capture') as load:  # 2026-11-12: the machine's load beside each measurement
                    pictures += bot.shots(tag + '_capture', **shot)['pictures']
                loads.append(load.summary())
                bot.capture_fps(0)
    finally:
        session.close()
    if pictures:
        sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_compare.png'), columns=3, width=960)
    print(session.folder)
    print(session.power_gate_line())
    for line in loads:
        print(line)
    for line in report:
        print(line)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            text = f.read()
        for m in re.finditer(r'frametimes \[.*', text):
            print(m.group(0)[:170])
        for m in re.finditer(r'Full quality while recording: .*', text):
            print(m.group(0)[:160])
        bad = [l for l in text.splitlines() if re.search(r'DEVICE_HUNG|DEVICE_REMOVED|0x887A000|bridge stopped|did not reach fence|'
                                                          r'Starting the native bridge again|Stop\(|ERROR in ', l)]
        print('problems in the log: %d' % len(bad))
        for l in bad[:10]:
            print('  ' + l[:200])
    for p in pictures:
        print(p)


if __name__ == '__main__':
    main()
