<script setup>
// Every setting the plugin has, by category; inside a category each feature's switch with its sliders under it. "常用" shows
// the feature switches and the quality sliders, "调试" the rest (the debug layer, hidden from the in-game panel in the
// release), "全部" both. Without the layer file the page falls back to the config's own sections.
import { computed, ref } from 'vue'
import SettingRow from '../components/SettingRow.vue'
import { CATEGORY_LABELS, STYLE_LABELS, inStyle, loadSettings, metaOf, state, styleNow } from '../store.js'

const query = ref('')
const layer = ref(state.info && state.info.build === 'release' ? 'common' : 'all')
const category = ref('')
const onlyChanged = ref(false)
const otherStyles = ref(false) // 2026-12-13: what only other rendering styles use, listed too
const style = computed(styleNow)

const hasMeta = computed(() => state.meta.size > 0)

function layerOf(s) {
  const m = metaOf(s)
  return m ? m.layer : 'debug'
}

function matches(s) {
  if (onlyChanged.value && s.value === s.default) return false
  if (!otherStyles.value && !inStyle(s, style.value)) return false
  if (hasMeta.value) {
    const l = layerOf(s)
    if (layer.value === 'common' && l === 'debug') return false
    if (layer.value === 'debug' && l !== 'debug') return false
  }
  const q = query.value.trim().toLowerCase()
  if (!q) return true
  const m = metaOf(s)
  return [s.key, s.section, s.description, m && m.label_zh, m && m.tooltip_zh, m && m.feature_id]
    .some((x) => x && String(x).toLowerCase().includes(q))
}

const visible = computed(() => state.settings.filter(matches))

// category → feature groups (switch first, then its sliders) → loose rows
const groups = computed(() => {
  const byCat = new Map()
  for (const s of visible.value) {
    const m = metaOf(s)
    const cat = hasMeta.value ? (m && m.category) || 'other' : s.section
    if (!byCat.has(cat)) byCat.set(cat, { id: cat, features: new Map(), loose: [] })
    const g = byCat.get(cat)
    const fid = m && m.feature_id
    if (fid) {
      if (!g.features.has(fid)) g.features.set(fid, [])
      g.features.get(fid).push(s)
    } else g.loose.push(s)
  }
  const order = Object.keys(CATEGORY_LABELS)
  const rank = (s) => ({ feature: 0, quality: 1, debug: 2 }[layerOf(s)] ?? 3)
  return [...byCat.values()]
    .sort((a, b) => (hasMeta.value ? order.indexOf(a.id) - order.indexOf(b.id) : a.id.localeCompare(b.id)))
    .map((g) => ({
      id: g.id,
      label: CATEGORY_LABELS[g.id] || g.id,
      count: g.loose.length + [...g.features.values()].reduce((n, f) => n + f.length, 0),
      features: [...g.features.entries()].map(([id, rows]) => ({ id, rows: rows.slice().sort((a, b) => rank(a) - rank(b)) })),
      loose: g.loose.slice().sort((a, b) => rank(a) - rank(b)),
    }))
})

const shown = computed(() => (category.value ? groups.value.filter((g) => g.id === category.value) : groups.value))
const otherCount = computed(() => state.settings.filter((s) => !inStyle(s, style.value)).length)
const changedCount = computed(() => state.settings.filter((s) => s.value !== s.default).length)
</script>

<template>
  <div class="page">
    <div class="bar panel">
      <div class="search">
        <svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" /></svg>
        <input v-model="query" class="input" placeholder="搜索设置（中文名、键名、说明）" />
      </div>
      <div v-if="hasMeta" class="seg">
        <button :class="{ on: layer === 'common' }" @click="layer = 'common'">常用</button>
        <button :class="{ on: layer === 'debug' }" @click="layer = 'debug'">调试</button>
        <button :class="{ on: layer === 'all' }" @click="layer = 'all'">全部</button>
      </div>
      <label class="check"><input v-model="onlyChanged" type="checkbox" /> 只看改过的 <span class="faint">({{ changedCount }})</span></label>
      <label v-if="otherCount" class="check" :title="'现在的着色器：' + (STYLE_LABELS[style] || style)"><input v-model="otherStyles" type="checkbox" /> 也列其他着色器的 <span class="faint">({{ otherCount }})</span></label>
      <button class="btn ghost" @click="loadSettings">刷新</button>
    </div>

    <div class="cats">
      <button class="chip" :class="{ off: category }" @click="category = ''">全部分类</button>
      <button v-for="g in groups" :key="g.id" class="chip" :class="{ off: category !== g.id }" @click="category = category === g.id ? '' : g.id">
        {{ g.label }} <span class="n">{{ g.count }}</span>
      </button>
    </div>

    <div v-if="!state.settings.length" class="panel empty faint">{{ state.settingsError || '正在读取设置…' }}</div>
    <div v-else-if="!shown.length" class="panel empty faint">没有符合条件的设置</div>

    <section v-for="g in shown" :key="g.id" class="panel cat">
      <div class="panel-head"><h3>{{ g.label }}</h3><span class="faint">{{ g.count }} 项</span></div>
      <div class="panel-body">
        <div v-for="f in g.features" :key="f.id" class="feature">
          <SettingRow v-for="s in f.rows" :key="s.section + s.key" :s="s" />
        </div>
        <div v-if="g.loose.length" class="loose">
          <SettingRow v-for="s in g.loose" :key="s.section + s.key" :s="s" />
        </div>
      </div>
    </section>
  </div>
</template>

<style scoped>
.page { display: flex; flex-direction: column; gap: 14px; }
.bar { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; padding: 12px 14px; position: sticky; top: 0; z-index: 2; }
.search { position: relative; flex: 1 1 260px; display: flex; }
.search svg { position: absolute; left: 10px; top: 9px; width: 16px; height: 16px; fill: none; stroke: var(--text-faint); stroke-width: 2; stroke-linecap: round; }
.search .input { flex: 1; padding-left: 34px; }
.seg { display: inline-flex; padding: 3px; border-radius: 10px; background: var(--bg-elev); border: 1px solid var(--line-strong); }
.seg button { height: 26px; padding: 0 12px; border: 0; border-radius: 7px; background: transparent; color: var(--text-dim); cursor: pointer; }
.seg button.on { background: var(--accent); color: #04111d; font-weight: 600; }
.check { display: inline-flex; align-items: center; gap: 6px; color: var(--text-dim); cursor: pointer; user-select: none; }
.check input { accent-color: var(--accent); }
.cats { display: flex; flex-wrap: wrap; gap: 8px; }
.cats .chip { border: 0; cursor: pointer; }
.cats .chip.off { background: var(--panel); color: var(--text-dim); border: 1px solid var(--line); }
.cats .n { opacity: 0.6; font-size: 11px; }
.empty { padding: 28px; text-align: center; }
.feature { padding: 4px 14px; margin: 8px 0; border-radius: 12px; background: var(--accent-soft); background: color-mix(in srgb, var(--bg-elev) 55%, transparent); border: 1px solid var(--line); }
.feature :deep(.row:not(:first-child)) { padding-left: 14px; }
.loose { padding: 0 2px; }
</style>
