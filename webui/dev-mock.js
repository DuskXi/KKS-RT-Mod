// `pnpm dev` only: a stand-in for the plugin's API (managed\Web\WebControl.cs) with the same shapes - settings (from
// docs/release/settings_layers.json when it is there), metrics that wander, log lines, a grey picture - so the page can be
// worked on without the game. The token is "dev".
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const here = path.dirname(fileURLToPath(import.meta.url))
const STEPS = ['builds', 'liquid', 'shadows', 'occlusion', 'probes', 'indirect', 'reflections', 'air', 'lights4+', 'skin-through', 'history', 'filter', 'preview']
const LEDGER = ['rt-full', 'rt-half', 'reservoirs', 'skin', 'fixed', 'as', 'omm', 'skinning', 'texcopies', 'kept-views', 'garbage', 'liquid', 'system']

function loadSettings() {
  const file = path.join(here, '..', 'docs', 'release', 'settings_layers.json')
  if (fs.existsSync(file)) {
    const rows = JSON.parse(fs.readFileSync(file, 'utf8'))
    return rows.map((r) => ({
      section: r.section, key: r.key, type: mapType(r.type), value: String(r.default ?? ''), default: String(r.default ?? ''),
      description: r.description ?? r.note ?? '', ...(rangeOf(r.range)),
    }))
  }
  return [
    { section: 'Skin', key: 'Veins', type: 'bool', value: 'true', default: 'true', description: 'The veins under thin skin.' },
    { section: 'Unified lighting', key: 'Hair strands (drawn on block hair)', type: 'float', value: '1', default: '1', min: 0, max: 1, description: 'Procedural hair strands.' },
    { section: 'Eye adaptation', key: 'Eye adaptation (as in games)', type: 'bool', value: 'true', default: 'true', description: 'The exposure follows the scene.' },
  ]
}

function mapType(t) {
  const s = String(t || '').toLowerCase()
  if (s.includes('bool')) return 'bool'
  if (s.includes('int')) return 'int'
  if (s.includes('single') || s.includes('float') || s.includes('double')) return 'float'
  if (s.includes('string')) return 'string'
  if (s.includes('shortcut')) return 'shortcut'
  return 'enum'
}

function rangeOf(range) {
  if (!range) return {}
  if (Array.isArray(range)) return { choices: range.map(String) }
  if (typeof range === 'object' && 'min' in range) return { min: range.min, max: range.max }
  if (typeof range === 'string') {
    const m = range.match(/(-?[\d.]+)\D+(-?[\d.]+)/)
    if (m) return { min: Number(m[1]), max: Number(m[2]) }
  }
  return {}
}

