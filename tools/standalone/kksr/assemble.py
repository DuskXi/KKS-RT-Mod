"""The host's own command channel (standalone/host/HostCommands.cs; docs/standalone/控制反转规划.md 8.1).

    from assemble import host
    r = host(session.folder, 'playerLoop')                 # -> the answer's 'result'
    r = host(session.folder, 'noRender', frames=120, remove=['FinishFrameRendering'])

The scene-definition side of WP9 (9B) will grow here; for now the request / answer plumbing.
"""
import itertools
import json
import os
import time

_ids = itertools.count(1)


def host(folder, cmd, timeout=600, **args):
    """one command to the host of the instance serving from `folder`; waits for its answer; raises when it failed"""
    box = os.path.join(folder, 'host')
    inbox, outbox = os.path.join(box, 'inbox'), os.path.join(box, 'outbox')
    os.makedirs(inbox, exist_ok=True)
    os.makedirs(outbox, exist_ok=True)
    cid = '%s_%d_%d' % (time.strftime('%H%M%S'), os.getpid(), next(_ids))
    answer_path = os.path.join(outbox, cid + '.json')
    tmp = os.path.join(inbox, cid + '.tmp')
    with open(tmp, 'w', encoding='utf-8') as f:
        json.dump(dict(args, id=cid, cmd=cmd), f, ensure_ascii=False)
    os.replace(tmp, os.path.join(inbox, cid + '.json'))
    start = time.time()
    while not os.path.exists(answer_path):
        if time.time() - start > timeout:
            raise RuntimeError('host %s: no answer in %d s (is the host new enough? see the instance log)' % (cmd, timeout))
        time.sleep(0.2)
    time.sleep(0.05)
    with open(answer_path, encoding='utf-8') as f:
        answer = json.load(f)
    if not answer.get('ok'):
        raise RuntimeError('host %s failed: %s' % (cmd, answer.get('error')))
    result = answer.get('result') or {}
    result['_seconds'] = answer.get('seconds')
    result['_frames'] = answer.get('frames')
    return result
