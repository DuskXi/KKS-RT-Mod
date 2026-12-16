// The plugin's API (managed\Web\WebControl.cs). The token comes in the page's address (?t=...), as the plugin hands it out; it
// is kept for this tab only (sessionStorage) so a reload keeps working.
import { reactive } from 'vue'

function readToken() {
  const fromUrl = new URLSearchParams(location.search).get('t')
  try {
    if (fromUrl) sessionStorage.setItem('kksrt-token', fromUrl)
    return fromUrl || sessionStorage.getItem('kksrt-token') || ''
  } catch {
    return fromUrl || ''
  }
}

export const token = readToken()

export const connection = reactive({ state: 'connecting', error: '', lastMessageAt: 0 })

async function call(path, options = {}) {
  const res = await fetch(path, { ...options, headers: { 'X-KKSRT-Token': token, ...(options.headers || {}) } })
  const text = await res.text()
  let data
  try {
    data = text ? JSON.parse(text) : null
  } catch {
    data = { error: text }
  }
  if (!res.ok) throw new Error((data && data.error) || res.status + ' ' + res.statusText)
  return data
}

const post = (path, body) =>
  call(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })

export const api = {
  info: () => call('/api/info'),
  settings: () => call('/api/settings'),
  metrics: () => call('/api/metrics'),
  logs: () => call('/api/logs'),
  set: (section, key, value) =>
    call('/api/set', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ section, key, value: String(value) }) }),
  reset: (section, key) =>
    call('/api/reset', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ section, key }) }),
  debugView: () => call('/api/debugview'),
  setDebugView: (room) =>
    call('/api/debugview', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ room }) }),
  dumps: () => call('/api/dumps'),
  dumpPerf: (note) => post('/api/dumps/perf', { note }),
  dumpRender: (options) => post('/api/dumps/render', options),
  dumpDelete: (name) => post('/api/dumps/delete', { name }),
  dumpOpen: (name) => post('/api/dumps/open', { name }),
  dumpFileUrl: (name, file) =>
    '/api/dumps/file?name=' + encodeURIComponent(name) + '&file=' + encodeURIComponent(file) + '&t=' + encodeURIComponent(token),
  screenshotUrl: (width) => '/api/screenshot?w=' + width + '&t=' + encodeURIComponent(token) + '&n=' + Date.now(),
}

// the live stream: metrics ten times a second, new log lines; reconnects on its own (EventSource), and says when it is down
export function openStream({ onMetrics, onLog, onHello }) {
  const source = new EventSource('/api/stream?t=' + encodeURIComponent(token))
  source.addEventListener('hello', (e) => {
    connection.state = 'live'
    connection.error = ''
    onHello && onHello(JSON.parse(e.data))
  })
  source.addEventListener('m', (e) => {
    connection.state = 'live'
    connection.lastMessageAt = performance.now()
    onMetrics && onMetrics(JSON.parse(e.data))
  })
  source.addEventListener('log', (e) => {
    onLog && onLog(JSON.parse(e.data))
  })
  source.onerror = () => {
    connection.state = 'reconnecting'
    connection.error = '与游戏的连接中断，正在重连…'
  }
  return () => source.close()
}