export default function devMock() {
  const settings = loadSettings()
  const metrics = []
  const logs = []
  let seq = 0
  let debugView = 0
  let t = 0
  const clients = new Set()
  // dumps: made-up folders; a perf dump appears a second after the button, a render dump steps through its views
  const dumps = []
  const dumpState = { render: null, pending: null, automaticSoFar: 0, lastTrigger: '' }
  const stamp = () => new Date().toISOString().replace(/[-:T]/g, '').slice(0, 15).replace(/^(\d{8})/, '$1_')
  function addDump(name, files, detail) {
    dumps.unshift({ name, kind: name.startsWith('perf_') ? 'perf' : 'render', made: new Date().toISOString().slice(0, 19).replace('T', ' '),
      bytes: files.reduce((a, f) => a + f.bytes, 0), detail, files })
  }
  function dumpList() {
    const limitMb = Number((settings.find((s) => s.section === 'Dumps' && s.key === 'Dump folder size limit (MB)') || { value: 2048 }).value)
    return { root: '<test copy>\\BepInEx\\KKS_RTBridge_dumps', bytes: dumps.reduce((a, d) => a + d.bytes, 0), limitBytes: limitMb * 1048576,
      dumps, writing: false, ...dumpState, automatic: false, lastDump: dumps[0] ? dumps[0].name : '', lastError: '' }
  }

  function tick() {
    t += 0.05
    seq++
    const steps = {}
    STEPS.forEach((s, i) => { steps[s] = s === 'liquid' ? 0 : Math.max(0, (0.4 + 0.3 * i % 3) * (1 + 0.25 * Math.sin(t * (0.7 + i * 0.13))) + Math.random() * 0.1) })
    const memoryMb = {}
    LEDGER.forEach((c, i) => { memoryMb[c] = Math.round((20 + i * 37 % 300) * 10) / 10 })
    const m = {
      seq, t: Math.round(t * 1000) / 1000, frame: seq, frameMs: 16.7 + 4 * Math.sin(t) + Math.random() * 2,
      exposure: 0.4 + 0.05 * Math.sin(t / 7), unified: true, characters: 3, sceneMs: 1.2 + Math.random() * 0.3,
      state: 2, rtGpuMs: Object.values(steps).reduce((a, b) => a + b, 0), buildMs: 0.3, steps, memoryMb,
      memoryTotalMb: Object.values(memoryMb).reduce((a, b) => a + b, 0), meshes: 412, triangles: 1830420, builds: 2,
    }
    metrics.push(m)
    if (metrics.length > 1200) metrics.shift()
    if (seq % 40 === 0) logs.push({ time: new Date().toTimeString().slice(0, 8), level: seq % 400 === 0 ? 'Warning' : 'Info', source: 'KKS RT Bridge', text: 'Eye adaptation: scene average ' + (0.1 + Math.random() * 0.05).toFixed(4) })
  }
  // the timers start with the dev server only: started at load they kept `vite build` from ever exiting
  function startTimers() {
    setInterval(tick, 50)
    setInterval(() => {
      const last = metrics[metrics.length - 1]
      for (const res of clients) {
        res.write('event: m\ndata: ' + JSON.stringify(last) + '\n\n')
      }
    }, 100)
  }

  function json(res, status, value) {
    res.statusCode = status
    res.setHeader('Content-Type', 'application/json; charset=utf-8')
    res.end(JSON.stringify(value))
  }

  function body(req) {
    return new Promise((resolve) => {
      let s = ''
      req.on('data', (c) => { s += c })
      req.on('end', () => resolve(s ? JSON.parse(s) : {}))
    })
  }

  return {
    name: 'kksrt-dev-mock',
    apply: 'serve',
    configureServer(server) {
      startTimers()
      server.middlewares.use(async (req, res, next) => {
        const url = new URL(req.url, 'http://127.0.0.1')
        if (!url.pathname.startsWith('/api/')) return next()
        const token = req.headers['x-kksrt-token'] || url.searchParams.get('t')
        if (token !== 'dev') return json(res, 401, { error: 'token' })
        switch (url.pathname) {
          case '/api/info': return json(res, 200, { plugin: 'KKS RT Bridge', version: '0.10.84', build: 'development', url: 'http://127.0.0.1:47625/?t=dev', unity: '2019.4.9f1' })
          case '/api/settings': return json(res, 200, settings)
          case '/api/set': {
            const b = await body(req)
            const s = settings.find((x) => x.section === b.section && x.key === b.key)
            if (!s) return json(res, 500, { error: 'no setting' })
            s.value = String(b.value)
            return json(res, 200, { section: s.section, key: s.key, value: s.value })
          }
          case '/api/reset': {
            const b = await body(req)
            const s = settings.find((x) => x.section === b.section && x.key === b.key)
            if (!s) return json(res, 500, { error: 'no setting' })
            s.value = s.default
            return json(res, 200, { section: s.section, key: s.key, value: s.value })
          }
          case '/api/debugview': {
            if (req.method === 'POST') debugView = Number((await body(req)).room) || 0
            return json(res, 200, { room: debugView })
          }
          case '/api/dumps': return json(res, 200, dumpList())
          case '/api/dumps/perf': {
            const b = await body(req)
            const name = 'perf_' + stamp() + '_manual'
            dumpState.pending = name
            setTimeout(() => {
              dumpState.pending = null
              addDump(name, ['summary.json', 'frames.csv', 'metrics.jsonl', 'settings.json', 'log.txt', 'screenshot.jpg'].map((f, i) => ({ name: f, bytes: 4000 + i * 37000 })),
                b.note || 'by hand')
            }, 1000)
            return json(res, 200, { ok: true, name })
          }
          case '/api/dumps/render': {
            const b = await body(req)
            const name = 'render_' + stamp()
            const views = [...(b.room || []).map((v) => 'rt_' + String(v).padStart(2, '0') + '.png'), ...(b.skin || []).map((v) => 'skin_' + String(v).padStart(2, '0') + '.png')]
            let i = 0
            dumpState.render = 'the picture'
            const step = setInterval(() => {
              if (i < views.length) { dumpState.render = 'view ' + (i + 1) + ' / ' + views.length; i++; return }
              clearInterval(step)
              dumpState.render = null
              const files = ['final.png', ...views, ...(b.textures ? ['tex_occlusion.exr', 'tex_indirect.exr'] : []), 'scene_record.txt', 'summary.json']
              addDump(name, files.map((f) => ({ name: f, bytes: f.endsWith('.png') ? 9000000 : 300000 })), files.length + ' pictures and textures')
            }, 200)
            return json(res, 200, { ok: true, name })
          }
          case '/api/dumps/delete': {
            const b = await body(req)
            const k = dumps.findIndex((d) => d.name === b.name)
            if (k >= 0) dumps.splice(k, 1)
            return json(res, 200, { ok: k >= 0, name: b.name })
          }
          case '/api/dumps/open': return json(res, 200, { ok: true, name: '(explorer)' })
          case '/api/dumps/file': {
            res.setHeader('Content-Type', 'text/plain; charset=utf-8')
            return res.end('(dev mock) ' + url.searchParams.get('name') + '/' + url.searchParams.get('file'))
          }
          case '/api/metrics': return json(res, 200, metrics)
          case '/api/logs': return json(res, 200, logs)
          case '/api/stream':
            res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache', Connection: 'keep-alive' })
            res.write('event: hello\ndata: {"version":"0.10.84"}\n\n')
            clients.add(res)
            req.on('close', () => clients.delete(res))
            return
          case '/api/screenshot': {
            // a 1 x 1 grey JPEG stands in for the game's picture
            const grey = Buffer.from('/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////wgALCAABAAEBAREA/8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxA=', 'base64')
            res.setHeader('Content-Type', 'image/jpeg')
            return res.end(grey)
          }
          default: return json(res, 404, { error: 'no ' + url.pathname })
        }
      })
    },
  }
}
