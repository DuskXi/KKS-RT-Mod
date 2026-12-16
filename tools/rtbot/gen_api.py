"""Writes the render bot's API reference from the code: the commands' [BotCommand] / [BotParam] marks in tools/rtbot/*.cs and
the Python classes' docstrings (kksbot.Bot, kksbot.h.HBot). The core module goes to docs/bot/API.md, the h module to
docs/bot_h/API.md (H strictly apart, 2026-11-04). Run it after changing a command:  python tools/rtbot/gen_api.py
"""
import glob
import inspect
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, HERE)


def _strings_and_names(text):
    """An attribute's argument list: positional string arguments and Name = "..." + "..." pairs."""
    positional, named = [], {}
    i, n = 0, len(text)
    current_name, parts = None, []

    def flush():
        nonlocal current_name, parts
        if parts:
            value = ''.join(parts)
            if current_name:
                named[current_name] = value
            else:
                positional.append(value)
        current_name, parts = None, []

    while i < n:
        c = text[i]
        if c == '"':
            j, buf = i + 1, []
            while text[j] != '"':
                if text[j] == '\\':
                    buf.append({'n': '\n', 't': '\t', '"': '"', '\\': '\\'}.get(text[j + 1], text[j + 1]))
                    j += 2
                    continue
                buf.append(text[j])
                j += 1
            parts.append(''.join(buf))
            i = j + 1
        elif c == ',':
            flush()
            i += 1
        elif c.isalpha():
            m = re.match(r'[A-Za-z_]\w*', text[i:])
            word = m.group(0)
            rest = text[i + len(word):].lstrip()
            if rest.startswith('=') and not rest.startswith('=='):
                current_name = word
            i += len(word)
        else:
            i += 1
    flush()
    return positional, named


def _attribute(text, start):
    """The argument text of the attribute whose '(' is at start, to its matching ')' (strings skipped)."""
    depth, i = 0, start
    while True:
        c = text[i]
        if c == '"':
            i += 1
            while text[i] != '"':
                i += 2 if text[i] == '\\' else 1
        elif c == '(':
            depth += 1
        elif c == ')':
            depth -= 1
            if depth == 0:
                return text[start + 1:i], i + 1
        i += 1


def commands():
    found = []
    for path in sorted(glob.glob(os.path.join(HERE, '*.cs'))):
        text = open(path, encoding='utf-8-sig').read()
        for m in re.finditer(r'\[BotCommand\(', text):
            args, end = _attribute(text, m.end() - 1)
            pos, named = _strings_and_names(args)
            command = {'name': pos[0], 'module': named.get('Module', 'core'), 'caps': named.get('Caps', ''),
                       'doc': named.get('Doc', ''), 'params': [], 'file': os.path.basename(path)}
            # the [BotParam(...)] marks right after it, one after another
            nxt = re.compile(r'\]\s*\[BotParam\(')
            at = end
            while True:
                p = nxt.match(text, at)
                if not p:
                    break
                pargs, at = _attribute(text, p.end() - 1)
                ppos, pnamed = _strings_and_names(pargs)
                command['params'].append({'name': ppos[0], 'type': ppos[1] if len(ppos) > 1 else '', 'default': pnamed.get('Default', ''),
                                          'unit': pnamed.get('Unit', ''), 'doc': pnamed.get('Doc', '')})
            found.append(command)
    return found


def _command_md(c):
    lines = ['### `%s`' % c['name'], '']
    if c['caps']:
        lines.append('需要的能力：`%s`' % c['caps'])
        lines.append('')
    lines.append(c['doc'])
    lines.append('')
    if c['params']:
        lines.append('| 参数 | 类型 | 默认 | 单位 | 说明 |')
        lines.append('|---|---|---|---|---|')
        for p in c['params']:
            lines.append('| `%s` | %s | %s | %s | %s |' % (p['name'], p['type'], ('`%s`' % p['default']) if p['default'] else '', p['unit'], p['doc']))
        lines.append('')
    return lines


def _python_md(cls, own_only):
    lines = ['## Python：`%s.%s`' % (cls.__module__, cls.__name__), '', inspect.cleandoc(cls.__doc__ or ''), '']
    for name, member in cls.__dict__.items() if own_only else inspect.getmembers(cls):
        if name.startswith('_') or not (inspect.isfunction(member) or isinstance(member, property)):
            continue
        if isinstance(member, property):
            sig, doc = '', member.__doc__
        else:
            sig, doc = str(inspect.signature(member)).replace('(self, ', '(').replace('(self)', '()'), member.__doc__
        lines.append('### `%s%s`' % (name, sig))
        lines.append('')
        lines.append(inspect.cleandoc(doc or ''))
        lines.append('')
    return lines


