"""The watchdog against a hung game (2026-11-12, hang detection; docs/bot/卡死检测.md). A session (fast mode) whose bot is told
to freeze its main thread for 300 s (test_freeze, testing only): run_jobs.ps1 must end the game about 180 s later (no heartbeat),
write hung.json, keep the game's log, and let the render lock go; kksbot must raise a BotError naming the reason at once.

    python tools/rtbot/scripts/watchdog_check.py [--install] [--seconds 300]

Exit code 0 when every check passed.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, BotError, Session  # noqa: E402

LOCK = kks_paths.state(r'.rtbot_run.lock')


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def lock_free():
    try:
        fd = os.open(LOCK, os.O_RDWR)
    except OSError:
        return False
    os.close(fd)
    return True


def main():
    seconds = int(arg('--seconds', '300'))
    session = Session(idle=600, install='--install' in sys.argv, fast=True, native=True).start()
    results, error, took = [], None, None
    try:
        with Bot(session=session, name='watchdog_check', caps=['config']) as bot:
            start = time.time()
            try:
                bot.call('test_freeze', seconds=seconds)
            except BotError as e:
                error, took = str(e), time.time() - start
    except BotError as e:  # the bye after the game is gone
        error = error or str(e)
    finally:
        session.close()
    after_close = time.time()
    print('BotError after %s s: %s' % (None if took is None else round(took), error))
    hung_path = os.path.join(session.folder, 'hung.json')
    hung = None
    if os.path.exists(hung_path):
        with open(hung_path, encoding='utf-8-sig') as f:
            hung = json.load(f)
    results.append(('BotError raised', error is not None, error))
    results.append(('the reason in it', error is not None and 'watchdog' in error, error))
    results.append(('within 240 s of the freeze', took is not None and took <= 240, took and round(took)))
    results.append(('hung.json written', hung is not None, hung and hung.get('reason')))
    results.append(('last command named', bool(hung and (hung.get('lastCommand') or {}).get('command') == 'test_freeze'),
                    hung and hung.get('lastCommand')))
    results.append(('game log kept', os.path.exists(os.path.join(session.folder, 'game_hung.log')), None))
    # the lock is held by the launcher's process: its end is the lock let go (another run may take it the next second)
    ended = session._launcher is not None and session._launcher.poll() is not None
    with open(os.path.join(session.folder, 'launcher.log'), encoding='utf-8', errors='replace') as f:
        launcher = f.read()
    results.append(('launcher ended (lock let go)', ended, 'lock free now' if lock_free() else 'lock taken (by the next run?)'))
    results.append(('watchdog line in launcher.log', 'WATCHDOG' in launcher,
                    next((l for l in launcher.splitlines() if 'WATCHDOG' in l), None)))
    del after_close
    print(session.folder)
    ok = True
    for name, passed, detail in results:
        ok &= bool(passed)
        print('%-4s %-28s %s' % ('ok' if passed else 'FAIL', name, '' if detail is None else str(detail)[:160]))
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
