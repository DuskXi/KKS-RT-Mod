<script setup>
// A live line chart over the shared history (uPlot: fast enough for ten updates a second with a minute of points).
// series: [{ label, color, values: (history) => array, unit }]
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import uPlot from 'uplot'
import { history } from '../store.js'

const props = defineProps({
  series: { type: Array, required: true },
  height: { type: Number, default: 200 },
  unit: { type: String, default: 'ms' },
  min: { type: Number, default: 0 },
})

const host = ref(null)
let plot = null
let observer = null

function cssVar(name) {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim()
}

function data() {
  const h = history.value
  const t0 = h.t.length ? h.t[h.t.length - 1] : 0
  return [h.t.map((t) => t - t0), ...props.series.map((s) => s.values(h))]
}

function build() {
  if (plot) plot.destroy()
  const grid = { stroke: cssVar('--line'), width: 1 }
  const axis = { stroke: cssVar('--text-faint'), grid, ticks: { stroke: cssVar('--line'), width: 1 }, font: '11px ' + cssVar('--mono') }
  plot = new uPlot(
    {
      width: host.value.clientWidth,
      height: props.height,
      padding: [8, 8, 0, 0],
      cursor: { drag: { x: false, y: false }, points: { size: 6 } },
      legend: { show: true, live: true },
      scales: { x: { time: false }, y: { range: (u, lo, hi) => [Math.min(props.min, lo), hi > 0 ? hi * 1.15 : 1] } },
      axes: [
        {
          ...axis,
          values: (u, v) => {
            const digits = v.length > 1 && Math.abs(v[1] - v[0]) < 1 ? 1 : 0
            return v.map((x) => (Math.abs(x) < 1e-6 ? '现在' : x.toFixed(digits) + ' s'))
          },
        },
        { ...axis, size: 48, values: (u, v) => v.map((x) => x.toFixed(x < 10 ? 1 : 0)) },
      ],
      series: [
        { label: '时间', value: (u, v) => (v == null ? '' : v.toFixed(1) + ' s') },
        ...props.series.map((s) => ({
          label: s.label,
          stroke: s.color,
          width: 1.6,
          fill: s.fill || undefined,
          points: { show: false },
          value: (u, v) => (v == null ? '—' : v.toFixed(2) + ' ' + (s.unit || props.unit)),
        })),
      ],
    },
    data(),
    host.value,
  )
}

onMounted(() => {
  build()
  observer = new ResizeObserver(() => plot && plot.setSize({ width: host.value.clientWidth, height: props.height }))
  observer.observe(host.value)
})
watch(history, () => {
  if (!plot) return
  const d = data()
  plot.setData(d)
  // the legend shows the newest values while the mouse is not over the chart
  if (plot.cursor.left == null || plot.cursor.left < 0) plot.setLegend({ idx: d[0].length - 1 })
})
watch(() => props.series.map((s) => s.label).join('|'), () => build())
onBeforeUnmount(() => {
  observer && observer.disconnect()
  plot && plot.destroy()
})
</script>

<template>
  <div ref="host" class="chart" />
</template>

<style scoped>
.chart { width: 100%; min-width: 0; }
</style>