def main():
    from kksbot import Bot
    from kksbot.h import HBot
    all_commands = commands()
    head = ['<!-- 由 tools/rtbot/gen_api.py 从代码生成（命令的 [BotCommand] / [BotParam] 标注和 Python 文档字符串），不要手改 -->', '']
    core = head + ['# 渲染 bot API（非 H）', '',
                   '脚本写法、会话、审计见 [使用手册.md](使用手册.md)。H（彻底脱光、H 场景、体位、H 动作、抽插、射精和体液）不在这里，'
                   '在独立目录 docs/bot_h/，普通脚本不用看。', '']
    core += _python_md(Bot, own_only=False)
    from kksbot import sheets
    core += ['## Python：`kksbot.sheets`（比较和排图，不用游戏）', '', inspect.cleandoc(sheets.__doc__ or ''), '']
    for name, fn in inspect.getmembers(sheets, inspect.isfunction):
        if name.startswith('_') or fn.__module__ != sheets.__name__:
            continue
        core += ['### `%s%s`' % (name, inspect.signature(fn)), '', inspect.cleandoc(fn.__doc__ or ''), '']
    from kksbot import checks
    core += ['## Python：`kksbot.checks`（自动判定通过 / 不通过，不用游戏）', '', inspect.cleandoc(checks.__doc__ or ''), '']
    for name, fn in inspect.getmembers(checks, inspect.isfunction):
        if name.startswith('_') or fn.__module__ != checks.__name__:
            continue
        core += ['### `%s%s`' % (name, inspect.signature(fn)), '', inspect.cleandoc(fn.__doc__ or ''), '']
    for name, fn in inspect.getmembers(checks.Checks):
        if name.startswith('_') and name != '__init__' or not (inspect.isfunction(fn) or isinstance(fn, property)):
            continue
        sig = '' if isinstance(fn, property) else str(inspect.signature(fn))
        core += ['### `Checks%s%s`' % ('' if name == '__init__' else '.' + name, sig), '',
                 inspect.cleandoc((checks.Checks.__doc__ if name == '__init__' else fn.__doc__) or ''), '']
    # 2026-11-12: the look bench's metrics (scripts/look_bench.py, docs/bot/观感基准集.md)
    from kksbot import look
    core += ['## Python：`kksbot.look`（观感指标，不用游戏；观感基准集见 [观感基准集.md](观感基准集.md)）', '',
             inspect.cleandoc(look.__doc__ or ''), '']
    for name in look.PUBLIC:
        fn = getattr(look, name)
        core += ['### `%s%s`' % (name, inspect.signature(fn)), '', inspect.cleandoc(fn.__doc__ or ''), '']
    core += ['## 游戏里的命令（core 模块）', '', '脚本用 `bot.call(名字, 参数=...)` 也能直接调用。', '']
    for c in sorted((c for c in all_commands if c['module'] == 'core'), key=lambda c: c['name']):
        core += _command_md(c)
    h = head + ['# 渲染 bot API：H', '',
                'H = 彻底脱光、H 场景、换体位、H 动作、抽插、射精和其他体液发射。只在这个目录，Python 里是独立的类 `kksbot.h.HBot`；'
                '非 H 的部分见 [docs/bot/API.md](../bot/API.md)。', '']
    h += _python_md(HBot, own_only=True)
    h += ['## 游戏里的命令（h 模块）', '']
    for c in sorted((c for c in all_commands if c['module'] == 'h'), key=lambda c: c['name']):
        h += _command_md(c)
    for path, lines in ((os.path.join(ROOT, 'docs', 'bot', 'API.md'), core), (os.path.join(ROOT, 'docs', 'bot_h', 'API.md'), h)):
        with open(path, 'w', encoding='utf-8', newline='\n') as f:
            f.write('\n'.join(lines).rstrip() + '\n')
        print('written', path)
    print('%d commands: %s' % (len(all_commands), ', '.join(c['module'] + ':' + c['name'] for c in all_commands)))


if __name__ == '__main__':
    main()
