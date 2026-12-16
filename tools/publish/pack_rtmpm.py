"""Packs the RTMPM release archive (docs/release/RTMPM一键安装.md):

    python tools/publish/pack_rtmpm.py [<RTMPM package folder>]   -> bin/release/KKS_RTMPM_v<version>.zip and its .sha256

The package folder defaults to the machine's RTMPM release (kks_paths: rtmpm_fix/release/pkg/rtmpm_v02_semen). Its root is
BepInEx/KKS_RTMPM/ (unpacked over the game folder, as the main archive): the package (src, weights, pyproject.toml, uv.lock,
README.md, docs, examples; no tests, no .venv, no caches; the weights as rtmpm_release_weights.py wrote them), the sidecar tools/liquid_neural/rtmpm_sidecar_v2.py with the two
rule files it reads, the scripts and texts of tools/publish/rtmpm. No Python, no PyTorch: install.ps1 fetches them.
Refused: a missing part, a file in a cache or environment folder, the Windows user name or a word of
%USERPROFILE%/.kksrt/private_words.txt in any file.
"""
import hashlib
import os
import re
import sys
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(ROOT, 'tools'))
import kks_paths  # noqa: E402

INSIDE = 'BepInEx/KKS_RTMPM/'
PACKAGE_PARTS = ('src', 'docs', 'examples', 'pyproject.toml', 'uv.lock', 'README.md')
SKIP_DIRS = {'__pycache__', '.venv', '.pytest_cache', '.mypy_cache', '.ruff_cache', 'tests', '.git'}
RULES = ('body-fluids.yaml', 'wetting.yaml')


def private_words():
    words = [os.environ.get('USERNAME', '')]
    path = os.path.join(os.environ.get('USERPROFILE', ''), '.kksrt', 'private_words.txt')
    if os.path.isfile(path):
        with open(path, encoding='utf-8-sig') as f:
            words += [line.strip() for line in f if line.strip() and not line.startswith('#')]
    return [w for w in words if w]


def main():
    pkg = sys.argv[1] if len(sys.argv) > 1 else kks_paths.sibling(r'rtmpm_fix\release\pkg\rtmpm_v02_semen')
    with open(os.path.join(pkg, 'pyproject.toml'), encoding='utf-8') as f:
        version = re.search(r'^version = "([^"+]+)', f.read(), re.M).group(1)
    files, wrong = [], []
    for part in PACKAGE_PARTS:
        path = os.path.join(pkg, part)
        if os.path.isfile(path):
            files.append((path, 'rtmpm/' + part))
        elif os.path.isdir(path):
            for folder, dirs, names in os.walk(path):
                dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
                for name in names:
                    if name.endswith(('.pyc', '.pyo')):
                        continue
                    full = os.path.join(folder, name)
                    files.append((full, 'rtmpm/' + os.path.relpath(full, pkg).replace(os.sep, '/')))
        else:
            wrong.append('missing in the package: ' + part)
    # the weights: the release copy (tools/publish/rtmpm_release_weights.py: what the runtime reads, no training state, no
    # machine paths), never the package's own file
    clean = os.path.join(ROOT, 'bin', 'release', 'rtmpm_weights')
    for name in sorted(os.listdir(os.path.join(pkg, 'weights'))):
        if name.endswith('.pt'):
            if os.path.isfile(os.path.join(clean, name)):
                files.append((os.path.join(clean, name), 'rtmpm/weights/' + name))
            else:
                wrong.append('no release copy of the weights %s: run tools/publish/rtmpm_release_weights.py first' % name)
    files.append((os.path.join(ROOT, 'tools', 'liquid_neural', 'rtmpm_sidecar_v2.py'), 'sidecar/rtmpm_sidecar_v2.py'))
    for name in RULES:
        files.append((os.path.join(ROOT, 'rules', 'kksrt-default', name), 'sidecar/rules/' + name))
    texts = os.path.join(ROOT, 'tools', 'publish', 'rtmpm')
    for name in sorted(os.listdir(texts)):
        files.append((os.path.join(texts, name), name))
    for need in ('LICENSE', 'README.md', 'install.ps1', 'start.ps1'):
        if not any(r == need for _, r in files):
            wrong.append('missing: ' + need)
    words = private_words()
    for path, rel in files:
        if not os.path.isfile(path):
            wrong.append('missing: ' + path)
            continue
        with open(path, 'rb') as f:
            data = f.read()
        low = data.lower()
        for n, w in enumerate(words):
            if w.lower().encode('utf-8') in low or w.lower().encode('utf-16le') in low:
                wrong.append('private word %d in %s' % (n + 1, rel))  # the number, not the word
    if wrong:
        print('\n'.join(wrong))
        return 1
    out = os.path.join(ROOT, 'bin', 'release', 'KKS_RTMPM_v%s.zip' % version)
    os.makedirs(os.path.dirname(out), exist_ok=True)
    with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for path, rel in sorted(files, key=lambda f: f[1]):
            z.write(path, INSIDE + rel)
    with zipfile.ZipFile(out) as z:
        if z.testzip() is not None:
            print('the archive does not read back')
            return 1
        count = len(z.namelist())
    with open(out, 'rb') as f:
        digest = hashlib.sha256(f.read()).hexdigest()
    with open(out + '.sha256', 'w', encoding='ascii', newline='\n') as f:
        f.write('%s  %s\n' % (digest, os.path.basename(out)))
    print('%s: %d files, %.1f MB, sha256 %s' % (out, count, os.path.getsize(out) / 1e6, digest))
    return 0


if __name__ == '__main__':
    sys.exit(main())
