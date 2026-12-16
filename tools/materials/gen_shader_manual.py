"""Writes docs/materials/着色器参数手册.md: every shader global property the bridge sets (Shader.SetGlobal* in managed/),
with the config entries its value is read from, where it is set, and what the shaders say of it (the comment on its
declaration in unity/KKSUnified and native/); and the material properties the KKSUnified shaders declare.

    python tools/materials/gen_shader_manual.py

Run it again after adding a global or a property; the file says which commit it was made from. Release prep 2026-11-10
(docs/release/发布计划.md §5).
"""

import collections
import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
MANAGED = os.path.join(ROOT, 'managed')
SHADERS = os.path.join(ROOT, 'unity', 'KKSUnified', 'Assets', 'KKSUnified', 'Shaders')
OUT = os.path.join(ROOT, 'docs', 'materials', '着色器参数手册.md')

LEFT_OUT = re.compile(r'[\\/](Liquid[\\/]|HLiquids\.cs$|BodyFluids\.cs$|SceneExport\.cs$)')


def read(path):
    with open(path, encoding='utf-8', errors='replace') as f:
        return f.read()


def cs_files():
    for base, _, names in os.walk(MANAGED):
        for n in names:
            if n.endswith('.cs'):
                yield os.path.join(base, n)


def shader_files():
    for base, _, names in os.walk(SHADERS):
        for n in names:
            if n.endswith(('.cginc', '.shader', '.hlsl')):
                yield os.path.join(base, n)


def rel(path):
    return os.path.relpath(path, ROOT).replace('\\', '/')


ID_DECL = re.compile(r'(\w+)\s*=\s*Shader\.PropertyToID\(\s*"(_[A-Za-z0-9_]+)"\s*\)')
SET_GLOBAL = re.compile(r'Shader\.SetGlobal(Float|Vector|Color|Int|Texture|Matrix|Buffer|FloatArray|VectorArray)\(\s*("(_[A-Za-z0-9_]+)"|([A-Za-z_][\w.]*))\s*,(.*)')
BIND = re.compile(r'(\w+)\s*=\s*(?:\w+\.)?[Cc]onfig\.Bind\(\s*("([^"]*)"|(\w+))\s*,\s*"([^"]*)"')
SECTION_CONST = re.compile(r'const\s+string\s+Section\s*=\s*"([^"]*)"')
ENTRY_USE = re.compile(r'\b(_?[A-Za-z]\w*)\.Value\b')


def collect_ids():
    ids = {}
    for path in cs_files():
        for m in ID_DECL.finditer(read(path)):
            ids[m.group(1)] = m.group(2)
    return ids


def collect_binds():
    """field name -> (section, key), per file and over all files (fields are private: the file's own first)"""
    per_file, every = {}, {}
    for path in cs_files():
        text = read(path)
        const = SECTION_CONST.search(text)
        own = {}
        for m in BIND.finditer(text):
            section = m.group(3) if m.group(3) is not None else (const.group(1) if const and m.group(4) == 'Section' else m.group(4))
            own[m.group(1)] = (section, m.group(5))
        per_file[path] = own
        for k, v in own.items():
            every.setdefault(k, v)
    return per_file, every


def collect_sets(ids, binds_per_file, binds_all):
    sets = collections.OrderedDict()
    for path in sorted(cs_files()):
        lines = read(path).split('\n')
        for i, line in enumerate(lines):
            m = SET_GLOBAL.search(line)
            if not m:
                continue
            name = m.group(3) or ids.get(m.group(4).split('.')[-1])
            if not name:
                continue
            # the statement may run over a few lines: read on until its ';'
            stmt = m.group(5)
            j = i
            while ';' not in stmt and j + 1 < len(lines) and j - i < 4:
                j += 1
                stmt += ' ' + lines[j].strip()
            comment = ''
            c = re.search(r'//\s*(.*)$', stmt)
            if c:
                comment = c.group(1).strip()
                stmt = stmt[:c.start()]
            entries = []
            for e in ENTRY_USE.findall(stmt):
                key = binds_per_file[path].get(e) or binds_all.get(e)
                if key and key not in entries:
                    entries.append(key)
            row = sets.setdefault(name, {'kind': m.group(1), 'where': [], 'entries': [], 'comments': [], 'liquid': True})
            row['where'].append(rel(path) + ':' + str(i + 1))
            row['liquid'] = row['liquid'] and bool(LEFT_OUT.search(path))
            for k in entries:
                if k not in row['entries']:
                    row['entries'].append(k)
            if comment and comment not in row['comments']:
                row['comments'].append(comment)
    return sets


UNIFORM = re.compile(r'^\s*(?:uniform\s+)?(float[234]?(?:x[234])?|half[234]?|int|uint|sampler2D|Texture2D(?:<[^>]*>)?|StructuredBuffer<[^>]*>)\s+(_KKSU_[A-Za-z0-9_]+)\s*(?:\[[^\]]*\])?\s*;\s*(?://\s*(.*))?$')


