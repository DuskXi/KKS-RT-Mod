"""新流程白天街景的地上阴影是不是"拍得太早、还没准备好"：新旧流程各一局，进场景后照常拍一张（固定机位），等 60 秒再拍一张；
比四张图两两之间的差，看新流程等过之后是否和旧流程对上。"""
import os
import sys
import time

KKSR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
sys.stdout.reconfigure(encoding='utf-8')
import parity  # noqa: E402
import reference  # noqa: E402
from kksbot import Bot, Session  # noqa: E402
from reference import request  # noqa: E402

HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
pics = {}
for arm in ('0', '1'):
    os.environ['KKSR_LIB'] = arm
    s = Session(load='light', idle=300, fast=True).start()
    with Bot(session=s, caps=['config'], name='lib_shadow_wait') as b:
        b.scene('a_day', member=reference._members(2), settle=12, staybefore=4, **reference.MINSHUKU)
        request(s.folder, 'stage', HOLD)
        for when in ('at_once', 'after_60s'):
            if when == 'after_60s':
                time.sleep(60)
            shot = b.shots('a_day_' + when, shots='group', groupviews='', portraits='', pershot=0)
            p = [x for x in shot.get('pictures', []) if x.endswith('_front.png')][0]
            pics[(arm, when)] = os.path.join(s.folder, p)
    s.close()
m = lambda a, b: parity.picture_diff(pics[a], pics[b])['mean']  # noqa: E731
print('旧流程：马上 / 60 秒后 %.2f' % m(('0', 'at_once'), ('0', 'after_60s')))
print('新流程：马上 / 60 秒后 %.2f' % m(('1', 'at_once'), ('1', 'after_60s')))
print('新对旧，马上拍 %.2f；60 秒后 %.2f；新的 60 秒后对旧的马上 %.2f' % (m(('1', 'at_once'), ('0', 'at_once')), m(('1', 'after_60s'), ('0', 'after_60s')), m(('1', 'after_60s'), ('0', 'at_once'))))
print(pics)
