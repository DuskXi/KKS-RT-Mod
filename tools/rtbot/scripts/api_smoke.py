"""The bot API's own check (0.7.0): one session, scripts saying hello with different declarations, the refusals that must
happen (H through the core class, H keys at the game, settings without the capability), one ordinary job run through it.

    python tools/rtbot/scripts/api_smoke.py
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, BotError, Session  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
OTHER = kks_paths.card(r'飛霄v1.1(patreon).png')


def expect_refusal(what, fn):
    try:
        fn()
    except BotError as e:
        print('refused, as it must be:', what, '-', e)
        return True
    print('NOT REFUSED:', what)
    return False


def main():
    session = Session(idle=300, install='--install' in sys.argv).start()
    ok = True
    try:
        with Bot(session=session, name='plain') as bot:
            print('ping', bot.ping())
            ok &= expect_refusal('an H job through the core class', lambda: bot.job_text('name=x\nmode=freeh\nshots=default'))
            ok &= expect_refusal('an H key sent to the game without the h module', lambda: bot.call('job', text='name=x\nmode=action\nnude=1'))
            ok &= expect_refusal('a setting without the config capability', lambda: bot.set('Unified lighting', 'Hair strands in depth', 'false'))
            ok &= expect_refusal('a fluid command without the h module', lambda: bot.call('fluid_set', section='Liquid', key='Test emitter', value='true'))
        with Bot(session=session, caps=['config'], name='configured') as bot:
            ok &= expect_refusal('a body-fluid setting through the core set', lambda: bot.set('Liquid', 'Test emitter', 'true'))
            print('set', bot.set('Unified lighting', 'Hair strands in depth', 'false'))
            result = bot.job('api_smoke', mode='action', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARD, 1)],
                             shots='group', groupviews='front', portraits='', settle=6, pershot=3, staybefore=4)
            print('job', result)
            ok &= bool(result.get('ran')) and len(result.get('pictures', [])) > 0
            # 0.7.0: a kept scene shot twice with a setting changed between (no reload)
            import time
            t = time.time()
            print('scene', bot.scene('smoke_scene', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARD, 1)], settle=6,
                                     staybefore=4), '%.0f s' % (time.time() - t))
            ok &= expect_refusal('a scene key in shots', lambda: bot.shots('x', map=5))
            t = time.time()
            a = bot.shots('smoke_on', shots='group', groupviews='front', portraits='')
            print('shots', a, '%.0f s' % (time.time() - t))
            bot.set('Unified lighting', 'Hair strands in depth', 'true')
            t = time.time()
            b = bot.shots('smoke_off', shots='group', groupviews='front', portraits='')
            print('shots again', b, '%.0f s' % (time.time() - t))
            ok &= len(a.get('pictures', [])) > 0 and len(b.get('pictures', [])) > 0
            # the same view again: written asynchronously (the first shot of the session went the old way) - the same picture
            bot.set('Unified lighting', 'Hair strands in depth', 'false')
            t = time.time()
            c = bot.shots('smoke_on_async', shots='group', groupviews='front', portraits='', steady=20)
            print('shots async + steady', c, '%.0f s' % (time.time() - t))
            from kksbot.sheets import compare
            r = compare(os.path.join(bot.folder, a['pictures'][0]), os.path.join(bot.folder, c['pictures'][0]),
                        os.path.join(bot.folder, 'smoke_sync_vs_async.png'))
            print('same view, seconds apart: mean %.2f p99 %.1f, settings apart %s' % (r['mean'], r['p99'], r['settings']))
            # she breathes and sways between them (3 - 9 seen); a picture upside down differs by far more (30 and up)
            ok &= r['mean'] < 15.0 and not r['settings']
            # framing by region: the left breast's region filling half the picture's height, whatever the card
            d = bot.shots('smoke_fit', shots='bodyonly', bodyviews='cf_s_bust02_L@fit0.5@-30@15|cf_j_spine01@fit0.6@0@10', portraits='')
            print('fitted body views', d)
            ok &= len(d.get('pictures', [])) >= 2
            # the generic commands: a game list by name, a type set and put back, a texture and a mesh region exported
            nips = bot.list_entries('mt_nip')
            print('mt_nip:', len(nips), 'entries, e.g.', nips[:3])
            if nips:
                print('chara_type', bot.chara_type('mt_nip', nips[-1]['name']))
            print('export_texture', bot.export_texture('_MainTex'))
            print('export_mesh', bot.export_mesh('b'))
            ok &= len(nips) > 0
            # the kept scene changed in place: another outfit, another time of day, another person - each shot after it
            ok &= expect_refusal('a member who is not there', lambda: bot.member(5, OTHER))
            t = time.time()
            print('outfit', bot.outfit(0), '%.0f s' % (time.time() - t))
            e = bot.shots('smoke_plain', shots='group', groupviews='front', portraits='', steady=10)
            t = time.time()
            print('cycle', bot.cycle('Night'), '%.0f s' % (time.time() - t))
            f = bot.shots('smoke_night', shots='group', groupviews='front', portraits='', steady=20)
            # this card's swimsuit is empty: she would stand naked - the core class must say so (nude is H)
            ok &= expect_refusal('a card whose outfit leaves her naked', lambda: bot.member(0, OTHER, outfit=1))
            t = time.time()
            print('outfit', bot.outfit(4), '%.0f s' % (time.time() - t))
            g = bot.shots('smoke_other', shots='group', groupviews='front', portraits='', steady=10)
            t = time.time()
            print('cycle', bot.cycle('Daytime'), '%.0f s' % (time.time() - t))
            h = bot.shots('smoke_day_again', shots='group', groupviews='front', portraits='', steady=20)
            ok &= all(len(x.get('pictures', [])) > 0 for x in (e, f, g, h))
            from kksbot.sheets import sheet
            sheet([os.path.join(bot.folder, x['pictures'][0]) for x in (c, e, f, g, h)], os.path.join(bot.folder, 'smoke_changes.png'),
                  columns=5, width=400)
            bot.leave()
    finally:
        session.close()
    # automatic pass / fail: every 4K picture of the session healthy; the outfit, the night and the other card each show
    from kksbot.checks import Checks
    ck = Checks(session.folder)
    for p in sorted(os.listdir(session.folder)):
        if p.endswith('.png') and not p.startswith('_') and 'smoke_' in p and '_vs_' not in p and p != 'smoke_changes.png':
            ck.picture(p)
    # (another person at night: a dim figure in a dim picture, mean ~10 of 255 - a smaller difference shows it)
    for x, y, least in (('smoke_on_async_front.png', 'smoke_plain_front.png', 2.0), ('smoke_plain_front.png', 'smoke_night_front.png', 2.0),
                        ('smoke_night_front.png', 'smoke_other_front.png', 0.3), ('smoke_other_front.png', 'smoke_day_again_front.png', 2.0)):
        if os.path.exists(os.path.join(session.folder, y)):
            ck.differs(x, y, mean=least)
    ok &= ck.report(quiet_passed=True)
    print('API smoke test', 'passed' if ok else 'FAILED', '-', session.folder)
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
