"""Lists the places where a script still names a drive or a user folder instead of asking tools/kks_paths (the machine's own
paths). Run from anywhere: python tools/publish/check_paths.py [--all]
Looks at tracked *.py, *.ps1 and the job files; comment lines and usage text are skipped unless --all is given.
Exit code 1 when something is found."""
import io
import os
import re
import subprocess
import sys
import tokenize

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
ALL = '--all' in sys.argv
DRIVE = re.compile(r'^[A-Za-z]:[\\/]')
ANY = re.compile(r"[\"'=][A-Za-z]:[\\/]")
SKIP = ('tools/publish/', 'tools/kks_paths.py', 'tools/kks_paths.ps1')
# not paths of this machine: Unity object paths ('H:/chaF_001') and made-up command lines in two self-tests
KNOWN = ('tools/standalone/kksr/parity.py', 'tools/standalone/kksr/trials/user_first_check.py')


def tracked(*patterns):
    out = subprocess.run(['git', '-C', ROOT, 'ls-files', '-z', '--'] + list(patterns), capture_output=True).stdout
    return [p for p in out.decode('utf-8').split('\0') if p]


def text(rel):
    with open(os.path.join(ROOT, rel.replace('/', os.sep)), 'rb') as f:
        raw = f.read()
    try:
        return raw.decode('utf-8-sig')
    except UnicodeDecodeError:
        return ''


def python_hits(rel, src):
    """string literals whose whole value starts with a drive (a docstring or a usage line starts with something else)"""
    hits = []
    try:
        for tok in tokenize.generate_tokens(io.StringIO(src.replace('\r\n', '\n')).readline):
            if tok.type == tokenize.STRING and tok.start[0] == tok.end[0] and not re.match(r'^[A-Za-z]*[fFbB]', tok.string):
                try:
                    value = eval(tok.string, {'__builtins__': {}})
                except Exception:
                    continue
                if isinstance(value, str) and DRIVE.match(value) and len(value) > 2:
                    hits.append((tok.start[0], tok.string))
    except (tokenize.TokenError, IndentationError, SyntaxError):
        pass
    return hits


def main():
    found = []
    for rel in tracked('*.py', '*.ps1', 'tools/rtbot/jobs'):
        if rel.startswith(SKIP) or (rel in KNOWN and not ALL):
            continue
        src = text(rel)
        if rel.endswith('.py') and not ALL:
            found += [(rel, n, s) for n, s in python_hits(rel, src)]
            continue
        for n, line in enumerate(src.split('\n'), 1):
            if not ALL and line.lstrip().startswith('#'):
                continue
            if ANY.search(line):
                found.append((rel, n, line.strip()))
    for rel, n, s in found:
        print('%s:%d  %s' % (rel, n, s[:140]))
    print('%d place(s) name a drive%s' % (len(found), '' if ALL else ' (comments and usage text not counted)'))
    return 1 if found else 0


if __name__ == '__main__':
    sys.exit(main())
