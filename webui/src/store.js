// What the pages share: the metrics' history (columns for the charts, a minute at 20 a second), the newest metrics, the
// settings with their layer and category (layers.json, shipped with the page: docs/release/settings_layers.json), the log.
import { reactive, shallowRef, triggerRef } from 'vue'
import { api, openStream } from './api.js'

export const STEP_NAMES = ['builds', 'liquid', 'shadows', 'occlusion', 'probes', 'indirect', 'reflections', 'air', 'lights4+', 'skin-through', 'history', 'filter', 'preview']
export const STEP_LABELS = {
  builds: '构建', liquid: '液体', shadows: '阴影', occlusion: '遮蔽', probes: '探针', indirect: '间接光', reflections: '反射', air: '空气光',
  'lights4+': '多灯', 'skin-through': '皮肤透光', history: '历史', filter: '滤波', preview: '预览',
}
export const LEDGER_LABELS = {
  'rt-full': '全尺寸目标', 'rt-half': '半尺寸目标', reservoirs: 'ReSTIR 储备池', skin: '皮肤', fixed: '固定资源', as: '加速结构', omm: '不透明微图',
  skinning: '蒙皮', texcopies: '贴图副本', 'kept-views': '保留视图', garbage: '待释放', liquid: '液体', system: '系统内存',
}
export const CATEGORY_LABELS = {
  lighting: '光照', sky: '天空与云', air: '空气', water: '水面', exposure: '曝光与镜头', skin: '皮肤', hair: '头发', clothes: '衣服', eyes: '眼睛',
  'characters-general': '人物', materials: '材质', performance: '性能', ui: '界面', liquid: '液体', other: '其他',
  shading: '着色器', style: '画面', diagnostics: '诊断', // 2026-11-12
}
export const LAYER_LABELS = { feature: '功能', quality: '画质', debug: '调试' }

// the debug views: the ray-traced room and characters' (_KKSU_RoomDebug, docs/ARCHITECTURE.md §6) and the skin's (Skin · Debug view)
export const ROOM_VIEWS = [
  '关', '间接光', '遮蔽', '第 0 盏灯可见性', '镜面反射项', '材质（金属 / 光泽 / 类别）', '原始光追反射', '主光线命中', '强制镜面',
  '镜面命中成分', '反射门槛', '镜面路径', '跳过滤波', '命中法线', '漫反射颜色', '手绘阴影 / 线稿 / 遮蔽', '方向性间接光因子',
  '第 1–3 盏灯可见性', '第 4–15 盏灯与发光件', '多灯高光', '卡片表面（高光 / 光滑度 / 类别）', '发丝走向',
]
export const SKIN_VIEWS = [
  '关', '散射光', '散射覆盖', '部位遮罩', '透光', '绒毛', 'UV', '部位颜色', '部位参数', '静脉', '光滑度', '高光', '法线', '颜色',
  '环境反射', '液体', '液下底色', '液体正面灯光', '液体周围光', '液体背面灯光', '底色读数',
]

const KEEP = 1200

export const history = shallowRef({ t: [], frameMs: [], rtGpuMs: [], exposure: [], steps: Object.fromEntries(STEP_NAMES.map((s) => [s, []])) })
export const state = reactive({
  info: null,
  latest: null,
  settings: [],
  settingsError: '',
  logs: [],
  meta: new Map(),
})

function push(m) {
  const h = history.value
  h.t.push(m.t)
  h.frameMs.push(m.frameMs ?? null)
  h.rtGpuMs.push(m.rtGpuMs ?? null)
  h.exposure.push(m.exposure ?? null)
  for (const s of STEP_NAMES) h.steps[s].push(m.steps ? m.steps[s] ?? null : null)
  if (h.t.length > KEEP) {
    const cut = h.t.length - KEEP
    h.t.splice(0, cut)
    h.frameMs.splice(0, cut)
    h.rtGpuMs.splice(0, cut)
    h.exposure.splice(0, cut)
    for (const s of STEP_NAMES) h.steps[s].splice(0, cut)
  }
  state.latest = m
}

let lastSeq = 0
function accept(m) {
  if (!m || m.seq <= lastSeq) return
  lastSeq = m.seq
  push(m)
  triggerRef(history)
}

export async function loadMeta() {
  try {
    const res = await fetch('./layers.json', { cache: 'no-cache' })
    if (!res.ok) return
    const rows = await res.json()
    const map = new Map()
    for (const r of rows) map.set(r.section + '\u0001' + r.key, r)
    state.meta = map
  } catch {
    // no metadata: every setting under "other", by its section
  }
}

// 2026-12-13: the rendering style chosen now, and whether a setting does anything in it (layers.json styles; none given: in all)
export const STYLE_LABELS = { Anime: '二次元', Realistic: '写实', Photoreal: '拟真' }
export function styleNow() {
  const s = state.settings.find((x) => x.section === 'Style' && x.key === 'Rendering style')
  return s ? s.value : ''
}
export function inStyle(s, style) {
  const m = metaOf(s)
  return !m || !m.styles || !style || m.styles.includes(style)
}

// 2026-12-13: what acts only while another setting has some value (layers.json needs: [section, key, value]): null when it
// acts, else the other setting's name and the value it needs
export function needOf(s) {
  const m = metaOf(s)
  if (!m || !m.needs || m.needs.length !== 3) return null
  const other = state.settings.find((x) => x.section === m.needs[0] && x.key === m.needs[1])
  if (!other || other.value === m.needs[2]) return null
  const om = metaOf(other)
  return { name: (om && om.label_zh) || other.key, value: m.needs[2] }
}

export function metaOf(s) {
  return state.meta.get(s.section + '\u0001' + s.key) || null
}

export async function loadSettings() {
  try {
    const fresh = await api.settings()
    // 2026-12-13: read again every 2 s (the game's own panel, a style change there, a migration change values too): the
    // rows stay the objects they are - only a changed value is written, so a slider being dragged is not pulled back
    const now = new Map(state.settings.map((x) => [x.section + '\u0001' + x.key, x]))
    if (now.size !== fresh.length || fresh.some((x) => !now.has(x.section + '\u0001' + x.key))) state.settings = fresh
    else for (const x of fresh) {
      const mine = now.get(x.section + '\u0001' + x.key)
      if (mine.value !== x.value) mine.value = x.value
    }
    state.settingsError = ''
  } catch (e) {
    state.settingsError = e.message
  }
}

export async function start() {
  try {
    state.info = await api.info()
  } catch (e) {
    state.settingsError = e.message
  }
  await loadMeta()
  await loadSettings()
  setInterval(() => { if (!document.hidden) loadSettings() }, 2000)
  try {
    const past = await api.metrics()
    for (const m of past) accept(m)
  } catch {
    // the stream fills it
  }
  try {
    state.logs = await api.logs()
  } catch {
    state.logs = []
  }
  openStream({
    onMetrics: accept,
    onLog: (lines) => {
      state.logs.push(...lines)
      if (state.logs.length > 3000) state.logs.splice(0, state.logs.length - 3000)
    },
  })
}
