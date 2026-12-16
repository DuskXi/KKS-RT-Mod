"""调度看板：一个本地网页，看渲染锁、排队和显存名额的实时情况（只读，不改任何状态文件）。

    python tools/rtbot/sched_view.py [端口]        # 默认 8765，然后打开 http://127.0.0.1:8765

读的东西（都在 G: 上，旧路径）：
- G:\\.rtbot_run.lock            渲染锁：重任务独占打开，轻任务和实例共享打开；文件里是最后一个写入者
- G:\\.rtbot_queue / _waiting / _starting   run_jobs / with_lock 的排队票、等待标记、启动标记
- G:\\.kksr_slots (+ waiting)    实例的显存名额和等名额的脚本（优先级 high / normal / low）
- G:\\.kksr_loading\\token.json   谁正在载入（一次一个）
- G:\\.kksr_claims               实例目录被哪个脚本占着
- G:\\.kksr_slots\\user_first.log  “用户优先”看守的记录
另外每 5 秒查一次进程（游戏、脚本）和显卡显存。锁只用共享方式试开，绝不独占，所以不会挡住任何人。
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

NO_WINDOW = 0x08000000
LOCK = kks_paths.state(r'.rtbot_run.lock')
QUEUE, RWAIT, STARTING = kks_paths.state(r'.rtbot_queue'), kks_paths.state(r'.rtbot_waiting'), kks_paths.state(r'.rtbot_starting')
SLOTS, LOADING, CLAIMS = kks_paths.state(r'.kksr_slots'), kks_paths.state(r'.kksr_loading\token.json'), kks_paths.state(r'.kksr_claims')
PRIORITIES = {'low': 0, 'normal': 1, 'high': 2}
LINES = [('skin', '皮肤线'), ('material', '材质线'), ('standalone', '独立渲染器线'), ('nohdr', 'HDR 线'), ('hdr', 'HDR 线'),
         ('dlss', 'DLSS 线'), ('look', '外观线'), ('realistic', '写实线'), ('vram', '显存线'), ('liquid', '液体线')]
GAMES = ('koikatsusunshine.exe', 'charastudio.exe', 'kksr.exe', 'kksrstudio.exe')

_PS = r"""$ErrorActionPreference='SilentlyContinue'
Get-CimInstance Win32_Process | Where-Object { $_.Name -match '^(KoikatsuSunshine|CharaStudio|KKSR|KKSRStudio|python|pythonw|powershell|pwsh|bash|cargo|csc|msbuild|Unity)\.exe$' } |
 ForEach-Object { [pscustomobject]@{ pid=$_.ProcessId; ppid=$_.ParentProcessId; name=$_.Name; exe=$_.ExecutablePath; cmd=$_.CommandLine;
   mb=[int]($_.WorkingSetSize/1MB); start=[int64](($_.CreationDate.ToUniversalTime()-[datetime]'1970-01-01').TotalSeconds) } } | ConvertTo-Json -Compress"""
_cache = {'t': 0.0, 'procs': {}, 'gpu': None}
_cache_lock = threading.Lock()


def line_of(text):
    """路径或命令行属于哪条线（按工作树或实例目录的名字）"""
    t = (text or '').lower().replace('/', '\\')
    for mark in ('line_kks_bridge_', 'project\\kks_bridge_'):
        i = t.find(mark)
        if i >= 0:
            tail = t[i + len(mark):]
            for key, label in LINES:
                if tail.startswith(key) or key in tail.split('\\')[0]:
                    return label
            return tail.split('\\')[0]
    if any((u.lower() + chr(92)) in t or t.rstrip().endswith(u.lower()) for u in kks_paths.USER_GAMES):  # 先看用户的游戏：它的路径名可能以测试副本的为前缀
        return '用户的游戏'
    if (os.path.basename(kks_paths.CHECKOUT).lower() + chr(92)) in t or (kks_paths.TEST_COPY and (kks_paths.TEST_COPY.lower() + chr(92)) in t):
        return '主线 / 测试副本'
    return ''


def refresh():
    """进程和显存，最多 5 秒查一次"""
    with _cache_lock:
        if time.time() - _cache['t'] < 5:
            return
        _cache['t'] = time.time()
    procs = {}
    try:
        out = subprocess.run(['powershell', '-NoProfile', '-Command', _PS], capture_output=True, text=True, timeout=30,
                             encoding='utf-8', errors='replace', creationflags=NO_WINDOW).stdout
        rows = json.loads(out) if out.strip() else []
        for r in rows if isinstance(rows, list) else [rows]:
            procs[int(r['pid'])] = r
    except (OSError, ValueError, subprocess.SubprocessError):
        pass
    gpu = None
    try:
        out = subprocess.run(['nvidia-smi', '--query-gpu=memory.used,memory.total,utilization.gpu', '--format=csv,noheader,nounits'],
                             capture_output=True, text=True, timeout=10, creationflags=NO_WINDOW).stdout
        best = max(([float(x) for x in ln.split(',')] for ln in out.strip().splitlines()), key=lambda v: v[1])
        gpu = {'used_mb': best[0], 'total_mb': best[1], 'util': best[2]}
    except (OSError, ValueError, subprocess.SubprocessError):
        pass
    with _cache_lock:
        _cache['procs'], _cache['gpu'] = procs, gpu


def read(path):
    try:
        with open(path, encoding='utf-8', errors='replace') as f:
            return f.read()
    except OSError:
        return None


def who(pid, procs):
    """一个脚本进程：它在不在、属于哪条线、在跑什么"""
    p = procs.get(int(pid)) if pid else None
    if not p:
        return {'pid': pid, 'alive': False, 'line': '', 'what': ''}
    cmd = p.get('cmd') or ''
    what = ''
    for part in cmd.replace('"', ' ').split():
        if part.lower().endswith(('.py', '.ps1', '.sh')):
            what = os.path.basename(part.replace('/', '\\'))
            break
    return {'pid': pid, 'alive': True, 'line': line_of(cmd), 'what': what}


def listing(folder, ext=None):
    try:
        return sorted(n for n in os.listdir(folder) if ext is None or n.endswith(ext))
    except OSError:
        return []


def state():
    refresh()
    with _cache_lock:
        procs, gpu = dict(_cache['procs']), _cache['gpu']
    now = time.time()
    # 渲染锁：只用共享方式试开。打不开 = 有重任务独占着
    lock = {'exists': os.path.exists(LOCK), 'heavy': False, 'text': ''}
    try:
        with open(LOCK, 'r', encoding='utf-8', errors='replace') as f:
            lock['text'] = f.read().strip()
    except PermissionError:
        lock['heavy'] = True
    except OSError as e:
        lock['error'] = str(e)
    try:
        lock['written'] = os.path.getmtime(LOCK)
    except OSError:
        pass
    owner = lock['text'].split(' ')[0] if lock['text'] else ''
    lock['writer'] = who(int(owner), procs) if owner.isdigit() else None

    def marks(folder):
        out = []
        for n in listing(folder):
            p = os.path.join(folder, n)
            try:
                age = now - os.path.getmtime(p)
            except OSError:
                continue
            pid = n.split('.')[0].split('_')[-1]
            text = (read(p) or '').strip()
            out.append({'name': n, 'age': age, 'text': text[:300], 'line': line_of(text),
                        'owner': who(int(pid), procs) if pid.isdigit() else None})
        return out

    slots = []
    for n in listing(SLOTS, '.json'):
        try:
            s = json.loads(read(os.path.join(SLOTS, n)) or '')
        except ValueError:
            continue
        g = procs.get(int(s.get('game') or 0))
        slots.append({'line': line_of(s.get('instance')), 'instance': os.path.basename(s.get('instance') or ''), 'tier': s.get('tier'),
                      'priority': s.get('priority', 'normal'), 'budget': s.get('budget'), 'peak': s.get('peak'), 'settled': s.get('settled'),
                      'age': now - s.get('since', now), 'owner': who(s.get('owner'), procs),
                      'game': {'pid': s.get('game'), 'alive': bool(g), 'name': g['name'] if g else '', 'mb': g['mb'] if g else 0}})
    by_owner = {}
    for s in slots:  # 脚本在草稿目录里时命令行认不出线：用它名额上的实例目录
        s['owner']['line'] = s['owner']['line'] or s['line']
        by_owner[s['owner']['pid']] = s['line']
    for n in listing(CLAIMS, '.json'):
        try:
            by_owner.setdefault((json.loads(read(os.path.join(CLAIMS, n)) or '') or {}).get('owner'), line_of(n[:-5] + '\\'))
        except ValueError:
            pass
    waiting = []
    for n in listing(os.path.join(SLOTS, 'waiting')):
        try:
            w = json.loads(read(os.path.join(SLOTS, 'waiting', n)) or '')
        except ValueError:
            continue
        p = PRIORITIES.get(w.get('priority'), 1)
        waited = now - w.get('since', now)
        rank = p + waited / 600.0
        waiting.append({'priority': w.get('priority', 'normal'), 'tier': w.get('tier'), 'waits_for': w.get('for', ''), 'waited': waited,
                        'rank': rank if p >= 2 else min(rank, 1.99), 'owner': who(w.get('owner'), procs)})
    for w in waiting:
        w['owner']['line'] = w['owner']['line'] or by_owner.get(w['owner']['pid'], '')
    waiting.sort(key=lambda w: -w['rank'])
    loading = None
    try:
        t = json.loads(read(LOADING) or '')
        if t.get('until', 0) > now:
            loading = {'line': line_of(t.get('instance')), 'what': t.get('what'), 'age': now - t.get('since', now), 'left': t['until'] - now,
                       'owner': who(t.get('owner'), procs)}
    except ValueError:
        pass
    claims = []
    for n in listing(CLAIMS, '.json'):
        try:
            c = json.loads(read(os.path.join(CLAIMS, n)) or '')
        except ValueError:
            continue
        o = who(c.get('owner'), procs)
        if o['alive']:
            claims.append({'instance': n[:-5], 'line': line_of('line_kks_bridge_' + n[5 + len('kks_bridge_'):]) or n[:-5], 'owner': o})
    games = []
    for p in procs.values():
        if (p.get('name') or '').lower() in GAMES:
            games.append({'pid': p['pid'], 'name': p['name'], 'line': line_of(p.get('exe')) or '（不认识）', 'exe': p.get('exe') or '',
                          'mb': p.get('mb', 0), 'age': now - (p.get('start') or now)})
    games.sort(key=lambda g: -g['age'])
    guard_text = (read(os.path.join(SLOTS, 'user_first_guard')) or '').split()
    guard = {'pid': guard_text[0] if guard_text else '', 'version': guard_text[1] if len(guard_text) > 1 else '',
             'alive': bool(guard_text) and guard_text[0].isdigit() and int(guard_text[0]) in procs,
             'log': (read(os.path.join(SLOTS, 'user_first.log')) or '').strip().splitlines()[-6:]}
    return {'now': now, 'lock': lock, 'queue': marks(QUEUE), 'run_waiting': marks(RWAIT), 'starting': marks(STARTING), 'slots': slots,
            'waiting': waiting, 'loading': loading, 'claims': claims, 'games': games, 'gpu': gpu, 'guard': guard,
            'drive_ok': os.path.isdir(SLOTS)}


PAGE = r"""<!doctype html><html lang="zh"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>KKS 调度看板</title><style>
:root{--bg:#f6f5f2;--card:#fff;--fg:#1d1c1a;--dim:#6d6a63;--line:#e2dfd8;--ok:#2f7d4f;--warn:#b26a00;--bad:#b3261e;--hi:#7a3fb0;--acc:#2a5db0}
@media(prefers-color-scheme:dark){:root{--bg:#17171a;--card:#212126;--fg:#ecebe8;--dim:#9c9aa0;--line:#33333a;--ok:#62c08a;--warn:#e0a44a;--bad:#f0766c;--hi:#c296ee;--acc:#7da7ee;color-scheme:dark}}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--fg);font:14px/1.5 "Segoe UI","Microsoft YaHei",sans-serif;padding:16px max(16px,env(safe-area-inset-right)) 32px max(16px,env(safe-area-inset-left))}
h1{font-size:18px;margin:0}h2{font-size:13px;margin:0 0 8px;color:var(--dim);font-weight:600;letter-spacing:.04em}
header{display:flex;flex-wrap:wrap;gap:8px 16px;align-items:baseline;margin-bottom:14px}#stamp{color:var(--dim);font-variant-numeric:tabular-nums}
.grid{display:grid;gap:12px;grid-template-columns:repeat(auto-fit,minmax(330px,1fr))}.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:12px 14px;min-width:0}
.wide{grid-column:1/-1}.big{font-size:20px;font-weight:600}.dim{color:var(--dim)}.ok{color:var(--ok)}.warn{color:var(--warn)}.bad{color:var(--bad)}
table{width:100%;border-collapse:collapse;font-variant-numeric:tabular-nums}th{text-align:left;font-weight:600;color:var(--dim);font-size:12px;padding:3px 8px 3px 0;border-bottom:1px solid var(--line);white-space:nowrap}
td{padding:5px 8px 5px 0;border-bottom:1px solid var(--line);vertical-align:top}tr:last-child td{border-bottom:0}.scroll{overflow-x:auto}
.tag{display:inline-block;padding:0 7px;border-radius:9px;font-size:12px;border:1px solid currentColor;white-space:nowrap}.high{color:var(--hi)}.normal{color:var(--acc)}.low{color:var(--dim)}
.bar{height:8px;background:var(--line);border-radius:4px;overflow:hidden;margin-top:6px}.bar i{display:block;height:100%;background:var(--acc)}
.empty{color:var(--dim);padding:4px 0}pre{margin:0;white-space:pre-wrap;font:12px/1.5 Consolas,monospace;color:var(--dim)}
</style></head><body>
<header><h1>KKS 调度看板</h1><span id="stamp">读取中…</span><span id="err" class="bad"></span></header>
<div class="grid">
<div class="card"><h2>渲染锁</h2><div id="lock"></div></div>
<div class="card"><h2>显卡显存</h2><div id="gpu"></div></div>
<div class="card"><h2>正在载入（一次一个）</h2><div id="loading"></div></div>
<div class="card"><h2>用户优先看守</h2><div id="guard"></div></div>
<div class="card wide"><h2>在跑的游戏和实例</h2><div class="scroll" id="games"></div></div>
<div class="card wide"><h2>显存名额：已占用</h2><div class="scroll" id="slots"></div></div>
<div class="card wide"><h2>显存名额：排队（按名次，上面的先得）</h2><div class="scroll" id="waiting"></div></div>
<div class="card"><h2>渲染锁排队（run_jobs / with_lock）</h2><div id="queue"></div></div>
<div class="card"><h2>正在启动 / 实例目录占用</h2><div id="misc"></div></div>
</div>
<script>
const $=id=>document.getElementById(id),esc=s=>String(s??'').replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
const dur=s=>{s=Math.max(0,Math.round(s));if(s<60)return s+' 秒';if(s<3600)return Math.floor(s/60)+' 分 '+(s%60)+' 秒';return Math.floor(s/3600)+' 小时 '+Math.floor(s%3600/60)+' 分'};
const pri=p=>`<span class="tag ${esc(p)}">${{high:'高',normal:'普通',low:'低'}[p]||esc(p)}</span>`;
const own=o=>!o?'':`${esc(o.line||'（不认识）')} <span class="dim">${esc(o.what)} · 进程 ${esc(o.pid)}${o.alive?'':' <span class="bad">已不在</span>'}</span>`;
const table=(heads,rows,none)=>rows.length?`<table><tr>${heads.map(h=>`<th>${h}</th>`).join('')}</tr>${rows.map(r=>`<tr>${r.map(c=>`<td>${c}</td>`).join('')}</tr>`).join('')}</table>`:`<div class="empty">${none}</div>`;
function draw(d){
 $('stamp').textContent='更新于 '+new Date(d.now*1000).toISOString().slice(11,19)+' UTC（每 3 秒）';
 $('err').textContent=d.drive_ok?'':'读不到 G: 上的状态目录';
 const L=d.lock,holders=d.slots.length+d.starting.filter(x=>x.owner&&x.owner.alive).length;
 $('lock').innerHTML=(L.heavy?'<div class="big bad">重任务独占中</div>':holders?`<div class="big warn">共享占用（${holders} 个实例或轻任务）</div>`:'<div class="big ok">空闲</div>')
  +`<div class="dim">最后写入：${esc(L.text||'（读不到，独占时不可读）')}</div>`+(L.writer?`<div>${own(L.writer)}</div>`:'')+(L.written?`<div class="dim">${dur(d.now-L.written)}前</div>`:'');
 const g=d.gpu;$('gpu').innerHTML=g?`<div class="big">${(g.used_mb/1024).toFixed(1)} / ${(g.total_mb/1024).toFixed(0)} GB</div><div class="bar"><i style="width:${(100*g.used_mb/g.total_mb).toFixed(0)}%"></i></div><div class="dim">占用率 ${g.util}%　名额预算合计 ${(d.slots.reduce((a,s)=>a+(s.budget||0),0)/1024).toFixed(1)} GB</div>`:'<div class="empty">读不到 nvidia-smi</div>';
 const t=d.loading;$('loading').innerHTML=t?`<div class="big">${esc(t.line)}</div><div>${esc(t.what)}，已 ${dur(t.age)}，令牌还剩 ${dur(t.left)}</div><div>${own(t.owner)}</div>`:'<div class="empty">没有人在载入</div>';
 const G=d.guard;$('guard').innerHTML=`<div>${G.alive?'<span class="ok">在跑</span>':'<span class="bad">没在跑</span>'} <span class="dim">进程 ${esc(G.pid)}，第 ${esc(G.version)} 版</span></div><pre>${esc(G.log.join('\n'))}</pre>`;
 $('games').innerHTML=table(['属于','程序','进程','已运行','内存','路径'],d.games.map(x=>[`<b>${esc(x.line)}</b>`,esc(x.name),x.pid,dur(x.age),(x.mb/1024).toFixed(1)+' GB',`<span class="dim">${esc(x.exe)}</span>`]),'没有游戏或实例在跑');
 $('slots').innerHTML=table(['线','优先级','档位','显存预算 / 峰值','状态','已占用','脚本','游戏'],d.slots.map(s=>[`<b>${esc(s.line)}</b>`,pri(s.priority),esc(s.tier),`${s.budget??'?'} / ${s.peak??'?'} MB`,s.settled?'<span class="ok">已稳定</span>':'<span class="warn">载入中</span>',dur(s.age),own(s.owner),s.game.alive?`${esc(s.game.name)} · ${(s.game.mb/1024).toFixed(1)} GB`:`<span class="bad">游戏进程 ${esc(s.game.pid??'')} 不在</span>`]),'没有实例占着名额');
 $('waiting').innerHTML=table(['#','线','优先级','名次','已等','档位','在等','脚本'],d.waiting.map((w,i)=>[i+1,`<b>${esc(w.owner.line||'（不认识）')}</b>`,pri(w.priority),w.rank.toFixed(2),dur(w.waited),esc(w.tier),({card:'显存',slot:'名额',user:'用户在玩'}[w.waits_for]||esc(w.waits_for)),own(w.owner)]),'没有人在排队');
 const q=d.queue.concat(d.run_waiting.map(x=>({...x,name:'等待标记 '+x.name})));
 $('queue').innerHTML=table(['票','线 / 内容','已等'],q.map(x=>[esc(x.name),`${esc(x.line||(x.owner&&x.owner.line)||'')} <span class="dim">${esc(x.text.slice(0,120))}</span>`,dur(x.age)]),'没有人在排锁');
 $('misc').innerHTML=table(['类型','线','脚本','多久'],d.starting.map(x=>[x.owner&&x.owner.alive?'正在启动':'<span class="dim">启动标记（残留）</span>',esc(x.line),own(x.owner),dur(x.age)]).concat(d.claims.map(c=>['目录占用',esc(c.line),own(c.owner),''])),'没有');
}
async function tick(){try{const r=await fetch('/api/state',{cache:'no-store'});draw(await r.json())}catch(e){$('err').textContent='看板服务没有回应：'+e.message}}
tick();setInterval(tick,3000);
</script></body></html>"""


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path.startswith('/api/state'):
            body, kind = json.dumps(state(), ensure_ascii=False).encode('utf-8'), 'application/json; charset=utf-8'
        elif self.path in ('/', '/index.html'):
            body, kind = PAGE.encode('utf-8'), 'text/html; charset=utf-8'
        else:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header('Content-Type', kind)
        self.send_header('Content-Length', str(len(body)))
        self.send_header('Cache-Control', 'no-store')
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *a):
        pass


if __name__ == '__main__':
    port = int(sys.argv[1]) if len(sys.argv) > 1 else int(os.environ.get('PORT', 8765))
    print('调度看板：http://127.0.0.1:%d （只读；Ctrl+C 结束）' % port, flush=True)
    ThreadingHTTPServer(('127.0.0.1', port), Handler).serve_forever()
