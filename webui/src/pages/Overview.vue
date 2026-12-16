<script setup>
import { computed } from 'vue'
import Chart from '../components/Chart.vue'
import { LEDGER_LABELS, STEP_LABELS, STEP_NAMES, state } from '../store.js'

const m = computed(() => state.latest || {})
const fps = computed(() => (m.value.frameMs > 0 ? 1000 / m.value.frameMs : null))

function fmt(v, digits = 1) {
  return v == null || Number.isNaN(v) ? '—' : Number(v).toFixed(digits)
}

const tiles = computed(() => [
  { label: '帧率', value: fmt(fps.value, 0), unit: 'fps', tone: fps.value != null && fps.value < 30 ? 'warn' : '' },
  { label: '帧时间', value: fmt(m.value.frameMs), unit: 'ms' },
  { label: '光追 GPU', value: fmt(m.value.rtGpuMs, 2), unit: 'ms' },
  { label: '进程显存', value: m.value.vram && m.value.vram.processMb ? fmt(m.value.vram.processMb / 1024, 2) : '—', unit: 'GB', sub: m.value.vram && m.value.vram.budgetMb ? '预算 ' + fmt(m.value.vram.budgetMb / 1024, 1) + ' GB' : '' },
  { label: '桥显存', value: m.value.memoryTotalMb != null ? fmt(m.value.memoryTotalMb / 1024, 2) : '—', unit: 'GB' },
  { label: '曝光', value: m.value.exposure != null ? '×' + fmt(m.value.exposure, 2) : '—', unit: '' },
  { label: '光追三角形', value: m.value.triangles != null ? (m.value.triangles / 1e6).toFixed(2) + 'M' : '—', unit: '', sub: m.value.meshes != null ? m.value.meshes + ' 个网格' : '' },
])

const PALETTE = ['#38bdf8', '#a78bfa', '#34d399', '#fbbf24', '#f472b6', '#60a5fa', '#f87171', '#2dd4bf', '#c084fc', '#facc15', '#4ade80', '#fb923c', '#94a3b8']
const frameSeries = [
  { label: '帧时间', color: '#94a3b8', values: (h) => h.frameMs },
  { label: '光追 GPU', color: '#38bdf8', values: (h) => h.rtGpuMs, fill: 'rgba(56,189,248,0.10)' },
]
const stepSeries = computed(() =>
  STEP_NAMES.filter((s) => s !== 'liquid' || (m.value.steps && m.value.steps.liquid > 0)).map((s, i) => ({
    label: STEP_LABELS[s] || s,
    color: PALETTE[i % PALETTE.length],
    values: (h) => h.steps[s],
  })),
)

const steps = computed(() => {
  const s = m.value.steps || {}
  const rows = Object.entries(s).filter(([, v]) => v > 0.005).map(([k, v]) => ({ k, label: STEP_LABELS[k] || k, v }))
  rows.sort((a, b) => b.v - a.v)
  const max = rows.length ? rows[0].v : 1
  return rows.map((r) => ({ ...r, w: (100 * r.v) / max }))
})

// 2026-11-11: the whole process's video memory taken apart (the plugin's VramCensus)
const VRAM_ROWS = [
  ['bridge', '桥（D3D12 光追）'], ['characters', '角色贴图'], ['map', '地图贴图'], ['otherTextures', '其它贴图'],
  ['renderTargets', '渲染目标'], ['temporaryTargets', '临时目标（Unity 缓冲池）'], ['bridgeTargets', '桥的 Unity 侧贴图和目标'],
  ['meshes', '网格'], ['unaccounted', '未计入（驱动、着色器等）'],
]
const vram = computed(() => {
  const v = m.value.vram || {}
  const u = v.unity || {}
  const value = { bridge: v.bridgeMb, unaccounted: v.unaccountedMb, ...u }
  const rows = VRAM_ROWS.filter(([k]) => value[k] != null && value[k] > 0.5).map(([k, label]) => ({ k, label, v: value[k] }))
  const max = rows.length ? Math.max(...rows.map((r) => r.v)) : 1
  return rows.map((r) => ({ ...r, w: (100 * r.v) / max }))
})

const memory = computed(() => {
  const mem = m.value.memoryMb || {}
  const rows = Object.entries(mem).filter(([, v]) => v > 0.5).map(([k, v]) => ({ k, label: LEDGER_LABELS[k] || k, v }))
  rows.sort((a, b) => b.v - a.v)
  const max = rows.length ? rows[0].v : 1
  return rows.map((r) => ({ ...r, w: (100 * r.v) / max }))
})
</script>

