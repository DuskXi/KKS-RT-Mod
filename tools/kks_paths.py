"""The machine's own paths, for every script: where the test copy of the game is, where the shared state (locks, queues,
slots, renderer instances, caches) lives, which folders are the user's own game (never a target), where the notes are.
Nothing in the repository names a drive or a user folder: it all comes from here.

Read in this order, the first that names a key wins:
  1. the environment: KKS_TEST_COPY, KKS_STATE_ROOT, KKS_USER_GAME, KKS_NOTES_ROOT, KKS_UNITY, KKS_GAME_ROOTS, KKS_VS
     (lists: separated by ;)
  2. <checkout>/local.paths.json          (not in git: one checkout's own)
  3. testCopy only: <checkout>/local.game.txt (the older per-checkout override, its first line)
  4. %USERPROFILE%/.kksrt/paths.json      (the machine's: every checkout and worktree reads the same)
The keys of the json files, and what each is for, are in local.paths.example.json and docs/open/本机路径配置.md.

Without any of them: TEST_COPY is '' (a script that needs the game says so and stops), STATE_ROOT is <checkout>/.kks_state.
Every line of work on one machine must see the SAME stateRoot: the render lock and the queues in it are what keeps two
builds or two heavy runs apart. That is what the machine's file is for.

The PowerShell side is tools/kks_paths.ps1 (the same order and keys)."""
import json
import os

CHECKOUT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
_ENV = {'testCopy': 'KKS_TEST_COPY', 'stateRoot': 'KKS_STATE_ROOT', 'userGame': 'KKS_USER_GAME', 'notesRoot': 'KKS_NOTES_ROOT',
        'unity': 'KKS_UNITY', 'gameRoots': 'KKS_GAME_ROOTS', 'vs': 'KKS_VS'}
_SEP = chr(92)  # a backslash


def _file(path):
    try:
        with open(path, encoding='utf-8-sig') as f:
            d = json.load(f)
        return d if isinstance(d, dict) else {}
    except (OSError, ValueError):
        return {}


def _old_test_copy():
    try:
        with open(os.path.join(CHECKOUT, 'local.game.txt'), encoding='utf-8-sig') as f:
            return f.readline().strip()
    except OSError:
        return ''


_LOCAL = _file(os.path.join(CHECKOUT, 'local.paths.json'))
_MACHINE = _file(os.path.join(os.path.expanduser('~'), '.kksrt', 'paths.json'))


def _trim(v):
    v = str(v or '')
    while len(v) > 2 and v[-1] in '\\/':
        v = v[:-1]
    return v


def get_list(key):
    """every value of one key (see the module's text for the order), each without a trailing separator"""
    v = os.environ.get(_ENV.get(key, ''), '')
    if v:
        v = v.split(';')
    else:
        v = _LOCAL.get(key) or (_old_test_copy() if key == 'testCopy' else '') or _MACHINE.get(key) or []
    if not isinstance(v, (list, tuple)):
        v = [v]
    return [_trim(x) for x in v if x]


def get(key, default=''):
    """the first value of one key, or default"""
    v = get_list(key)
    return v[0] if v else _trim(default)


TEST_COPY = get('testCopy')                                           # the game copy the lines test in
STATE_ROOT = get('stateRoot', os.path.join(CHECKOUT, '.kks_state'))   # locks, queues, slots, instances, caches are under it
USER_GAMES = get_list('userGame')                                     # the user's own game (every name of its folder)
USER_GAME = USER_GAMES[0] if USER_GAMES else ''
NOTES_ROOT = get('notesRoot', os.path.join(os.path.dirname(CHECKOUT), 'kp'))  # reports and notes outside the repository
UNITY = get('unity')                                                  # the Unity 2019.4 editor (build_shaders.ps1)
GAME_ROOTS = get_list('gameRoots')                                    # optional: the only folders a game copy may live under


def _join(root, parts):
    parts = [str(p).strip('\\/') for p in parts if p not in (None, '')]
    return _SEP.join([root] + parts) if parts else root


def need_test_copy():
    """TEST_COPY, or an error that says how to set it"""
    if not TEST_COPY:
        raise SystemExit('no test copy of the game is configured: set KKS_TEST_COPY, or testCopy in local.paths.json '
                         '(see local.paths.example.json)')
    return TEST_COPY


def game(*rel):
    """a path inside the test copy of the game"""
    return _join(need_test_copy(), rel)


