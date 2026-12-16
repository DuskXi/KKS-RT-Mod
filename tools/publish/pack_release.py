"""Packs bin/release/KKS_RTBridge (build_shaders.ps1 -Release, build.ps1 -Release) into the players' archive:

    python tools/publish/pack_release.py            -> bin/release/KKS_RTBridge_v<version>.zip and its .sha256

The archive's root is BepInEx/ (the usual layout of this game's mods: unpacked over the game folder), with the licences of the
mod and of the third-party files beside the plugin. Refused: a missing file, a file that is not on the list below
(nvngx_dlss.dll above all: it is not redistributed), the Windows user name or one of the words of
%USERPROFILE%/.kksrt/private_words.txt in any file, a DLL whose version is not the source's.
"""
import hashlib
import os
import re
import sys
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SOURCE = os.path.join(ROOT, 'bin', 'release', 'KKS_RTBridge')
EXPECTED = {'KKS_RTBridge.dll', 'KKS_RTBridgeNative.dll', 'KKSRT.Sdk.dll', 'KKSRT.Sdk.xml', 'YamlDotNet.dll', 'kks_unified.unity3d',
            'amd_fidelityfx_loader_dx12.dll', 'amd_fidelityfx_upscaler_dx12.dll', 'sl.interposer.dll', 'sl.common.dll', 'sl.dlss.dll',
            'YamlDotNet.LICENSE.txt', 'license_fidelityfx_sdk_v2.3.0.md', 'license_streamline.txt',
            'THIRD_PARTY_NOTICES.txt'}  # 2026-12-16: the Rust code linked into the native DLL with the liquid simulation
# of the repository, into the plugin's folder: {path: name}
LICENCES = {'LICENSE': 'LICENSE.txt', 'THIRD_PARTY.md': 'THIRD_PARTY.md',
            'unity/KKSUnified/Assets/KKSUnified/LICENSE_KKShadersPlus.txt': 'LICENSE_KKShadersPlus.txt'}
WEB = ('webui/index.html', 'webui/THIRD_PARTY_LICENSES.txt')  # the page, and the licences of what is bundled into it
INSIDE = 'BepInEx/plugins/KKS_RTBridge/'


def private_words():
    words = [os.environ.get('USERNAME', '')]
    path = os.path.join(os.environ.get('USERPROFILE', ''), '.kksrt', 'private_words.txt')
    if os.path.isfile(path):
        with open(path, encoding='utf-8-sig') as f:
            words += [line.strip() for line in f if line.strip() and not line.startswith('#')]
    return [w for w in words if w]


def main():
    with open(os.path.join(ROOT, 'managed', 'RtBridgePlugin.cs'), encoding='utf-8-sig') as f:
        version = re.search(r'const string Version = "([\d.]+)"', f.read()).group(1)
    files, wrong = [], []
    for folder, _, names in os.walk(SOURCE):
        for name in names:
            path = os.path.join(folder, name)
            rel = os.path.relpath(path, SOURCE).replace(os.sep, '/')
            files.append((path, rel))
            if '/' not in rel and rel not in EXPECTED or '/' in rel and not rel.startswith('webui/'):
                wrong.append('not on the list: ' + rel)
    have = {rel for _, rel in files}
    wrong += ['missing: ' + n for n in sorted(EXPECTED - have)]
    wrong += ['missing: ' + n for n in WEB if n not in have]
    for name, inside in LICENCES.items():
        path = os.path.join(ROOT, name)
        if os.path.isfile(path):
            files.append((path, inside))
        else:
            wrong.append('missing in the repository: ' + name)
    words = private_words()
    for path, rel in files:
        with open(path, 'rb') as f:
            data = f.read()
        low = data.lower()
        for n, w in enumerate(words):
            if w.lower().encode('utf-8') in low or w.encode('utf-16le') in data:
                wrong.append('private word %d in %s' % (n + 1, rel))  # the number, not the word
        if rel == 'KKS_RTBridge.dll' and version.encode('utf-16le') not in data:
            wrong.append('KKS_RTBridge.dll is not version ' + version)
    if wrong:
        print('\n'.join(wrong))
        return 1
    out = os.path.join(ROOT, 'bin', 'release', 'KKS_RTBridge_v%s.zip' % version)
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