def collect_uniforms():
    found = {}
    for path in sorted(shader_files()):
        lines = read(path).split('\n')
        for i, line in enumerate(lines):
            m = UNIFORM.match(line)
            if not m:
                continue
            comment = (m.group(3) or '').strip()
            # a comment on the lines just above, when none on the line
            if not comment:
                k = i - 1
                above = []
                while k >= 0 and lines[k].strip().startswith('//') and len(above) < 3:
                    above.insert(0, lines[k].strip()[2:].strip())
                    k -= 1
                comment = ' '.join(above)
            prev = found.get(m.group(2))
            if prev is None or (not prev[2] and comment):
                found[m.group(2)] = (m.group(1), rel(path) + ':' + str(i + 1), comment)
    return found


PROPERTY = re.compile(r'^\s*(?:\[[^\]]*\]\s*)*(_[A-Za-z0-9_]+)\s*\(\s*"([^"]*)"\s*,\s*([A-Za-z]+(?:\s*\([^)]*\))?)\s*\)\s*=\s*(.*?)\s*$')


def collect_properties():
    """shader name -> [(property, label, type, default)] for the KKSUnified .shader files"""
    shaders = collections.OrderedDict()
    for path in sorted(shader_files()):
        if not path.endswith('.shader'):
            continue
        text = read(path)
        name = re.search(r'Shader\s+"([^"]+)"', text)
        block = re.search(r'Properties\s*\{(.*?)\n\s*\}', text, re.S)
        if not name or not block:
            continue
        props = []
        for line in block.group(1).split('\n'):
            m = PROPERTY.match(line)
            if m:
                props.append((m.group(1), m.group(2), re.sub(r'\s+', '', m.group(3)), m.group(4)))
        shaders[name.group(1)] = (rel(path), props)
    return shaders


def cell(text):
    return (text or '').replace('|', '\\|').replace('\n', ' ')


def main():
    ids = collect_ids()
    per_file, every = collect_binds()
    sets = collect_sets(ids, per_file, every)
    uniforms = collect_uniforms()
    props = collect_properties()
    try:
        commit = subprocess.run(['git', 'rev-parse', '--short', 'HEAD'], cwd=ROOT, capture_output=True, text=True).stdout.strip()
    except OSError:
        commit = '?'

    out = []
    w = out.append
    w('# 着色器参数手册')
    w('')
    w('由 `tools/materials/gen_shader_manual.py` 从源码生成（提交 ' + commit + '），不要手改；加了全局量或属性后重新运行。')
    w('怎么用这些名字改画面而不重新编译：[着色器自定义](着色器自定义.md)。')
    w('')
    w('## 1. 全局量（桥每帧设置）')
    w('')
    w('桥在每帧、每台摄像机渲染前设置这些全局量。规则包的 `shaderGlobals:`（rules/1.2）和 C# 插件的 '
      '`MaterialSystem.SetShaderGlobal` 在桥之后设置，所以能盖过它们。')
    w('“配置项”是这个值从哪些 BepInEx 设置算出来的（只列在同一条语句里读到的）；改配置项是首选，规则包和插件用于按场景、按包分发。')
    w('标“液体”的只在开发版里有（发布版不编译液体模拟）。')
    w('')
    w('| 名字 | 类型 | 配置项 | 着色器里的说明 | 设置处 |')
    w('|---|---|---|---|---|')
    for name in sorted(sets, key=lambda n: n.lower()):
        r = sets[name]
        u = uniforms.get(name)
        typ = r['kind'].lower() + ('（' + u[0] + '）' if u and r['kind'] in ('Vector', 'Float') else '')
        entries = '<br>'.join('`[' + s + '] ' + k + '`' for s, k in r['entries'])
        doc = u[2] if u and u[2] else '; '.join(r['comments'])
        where = '<br>'.join(r['where'][:3]) + (' …' if len(r['where']) > 3 else '')
        w('| `' + name + '`' + ('（液体）' if r['liquid'] else '') + ' | ' + typ + ' | ' + cell(entries) + ' | ' + cell(doc) + ' | ' + where + ' |')
    w('')
    others = sorted(n for n in uniforms if n not in sets)
    w('## 2. 着色器读、但桥不每帧设置的全局量')
    w('')
    w('这些由别处设置（纹理交接、某些时刻才设一次），或是还没接上的预留量。用规则包设置它们时要清楚它们何时被桥改写。')
    w('')
    w('| 名字 | 类型 | 说明 | 声明处 |')
    w('|---|---|---|---|')
    for name in others:
        t, where, doc = uniforms[name]
        w('| `' + name + '` | ' + t + ' | ' + cell(doc) + ' | ' + where + ' |')
    w('')
    w('## 3. 统一着色器的材质属性')
    w('')
    w('每个材质自己的值（MaterialEditor 能改的那一层）。人物材质换成统一着色器时，同名属性的值随材质带过来。')
    w('')
    for shader, (path, plist) in props.items():
        w('### `' + shader + '`')
        w('')
        w(path + '，' + str(len(plist)) + ' 个属性')
        w('')
        w('| 属性 | 名称 | 类型 | 默认 |')
        w('|---|---|---|---|')
        for p, label, typ, default in plist:
            w('| `' + p + '` | ' + cell(label) + ' | ' + cell(typ) + ' | ' + cell(default) + ' |')
        w('')
    with open(OUT, 'w', encoding='utf-8', newline='\n') as f:
        f.write('\n'.join(out))
    print('wrote', rel(OUT) + ':', len(sets), 'globals set,', len(others), 'others,', len(props), 'shaders')


if __name__ == '__main__':
    sys.exit(main())
