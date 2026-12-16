"""The creator tools (2026-11-12, managed/Creator, docs/创作者工具.md) checked in the studio, the main game and the character maker.

A part is picked at a point of the screen as an Alt-click there would ([Creator] Pick at screen point (test)), the panel and the
outline saved as a screenshot ([Creator] Screenshot with the panel (test): the bot's own pictures leave the interface out), a
change made as the panel makes it ([Creator] Edit the selection (test)), the screenshot again; then each highlight view.
  studio: the pick selects its object in the workspace; a part chosen from the workspace's list; the edit saved with the scene
          (bot.studio_save), the saved scene loaded again: the edit must come back from the scene file
  main:   colour + smoothness, then the class; the bot's own picture after the edit with the outline off (before / after)
  maker:  a new woman in the maker (bot command maker): pick, colour, written into her card (intocard)
The edits are test edits (never in the global file) and reset at the end. The panel's content is in the log ("Creator:" lines).

    python tools/rtbot/scripts/creator_check.py [--install] [--fast] [--only studio|main|maker] [--card <path>] [--scene <studio scene>]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

GAME = kks_paths.game()
CARD = os.path.join(GAME, r'UserData\chara\female\2026-10新增', '[carrotgeball] 祀 v1.2.png')
VIEWS = ['NotTakenOver', 'Emitters', 'SeeThrough', 'BlocksLight', 'ByClass']
# points tried in turn (x, y from the top left) until one hits a material the material system handles
POINTS = ['0.5,0.42', '0.5,0.55', '0.48,0.36', '0.52,0.62', '0.5,0.25', '0.45,0.5', '0.55,0.45', '0.4,0.4', '0.6,0.4', '0.5,0.7']
# the maker's camera draws right of its menus (its view from x = 624 of 1920): the new woman stands at about x 0.66
MAKER_POINTS = ['0.66,0.55', '0.66,0.22', '0.68,0.88', '0.64,0.45']


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def _safe(text):
    enc = sys.stdout.encoding or 'utf-8'
    return text.encode(enc, errors='replace').decode(enc, errors='replace')


class Log:
    """The game's live log, read from where the last read stopped."""

    def __init__(self):
        self.path = os.path.join(GAME, 'output_log.txt')
        self.at = os.path.getsize(self.path) if os.path.exists(self.path) else 0

    def new(self):
        if not os.path.exists(self.path):
            return []
        with open(self.path, 'rb') as f:
            f.seek(self.at)
            data = f.read()
        self.at += len(data)
        return data.decode('utf-8', errors='replace').splitlines()


def creator_lines(lines):
    return [l[l.index('Creator:'):] for l in lines if 'Creator:' in l]


def wait_for(log, word, seconds):
    got = []
    end = time.time() + seconds
    while time.time() < end:
        got += creator_lines(log.new())
        if any(word in l for l in got):
            break
        time.sleep(0.5)
    return got


class Run:
    def __init__(self, bot, session, tag, report, pictures):
        self.bot, self.session, self.tag, self.report, self.pictures = bot, session, tag, report, pictures
        self.log = Log()

    def note(self, lines, keep=None):
        for l in lines:
            if keep is None or any(k in l for k in keep):
                self.report.append('  ' + l)

    def capture(self, name):
        path = os.path.join(self.session.folder, '%s_%s.png' % (self.tag, name))
        self.bot.set('Creator', 'Screenshot with the panel (test)', path)
        got = wait_for(self.log, 'screenshot with the panel saved', 30)
        ok = os.path.exists(path)
        self.report.append('%s %s: %s' % (self.tag, name, 'saved' if ok else 'NOT SAVED'))
        if ok:
            self.pictures.append(os.path.basename(path))
        return got

    def shot(self, name, **keys):
        """The bot's own picture (no interface), the outline off so it does not cover the part."""
        self.bot.set('Creator', 'Outline the selection', 'false')
        self.pictures.extend(self.bot.shots('%s_%s' % (self.tag, name), **keys)['pictures'][:1])
        self.bot.set('Creator', 'Outline the selection', 'true')

    def pick_handled(self, points=None):
        """Picks at the points in turn; the first whose material the material system handles stays selected."""
        self.bot.set('Creator', 'Pick at screen point (test)', '-')  # a setting acts when its value changes
        for point in points or POINTS:
            self.bot.set('Creator', 'Pick at screen point (test)', point)
            got = wait_for(self.log, '材质系统', 8)
            self.note(got, ['pick', 'hit 1', '部件', '材质:', '现在的着色器', '接管路线', '没接管', '材质类别', '光线里', '材质系统', 'workspace'])
            # the maker: not taken over there, but editable into the card
            handled = any('材质系统: 种类' in l or '角色编辑器里桥不接管' in l for l in got)
            self.report.append('%s pick at %s: %s' % (self.tag, point, 'editable' if handled else 'not editable'))
            if handled:
                return point
        return None

    def edit(self, text, wait_word='test edit', settle=3):
        self.bot.set('Creator', 'Edit the selection (test)', '-')
        self.bot.set('Creator', 'Edit the selection (test)', text)
        got = wait_for(self.log, wait_word, 10)
        time.sleep(settle)  # the rule set rebuilt and applied, the panel described again
        got += creator_lines(self.log.new())
        self.note(got, ['test edit', 'edits as rules', 'written', 'workspace', 'chosen'])
        return got

    def views(self):
        for view in VIEWS:
            self.bot.set('Creator', 'Highlight view', view)
            time.sleep(2.5)
            self.note(creator_lines(self.log.new()), ['highlight view'])
            self.capture('view_' + view)
        self.bot.set('Creator', 'Highlight view', 'Off')

    def reset(self):
        self.bot.set('Creator', 'Edit the selection (test)', '-')
        self.bot.set('Creator', 'Edit the selection (test)', 'reset')
        time.sleep(2)
        self.note(creator_lines(self.log.new()), ['edits as rules'])


