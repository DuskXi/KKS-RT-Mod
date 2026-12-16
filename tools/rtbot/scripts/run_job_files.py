"""Runs job files (tools/rtbot/jobs, or paths) through the bot API in one session: the non-H counterpart of run_jobs.ps1,
with the audit and the script's declarations. A job file with H keys is refused here (H: kksbot.h.HBot, docs/bot_h).

    python tools/rtbot/scripts/run_job_files.py hair_shu hs01 hs02 --config
"""
import argparse
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, BotError, Session  # noqa: E402


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument('jobs', nargs='+', help='job file names in tools/rtbot/jobs, or paths')
    parser.add_argument('--config', action='store_true', help='the jobs change bridge settings (set= / sweep=): declare it')
    parser.add_argument('--folder', help='the session folder (default renders/<time>_session)')
    parser.add_argument('--install', action='store_true', help='install the checkout\'s built plugin and bot under the lock first')
    parser.add_argument('--native', action='store_true', help='2026-11-12: the native picture (the default, docs/bot/超分默认.md)')
    parser.add_argument('--dlss', action='store_true', help='2026-11-12: DLSS quality instead of native (docs/bot/超分默认.md)')
    args = parser.parse_args()
    session = Session(folder=args.folder, idle=300, install=args.install).start()
    failed = []
    try:
        with Bot(session=session, caps=['config'] if args.config else []) as bot:
            for name in args.jobs:
                started = time.time()
                try:
                    for result in bot.job_file(name):
                        print('%s: %s in %.0f s, %d pictures' % (name, 'ran' if result['ran'] else 'FAILED', time.time() - started,
                                                                len(result['pictures'])))
                        if not result['ran']:
                            failed.append(name)
                except BotError as e:
                    print(name, 'refused or failed:', e)
                    failed.append(name)
    finally:
        session.close()
    print('session', session.folder, '-', 'all ran' if not failed else 'failed: ' + ', '.join(failed))
    return 1 if failed else 0


if __name__ == '__main__':
    sys.exit(main())
