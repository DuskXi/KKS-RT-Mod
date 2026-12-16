"""kksbot: scripts for the KKS RT render bot (its scripted API, BotServer.cs).

    import sys; sys.path.insert(0, r'<checkout>\\tools\\rtbot')
    from kksbot import Bot
    with Bot() as bot:
        print(bot.ping())

Bot is everything that is not H (docs/bot). H lives apart: kksbot.h.HBot (docs/bot_h), never imported from here.
"""
from .core import Bot, job_text, split_jobs
from .session import BotError, Session, describe_upscale


def bot_kwargs(dirty='clean'):
    """2026-11-13: what a sweep asks of Bot's render-settings check (full-test 71d816a: Bot raises by default on a game left
    with a debug renderer, exposure or upscaler switch). 'clean': the polluted settings put back at hello (needs
    caps=['config']), then the sweep sets its own. It was 'warn' at first, on the idea that the sweeps set those switches
    themselves; but since ed9c980 the check does not look at what a sweep sets after hello, so 'warn' only ever let a game a
    killed run had polluted go ahead - exactly the accident 71d816a was made to stop (the review of 247b59b). Left out where
    this checkout's Bot has no dirty= yet, so the same script runs on both sides of that merge."""
    import inspect
    return {'dirty': dirty} if 'dirty' in inspect.signature(Bot.__init__).parameters else {}


__all__ = ['Bot', 'BotError', 'Session', 'bot_kwargs', 'job_text', 'split_jobs']