<template>
  <div class="grid">
    <section class="tiles">
      <div v-for="t in tiles" :key="t.label" class="tile panel" :class="t.tone">
        <div class="tl dim">{{ t.label }}</div>
        <div class="tv mono">{{ t.value }}<small v-if="t.unit"> {{ t.unit }}</small></div>
        <div v-if="t.sub" class="ts faint">{{ t.sub }}</div>
      </div>
    </section>

    <section class="panel wide">
      <div class="panel-head"><h3>帧时间与光追 GPU</h3><span class="faint">最近一分钟</span></div>
      <div class="panel-body"><Chart :series="frameSeries" :height="210" /></div>
    </section>

    <section class="panel">
      <div class="panel-head"><h3>光追各步骤（当前）</h3><span class="faint mono">{{ fmt(m.rtGpuMs, 2) }} ms</span></div>
      <div class="panel-body bars">
        <div v-for="r in steps" :key="r.k" class="bar">
          <span class="bl">{{ r.label }}</span>
          <span class="track"><span class="fill" :style="{ width: r.w + '%' }" /></span>
          <span class="bv mono">{{ r.v.toFixed(2) }}</span>
        </div>
        <div v-if="!steps.length" class="faint">光追还没有开始（场景载入中，或统一光照关闭）</div>
      </div>
    </section>

    <section class="panel">
      <div class="panel-head"><h3>显存分解（整个进程）</h3><span class="faint mono">{{ m.vram && m.vram.processMb ? fmt(m.vram.processMb, 0) + ' / ' + fmt(m.vram.budgetMb, 0) + ' MB' : '' }}</span></div>
      <div class="panel-body bars">
        <div v-for="r in vram" :key="r.k" class="bar">
          <span class="bl">{{ r.label }}</span>
          <span class="track"><span class="fill" :style="{ width: r.w + '%' }" /></span>
          <span class="bv mono">{{ r.v.toFixed(0) }}</span>
        </div>
        <div v-if="!vram.length" class="faint">没有数据</div>
        <div v-if="m.vram && m.vram.unaccountedMb < 0" class="faint">Unity 部分估算比实际常驻的多 {{ fmt(-m.vram.unaccountedMb, 0) }} MB（缓冲池里的临时目标、多重采样、还没上传的贴图）</div>
        <div v-if="m.vram && m.vram.censusAgo != null" class="faint">Unity 部分按格式和尺寸估算，{{ fmt(m.vram.censusAgo, 0) }} 秒前统计（用时 {{ fmt(m.vram.censusMs, 0) }} ms）</div>
      </div>
    </section>

    <section class="panel">
      <div class="panel-head"><h3>桥的显存</h3><span class="faint mono">{{ m.memoryTotalMb != null ? fmt(m.memoryTotalMb, 0) + ' MB' : '' }}</span></div>
      <div class="panel-body bars">
        <div v-for="r in memory" :key="r.k" class="bar">
          <span class="bl">{{ r.label }}</span>
          <span class="track"><span class="fill alt" :style="{ width: r.w + '%' }" /></span>
          <span class="bv mono">{{ r.v.toFixed(0) }}</span>
        </div>
        <div v-if="!memory.length" class="faint">没有数据</div>
      </div>
    </section>

    <section class="panel wide">
      <div class="panel-head"><h3>光追各步骤（曲线）</h3><span class="faint">ms</span></div>
      <div class="panel-body"><Chart :series="stepSeries" :height="240" /></div>
    </section>
  </div>
</template>

<style scoped>
.grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 16px; }
.wide { grid-column: 1 / -1; }
.tiles { grid-column: 1 / -1; display: grid; grid-template-columns: repeat(auto-fit, minmax(150px, 1fr)); gap: 12px; }
.tile { padding: 14px 16px; }
.tl { font-size: 12px; }
.tv { font-size: 24px; font-weight: 650; margin-top: 4px; letter-spacing: -0.01em; }
.tv small { font-size: 12px; color: var(--text-faint); font-weight: 500; }
.ts { font-size: 11.5px; margin-top: 2px; }
.tile.warn .tv { color: var(--warn); }
.bars { display: flex; flex-direction: column; gap: 7px; }
.bar { display: grid; grid-template-columns: 92px minmax(0, 1fr) 56px; align-items: center; gap: 10px; font-size: 13px; }
.bl { color: var(--text-dim); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.track { height: 8px; border-radius: 6px; background: var(--line); overflow: hidden; }
.fill { display: block; height: 100%; border-radius: 6px; background: linear-gradient(90deg, var(--accent), #818cf8); transition: width 0.25s; }
.fill.alt { background: linear-gradient(90deg, #34d399, #2dd4bf); }
.bv { text-align: right; color: var(--text); }
@media (max-width: 900px) { .grid { grid-template-columns: 1fr; } }
</style>
