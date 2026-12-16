"""新流程白天街景多出的阴影跟着哪一项走：每局一个实例、进同一场景、固定机位拍一张，四种流程：
  旧          KKSR_LIB=0
  新          KKSR_LIB=1
  新+标题     KKSR_LIB=1 KKSR_LIB_OPEN=0（启动照旧进标题，其余新）
  新+造人     KKSR_LIB=1 KKSR_LIB_NPC=1（游戏照旧造导游和店员）
报告每一种对"旧"的画面差，以及镜头前那块地面的亮度（旧流程 179，新流程 140）。"""
import os
import sys

KKSR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
sys.stdout.reconfigure(encoding='utf-8')
import numpy as np  # noqa: E402
from PIL import Image  # noqa: E402
import parity  # noqa: E402
import reference  # noqa: E402
from kksbot import Bot, Session  # noqa: E402
from reference import request  # noqa: E402

HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
ARMS = [('旧', {'KKSR_LIB': '0'}), ('新', {'KKSR_LIB': '1'}), ('新+标题', {'KKSR_LIB': '1', 'KKSR_LIB_OPEN': '0'}), ('新+造人', {'KKSR_LIB': '1', 'KKSR_LIB_NPC': '1'})]
pics = {}
for name, env in ARMS:
    for k in ('KKSR_LIB', 'KKSR_LIB_OPEN', 'KKSR_LIB_NPC'):
        os.environ.pop(k, None)
    os.environ.update(env)
    s = Session(load='light', idle=300, fast=True).start()
    with Bot(session=s, caps=['config'], name='lib_bisect') as b:
        b.scene('a_day', member=reference._members(2), settle=12, staybefore=4, **reference.MINSHUKU)
        request(s.folder, 'request', {'id': 'x', 'out': os.path.join(s.folder, 'probe_x'), 'sections': ['game']})
        request(s.folder, 'stage', HOLD)
        shot = b.shots('a_day', shots='group', groupviews='', portraits='', pershot=0)
        pics[name] = os.path.join(s.folder, [x for x in shot.get('pictures', []) if x.endswith('_front.png')][0])
    s.close()
    im = np.asarray(Image.open(pics[name]).convert('L')).astype(float)
    print('%s：镜头前地面亮度 %.0f，左边的人 %.0f；%s' % (name, im[1000:1075, 800:1100].mean(), im[450:650, 700:800].mean(), pics[name]), flush=True)
for name, _ in ARMS[1:]:
    print('%s 对 旧：画面差 %.2f' % (name, parity.picture_diff(pics[name], pics['旧'])['mean']))
