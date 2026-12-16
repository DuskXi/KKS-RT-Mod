"""An existing render bot script (tools/rtbot/scripts) run unchanged in a standalone renderer instance: kksbot.Session is
swapped for the instance's session (kksbot.standalone.Renderer's), so the script's Session(...).start() starts the instance.

    python tools/standalone/kksr/run_script.py <state root>\\kksr_instances\\t1 tools/rtbot/scripts/realistic_compare.py [script args]

The script's install / game / checkout arguments do not apply (the instance has its mod already: instance.py build).

The same script in the test copy, for comparing with it (a light run, this checkout's bin installed, native resolution as
the instance renders):

    python tools/standalone/kksr/run_script.py game tools/rtbot/scripts/realistic_compare.py [script args]
"""
import os
import runpy
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))

import kksbot  # noqa: E402
from launch import InstanceSession  # noqa: E402


def main():
    where, script = sys.argv[1], sys.argv[2]

    if where == 'game':
        Base = kksbot.Session

        class Session(Base):
            def __init__(self, *args, **kw):
                kw.update(load='light', install=True, checkout=ROOT, native=True)
                super().__init__(*args, **kw)
    else:
        class Session(InstanceSession):
            def __init__(self, folder=None, idle=600, size=(3840, 2160), native=True, upscale=None, **_ignored):
                super().__init__(where, folder=folder, size=size, native=native, upscale=upscale, idle=idle)

    kksbot.Session = Session
    sys.argv = [script] + sys.argv[3:]
    runpy.run_path(script, run_name='__main__')


if __name__ == '__main__':
    main()
