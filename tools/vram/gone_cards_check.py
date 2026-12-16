"""显存线 2026-12-12：修法 F（[Performance] Release the cards of characters gone）对玩家操作和第三方插件有没有影响（要查的：
换装、复制服装、存档各试一次）。开关关 / 开各一局，同一串操作，逐项比对：
  1. 带两张卡进场景 → 回标题等 25 秒（开的那局这时已断开走掉的人物的卡片）→ 同两张卡再进一次；
  2. 换装：按主游戏给 NPC 换装的方式换四套；
  3. 存卡：两人各存一张再读回，比对每个插件的扩展数据；
  4. 捏人界面：读卡 → 复制服装（游戏自己的复制）→ 换到那一套 → 存卡读回。
两局的返回值应该一样；日志里的异常按内容计数，只在"开"那局多出来的要逐条看。

    python tools/vram/gone_cards_check.py
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import os
import re
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
sys.path.insert(0, _HERE)
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
SWITCH = ('Performance', 'Release the cards of characters gone')
MAP = dict(mapmatch='MinsyukuOutside', cycle='Daytime', spawn='1.61,0,-62.27', door='19|18')
VOLATILE = ('seconds', 'id', 'ok', 'frame', 'time')  # 每局本来就不同的返回字段


def clean(value):
    if isinstance(value, dict):
        return {k: clean(v) for k, v in value.items() if k not in VOLATILE}
    return [clean(v) for v in value] if isinstance(value, (list, tuple)) else value


def run(on):
    steps = []

    def step(name, command, **args):
        try:
            # 换装走 bot.outfit：它带着"这套衣服是空的"守卫
            done = bot.outfit(**args) if command == 'outfit' else bot.call(command, **args)
            steps.append((name, clean(done)))
        except Exception as e:
            steps.append((name, '失败：' + str(e)[:200]))

    session = Session(idle=900, instance=True, tier='fast', load='light').start()
    try:
        with Bot(session=session, name='gone_cards_' + ('on' if on else 'off'), caps=['config']) as bot:
            bot.set(*SWITCH, 'true' if on else 'false')
            members = [(CARDS[1], 4), (CARDS[3], 4)]
            for visit in (1, 2):
                bot.scene('gone_%d' % visit, member=members, settle=12, staybefore=2, **MAP)
                bot.wait(5)
                if visit == 1:
                    bot.leave()
                    bot.wait(25)
            for who in (0, 1):  # 一人一人换：一张卡的某套是空的时，另一张仍测得到
                for outfit in (0, 1, 2, 4):
                    step('第 %d 人换装 %d' % (who, outfit), 'outfit', outfit=outfit, who=who, gameway=1)
                    bot.wait(3)
            for who in (0, 1):
                step('存卡 %d' % who, 'savecard', who=who, file='saved_%d.png' % who)
            bot.leave()
            bot.wait(25)
            step('捏人界面', 'maker', settle=15)
            step('捏人读卡', 'makercard', card=CARDS[1])
            step('复制服装 0→1', 'makercopy', **{'from': 0, 'to': 1})
            step('捏人换装 2', 'makeroutfit', outfit=2)
            step('捏人存卡', 'savecard', file='saved_maker.png')
    finally:
        session.close()
    errors, cleared = {}, 0
    with open(os.path.join(session.folder, 'game.log'), encoding='utf-8', errors='replace') as f:
        for line in f:
            m = re.search(r'Cards of characters gone: (\d+) released', line)
            cleared += int(m.group(1)) if m else 0
            if 'Exception' in line:
                key = re.sub(r'0x[0-9a-fA-F]+|\d+', '#', line.strip())[:170]
                errors[key] = errors.get(key, 0) + 1
    return session.folder, steps, errors, cleared


def main():
    results = {}
    for on in (False, True):
        results[on] = run(on)
        print('%s：%s，断开 %d 个人物的卡片，异常 %d 次' % ('开' if on else '关', results[on][0], results[on][3], sum(results[on][2].values())), flush=True)
    off, new = results[False], results[True]
    for (name, a), (_, b) in zip(off[1], new[1]):
        same = a == b
        print('%-14s %s' % (name, '两局一致' if same else '不一致'))
        if not same or isinstance(a, str):
            print('    关 %s\n    开 %s' % (json.dumps(a, ensure_ascii=False)[:900], json.dumps(b, ensure_ascii=False)[:900]))
        if isinstance(b, dict) and 'live' in b:
            lost = [k for k in b['live'] if k not in b['back']]
            print('    扩展数据：存前 %d 个插件，读回 %d 个，读回少了 %s' % (len(b['live']), len(b['back']), lost or '无'))
        if isinstance(b, dict) and 'to_after' in b:
            print('    复制前 来源 %s 目标 %s；复制后 来源 %s 目标 %s' % (b['from_before'], b['to_before'], b['from_after'], b['to_after']))
    more = {k: (off[2].get(k, 0), n) for k, n in new[2].items() if n > off[2].get(k, 0)}
    print('只在"开"那局多出来的异常：%s' % ('无' if not more else ''))
    for k, (a, b) in sorted(more.items(), key=lambda x: x[1][0] - x[1][1]):
        print('  关 %d 次 / 开 %d 次  %s' % (a, b, k))


if __name__ == '__main__':
    main()
