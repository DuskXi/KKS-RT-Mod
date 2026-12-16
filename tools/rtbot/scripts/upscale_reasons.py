"""2026-12-12 (the interface must not show a bare failure but the cause it detected): the settings panel says why super resolution does not run.

A start of this checkout's own instance, a picture of the settings panel's 性能 tab in each:
  off      every DLL there, DLSS chosen and switched off (KKSRT_STREAMLINE=0): FSR in its place, the reason on the card
  nofsr    amd_fidelityfx_upscaler_dx12.dll taken away, FSR chosen (what the user's game had)
  nodlss   sl.common.dll taken away, DLSS chosen
  studio   every DLL there, DLSS chosen in the studio, where it is paused (2026-12-13): FSR in its place
  dlss     every DLL there, DLSS chosen in the main game: no reason, DLSS runs

The DLL is renamed in the instance's own plugin folder (a copy, never the test copy's) and put back afterwards, whatever
happens. Instances only: KKSBOT_INSTANCE=1.

    python tools/rtbot/scripts/upscale_reasons.py [--install] [--cases off,nofsr,nodlss]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, BotError, Session, bot_kwargs  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
# case: the DLL taken away, the upscaler chosen, words the interface's reason must carry
CASES = {
    'off': (None, 'Dlss', ('KKSRT_STREAMLINE=0',)),
    'nofsr': ('amd_fidelityfx_upscaler_dx12.dll', 'Fsr', ('缺少文件', 'amd_fidelityfx_upscaler_dx12.dll')),
    'nodlss': ('sl.common.dll', 'Dlss', ('缺少文件', 'sl.common.dll')),
    'studio': (None, 'Dlss', ('Studio 里 DLSS 暂停', 'FSR running')),
    'dlss': (None, 'Dlss', ('DLSS running',)),
}


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def run(case, install):
    dll, choice, words = CASES[case]
    os.environ.pop('KKSRT_STREAMLINE', None)  # as the player's game has it
    if case == 'off':
        os.environ['KKSRT_STREAMLINE'] = '0'
    session = Session(idle=600, install=install, upscale=choice, studio=case == 'studio', load='light')
    instance = getattr(session, 'instance', None)
    if not instance:
        raise SystemExit('只能在实例里跑：先设 KKSBOT_INSTANCE=1')
    away = None
    if dll:
        path = os.path.join(instance, 'BepInEx', 'plugins', 'KKS_RTBridge', dll)
        away = path + '.away'
        if os.path.exists(path):
            os.replace(path, away)
    try:
        session.start()
        try:
            with Bot(session=session, name='upscale_reasons', caps=['config'], **bot_kwargs()) as bot:
                bot.set('Performance', 'Super resolution', choice)
                bot.set('Performance', 'Super resolution quality', 'Quality')
                if case == 'studio':
                    bot.studio_scene('ill_ss_sample_00.png', settle=6)
                else:
                    bot.scene('why_' + case, member=[(CARD, 1)], settle=6, map=1, mapmatch='MinsyukuOutside',
                              spawn='1.61,0,-62.27', door='19|18', cycle='Daytime')
                print(bot.shots('why_' + case, shots='default', portraits='', debugshot='*', debugviews='1', panel='ui:performance'))
        finally:
            session.close()
    finally:
        if away and os.path.exists(away):
            os.replace(away, away[:-len('.away')])
    text = open(os.path.join(session.folder, 'game.log'), encoding='utf-8', errors='replace').read()
    lines = [m.group(0)[:700] for m in re.finditer(r'[^\n]*(?:超分自检|self-check|cannot run now|upscales instead|(?:DLSS|FSR) running)[^\n]*', text)]
    print('== %s（拿走 %s，选 %s）：%s' % (case, dll or '无', choice, session.folder))
    for line in lines:
        print('   ' + line)
    missing = [w for w in words if not any(w in line for line in lines)]
    print('   结果：%s' % ('通过' if lines and not missing else '没有看到 ' + '、'.join(missing or ['任何原因行'])))
    return not missing and bool(lines)


def main():
    ok = True
    for n, case in enumerate(arg('--cases', 'off,nofsr,nodlss').split(',')):
        try:
            ok = run(case, '--install' in sys.argv and n == 0) and ok
        except BotError as e:
            print('%s 中断：%s' % (case, e))
            ok = False
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