def card(*rel):
    """a female character card of the test copy (UserData/chara/female), or that folder"""
    return _join(need_test_copy(), ('UserData', 'chara', 'female') + rel)


def user_game(*rel):
    """a path inside the user's own game: for READING only (their settings, their cards). Nothing is written, built or run there"""
    if not USER_GAME:
        raise SystemExit('the user\'s own game is not configured: set KKS_USER_GAME, or userGame in local.paths.json '
                         '(see local.paths.example.json)')
    return _join(USER_GAME, rel)


def state(*rel):
    """a path under the shared state root (the render lock, the queues, the slots, the instances, the caches)"""
    return _join(STATE_ROOT, rel)


def notes(*rel):
    """a path under the notes root (reports, reference pictures: outside the repository)"""
    return _join(NOTES_ROOT, rel)


def sibling(*rel):
    """a path in a folder beside this checkout (another worktree, a neighbouring project)"""
    return _join(os.path.dirname(CHECKOUT), rel)


def home(*rel):
    """a path under the user's home folder"""
    return _join(os.path.expanduser('~'), rel)


def font(name):
    """a Windows font file"""
    return _join(os.path.join(os.environ.get('WINDIR') or os.environ.get('SystemRoot') or _join('C:', ('Windows',)), 'Fonts'), (name,))


def vs_root():
    """Visual Studio's folder: the vs key, else what vswhere reports, else the usual place of 2022 Community"""
    v = get('vs')
    if v:
        return v
    pf86 = os.environ.get('ProgramFiles(x86)') or ''
    where = os.path.join(pf86, 'Microsoft Visual Studio', 'Installer', 'vswhere.exe')
    if os.path.exists(where):
        import subprocess
        try:
            out = subprocess.run([where, '-latest', '-property', 'installationPath'], capture_output=True, text=True,
                                 creationflags=0x08000000).stdout.strip().splitlines()
            if out and os.path.isdir(out[0]):
                return _trim(out[0])
        except OSError:
            pass
    return os.path.join(os.environ.get('ProgramFiles') or _join('C:', ('Program Files',)), 'Microsoft Visual Studio', '2022', 'Community')


def vcvars():
    """vcvars64.bat of that Visual Studio"""
    return os.path.join(vs_root(), 'VC', 'Auxiliary', 'Build', 'vcvars64.bat')


def _same(a, b):
    return os.path.normcase(os.path.abspath(a)).rstrip('\\') == os.path.normcase(os.path.abspath(b)).rstrip('\\')


def is_user_game(path):
    """whether path is the user's own game folder (any of its names in userGame)"""
    return bool(path) and any(_same(path, u) for u in USER_GAMES)


def assert_game_root(path):
    """stops when gameRoots is set and path is under none of them (a machine's rule on where game copies may live)"""
    if not GAME_ROOTS:
        return
    p = os.path.normcase(os.path.abspath(path))
    if not any(p.startswith(os.path.normcase(os.path.abspath(r + _SEP if len(r) == 2 else r))) for r in GAME_ROOTS):
        raise SystemExit('%s is outside gameRoots (%s): game copies live only there on this machine' % (path, ', '.join(GAME_ROOTS)))


def expand_job(text):
    """a job file's placeholders as this machine's paths: %CARDS% = the test copy's UserData/chara/female, %GAME% = the test
    copy, %USERCARDS% / %USERGAME% = the same of the user's own game (read only). run_jobs.ps1 does the same (Expand-KksJobLine)"""
    if '%' not in text:
        return text
    text = text.replace('%CARDS%', _join(TEST_COPY, ('UserData', 'chara', 'female'))).replace('%GAME%', TEST_COPY)
    text = text.replace('%USERCARDS%', _join(USER_GAME, ('UserData', 'chara', 'female'))).replace('%USERGAME%', USER_GAME)
    return text.replace('%NOTES%', NOTES_ROOT).replace('%HOME%', os.path.expanduser('~'))  # reference pictures kept outside the repository


os.environ.setdefault('KKS_STATE_ROOT', STATE_ROOT)  # the games and scripts started from here see the same shared state

if __name__ == '__main__':
    for k, v in (('testCopy', TEST_COPY), ('stateRoot', STATE_ROOT), ('userGame', ', '.join(USER_GAMES)), ('notesRoot', NOTES_ROOT),
                 ('unity', UNITY), ('gameRoots', ', '.join(GAME_ROOTS)), ('vs', vs_root())):
        print('%-10s %s' % (k, v or '(not set)'))
