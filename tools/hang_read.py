"""读挂死转储（BepInEx/KKS_RTBridge_dumps/hang_*，native/HangDump.h 写的），打印一页能直接下判断的报告。

    python tools/hang_read.py <hang_ 文件夹>            # 或者给 dumps 目录：读其中最新的一份
    python tools/hang_read.py <文件夹> --frames 40      # 多看几帧

报告内容：卡在哪一帧哪个 pass、那一帧的光线能碰到什么、最近的帧有什么变化、在途各帧 TLAS 里可疑的实例（没建过 /
建后被换掉的底层结构、缩放退化、坐标异常）、几何记录里越界的槽位。
"""
import argparse
import csv
import json
import math
import os
import re
import sys

FRAME_LABELS = [('meshes_sent', '送来网格'), ('instances', '实例'), ('scene_instances', '场景实例'), ('builds', '新建'), ('refits', '更新'),
                ('skinned', '蒙皮'), ('deferred_meshes', '推迟'), ('records', '记录'), ('garbage', '待回收')]
MAX_TEXTURE_SLOTS = 1 << 20


def rows(path):
    if not os.path.exists(path):
        return []
    with open(path, encoding='utf-8-sig', errors='replace', newline='') as f:
        return list(csv.DictReader(f))


def scale(r):
    """三个轴的长度；退化或非有限时返回 None"""
    m = [float(r['m%d%d' % (i, j)]) for i in range(3) for j in range(4)]
    if not all(math.isfinite(v) for v in m):
        return None
    return [math.sqrt(sum(m[i * 4 + j] ** 2 for i in range(3))) for j in range(3)]


def main():
    p = argparse.ArgumentParser(description='读挂死转储')
    p.add_argument('folder')
    p.add_argument('--frames', type=int, default=16)
    a = p.parse_args()
    folder = a.folder
    if not os.path.exists(os.path.join(folder, 'hang.txt')):
        found = sorted(d for d in os.listdir(folder) if d.startswith('hang_'))
        if not found:
            print('这里没有 hang_* 文件夹')
            return 1
        folder = os.path.join(folder, found[-1])
    print('== 转储：%s' % folder)
    text = open(os.path.join(folder, 'hang.txt'), encoding='utf-8', errors='replace').read()
    head = text.split('\ncommand list', 1)[0].strip()
    print(head)

    print('\n== 没做完的命令列表')
    hung = None
    for m in re.finditer(r'command list (\d+): (\d+) of (\d+) operations done( \(not begun\))?; the last mark before the unfinished one: (.*)', text):
        begun = m.group(4) is None
        print('  列表 %s：%s / %s 步，%s，最近的标记：%s' % (m.group(1), m.group(2), m.group(3), '卡在中途' if begun else '还没开始', m.group(5)))
        if begun and hung is None:
            hung = re.match(r'frame (\d+) (.*)', m.group(5))
    for line in text.splitlines():
        if line.startswith('  >>>'):
            print('  卡住的操作：' + line[5:].strip())
        if line.startswith('page fault'):
            print('  ' + line)

    frames = rows(os.path.join(folder, 'frames.csv'))
    if hung:
        print('\n== 结论：卡在第 %s 帧的 “%s”' % (hung.group(1), hung.group(2)))
        mine = next((f for f in frames if f['frame'] == hung.group(1)), None)
        if mine:
            what = '场景' if mine['scene'] == '1' else '没有场景（测试三角形）' if mine['triangle'] == '1' else '没有场景（只有徽标）'
            print('   这一帧的 TLAS：%s；' % what + '，'.join('%s %s' % (label, mine[key]) for key, label in FRAME_LABELS))

    print('\n== 最近 %d 帧（上旧下新）' % min(a.frames, len(frames)))
    for f in frames[-a.frames:]:
        mark = '>' if hung and f['frame'] == hung.group(1) else ' '
        print(' %s帧 %-6s %8s ms 前  CPU %7s ms  %s  ' % (mark, f['frame'], f['ms_before'], f['cpu_ms'],
              '场景  ' if f['scene'] == '1' else '三角形' if f['triangle'] == '1' else '空    ') +
              ' '.join('%s %s' % (label, f[key]) for key, label in FRAME_LABELS) + '  pass %d 个' % len([x for x in (f['passes'] or '').split('|') if x]))

    names = {r['mesh']: r for r in rows(os.path.join(folder, 'mesh_names.csv'))}
    meshes = {r['mesh']: r for r in rows(os.path.join(folder, 'meshes.csv'))}

    def name(i):
        r = names.get(i)
        return '%s %s' % (i, (r['name'] + (' [' + (r['shader'] or '-') + ']')) if r and r.get('name') else '（名字已不在）')

    for path in sorted(x for x in os.listdir(folder) if x.startswith('tlas_')):
        inst = rows(os.path.join(folder, path))
        bad = []
        for r in inst:
            s = scale(r)
            mesh = meshes.get(r['mesh'])
            why = []
            if s is None:
                why.append('变换不是有限数')
            elif min(s) < 1e-4 or max(s) > 1e4:
                why.append('缩放 %.3g..%.3g' % (min(s), max(s)))
            if any(abs(float(r[k])) > 1e5 for k in ('m03', 'm13', 'm23')):
                why.append('位置太远')
            if int(r['blas'], 16) == 0:
                why.append('没有底层结构')
            if mesh and int(mesh['blas'], 16) != int(r['blas'], 16):
                why.append('底层结构后来换过')
            if mesh and int(mesh['blas_made_frame']) > int(mesh['blas_built_frame']):
                why.append('底层结构没建')
            if why:
                bad.append((r, why))
        print('\n== %s：%d 个实例，可疑 %d 个' % (path, len(inst), len(bad)))
        for r, why in bad[:20]:
            print('   ' + name(r['mesh']) + '：' + '，'.join(why))
        recs = rows(os.path.join(folder, path.replace('tlas_', 'records_')))
        out = [r for r in recs for k in ('texture', 'colour_texture', 'lightmap', 'emission_texture', 'mesh_slot') if int(r[k]) >= MAX_TEXTURE_SLOTS or int(r[k]) < -1]
        beyond = [r for r in inst if r['mask'] != '0x2' and int(r['record']) >= len(recs)]
        print('   几何记录 %d 条，槽位越界 %d 条' % (len(recs), len(out)))
        if beyond:
            print('   !! %d 个实例指向这一帧没有写过的记录：着色器会读到帧槽里残留的旧记录（12-12 那次挂死就是这样）' % len(beyond))
            for r in rows(os.path.join(folder, path.replace('tlas_', 'stale_records_')))[:2]:
                print('      残留的 %s 号记录：网格槽 %s，贴图槽 %s，kind %s' % (r['n'], r['mesh_slot'], r['texture'], r['kind']))

    summary = os.path.join(folder, 'summary.json')
    if os.path.exists(summary):
        s = json.load(open(summary, encoding='utf-8-sig'))
        print('\n== 现场：%s，场景 %s，显卡 %s，超分 %s' % (s.get('time'), s.get('scene', {}).get('loaded'), s.get('machine', {}).get('gpu'),
              next((x['value'] for x in s.get('settingsChanged', []) if x['key'] == 'Super resolution'), '默认')))
        print('   改过的设置 %d 项（settings.json 是全部）' % len(s.get('settingsChanged', [])))
    else:
        print('\n== 没有 summary.json：游戏在插件补写之前就退出了，原生侧的部分仍然完整')
    return 0


if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8')
    sys.exit(main())