def studio(report, pictures):
    session = Session(idle=900, install='--install' in sys.argv, studio=True, fast='--fast' in sys.argv).start()
    try:
        with Bot(session=session, name='creator_check', caps=['config']) as bot:
            r = Run(bot, session, 'studio', report, pictures)
            report.append('studio scene: %s' % bot.studio_scene(arg('--scene', 'ill_ss_sample_00.png'), settle=20))
            shot = dict(shots='default', portraits='', holdeye=1, steady=10)
            r.pictures += bot.shots('studio_before', **shot)['pictures'][:1]
            r.log.new()
            point = r.pick_handled()
            r.capture('panel_picked')
            if point:
                # the workspace's list: its first part chosen as clicking it in the panel does
                r.edit('workspace=0', wait_word='chosen from the workspace', settle=1)
                r.capture('panel_workspace_part')
                r.bot.set('Creator', 'Pick at screen point (test)', '-')
                r.bot.set('Creator', 'Pick at screen point (test)', point)  # back to the picked part
                wait_for(r.log, '材质系统', 8)
                r.edit('color=0.15,0.35,1; smoothness=0.9')
                r.capture('panel_edited')
                r.shot('after_edit', **shot)
                # saved with the scene, the scene loaded again: the edit comes back from the file
                saved = bot.studio_save().get('file')
                report.append('studio scene saved: %s' % saved)
                bot.studio_scene(saved, settle=20)
                got = wait_for(r.log, 'studio scene load', 20)
                r.note(got, ['studio scene'])
                time.sleep(3)
                r.shot('reloaded', **shot)
                r.bot.set('Creator', 'Pick at screen point (test)', '-')
                r.bot.set('Creator', 'Pick at screen point (test)', point)
                wait_for(r.log, '材质系统', 8)
                time.sleep(1)
                r.note(creator_lines(r.log.new()), ['edited'])
                r.capture('panel_reloaded')
            r.views()
            r.reset()
    finally:
        session.close()
    report.append('studio session: %s' % session.folder)
    return session.folder


def main_game(report, pictures, maker):
    session = Session(idle=900, install='--install' in sys.argv, fast='--fast' in sys.argv).start()
    try:
        with Bot(session=session, name='creator_check', caps=['config']) as bot:
            if maker != 'only':
                r = Run(bot, session, 'main', report, pictures)
                bot.scene('creator', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(arg('--card', CARD), 1)], settle=6)
                shot = dict(shots='group', groupviews='front', portraits='0', steady=10)
                r.pictures += bot.shots('main_before', **shot)['pictures'][:1]
                r.log.new()
                if r.pick_handled():
                    r.capture('panel_picked')
                    r.edit('color=1,0.12,0.12; smoothness=0.92')
                    r.capture('panel_edited')
                    r.shot('after_edit', **shot)
                    r.edit('class=metal')
                    r.capture('panel_class')
                r.views()
                r.reset()
            if maker:
                if maker != 'only':
                    bot.leave()
                m = Run(bot, session, 'maker', report, pictures)
                report.append('maker: %s' % bot.call('maker', settle=20))
                shot = dict(shots='default', portraits='', holdeye=1, steady=8)
                m.pictures += bot.shots('maker_before', **shot)['pictures'][:1]
                m.log.new()
                if m.pick_handled(MAKER_POINTS):
                    m.capture('panel_picked')
                    m.edit('color=0.2,0.8,0.3; smoothness=0.85')
                    m.capture('panel_edited')
                    m.shot('after_edit', **shot)
                    m.edit('intocard', wait_word="test edit 'intocard'", settle=2)
                    m.capture('panel_in_card')
                m.reset()
    finally:
        session.close()
    report.append('main session: %s' % session.folder)
    return session.folder


def main():
    only = arg('--only', '')
    report, folders = [], []
    if only in ('', 'studio'):
        pictures = []
        try:
            folders.append(('studio', studio(report, pictures), pictures))
        except Exception as e:
            report.append('studio FAILED: %s' % e)
    if only in ('', 'main', 'maker'):
        pictures = []
        try:
            folders.append(('main', main_game(report, pictures, 'only' if only == 'maker' else only != 'main'), pictures))
        except Exception as e:
            report.append('main / maker FAILED: %s' % e)
    for tag, folder, pictures in folders:
        paths = [os.path.join(folder, p) for p in pictures if os.path.exists(os.path.join(folder, p))]
        if paths:
            sheet(paths, os.path.join(folder, '_creator_%s.png' % tag), columns=3, width=960)
    for line in report:
        print(_safe(line))


if __name__ == '__main__':
    main()
