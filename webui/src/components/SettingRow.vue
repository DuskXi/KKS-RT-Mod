<script setup>
// One setting: its name (the Chinese label when the layer file has one, else the key), what it does, and a control for its
// type. A change goes to the game at once (sliders when let go, numbers on Enter or leaving the box); the game's answer is
// what the row then shows.
import { computed, ref, watch } from 'vue'
import { api } from '../api.js'
import { LAYER_LABELS, STYLE_LABELS, metaOf, needOf } from '../store.js'

const props = defineProps({ s: { type: Object, required: true }, compact: { type: Boolean, default: false } })

const meta = computed(() => metaOf(props.s))
const need = computed(() => needOf(props.s))
const label = computed(() => (meta.value && meta.value.label_zh) || props.s.key)
const tip = computed(() => (meta.value && meta.value.tooltip_zh) || props.s.description || '')
const changed = computed(() => props.s.value !== props.s.default)
const busy = ref(false)
const error = ref('')
const draft = ref(props.s.value)
watch(() => props.s.value, (v) => { draft.value = v })

const isNumber = computed(() => props.s.type === 'int' || props.s.type === 'float')
const hasRange = computed(() => isNumber.value && props.s.min != null && props.s.max != null)
const step = computed(() => {
  if (props.s.type === 'int') return 1
  const span = hasRange.value ? props.s.max - props.s.min : 1
  return span <= 0 ? 0.01 : Math.pow(10, Math.floor(Math.log10(span)) - 2)
})
const choices = computed(() => props.s.choices || [])

async function send(value) {
  if (String(value) === props.s.value) return
  busy.value = true
  error.value = ''
  try {
    const r = await api.set(props.s.section, props.s.key, value)
    props.s.value = r.value
  } catch (e) {
    error.value = e.message
    draft.value = props.s.value
  } finally {
    busy.value = false
  }
}

async function reset() {
  busy.value = true
  error.value = ''
  try {
    const r = await api.reset(props.s.section, props.s.key)
    props.s.value = r.value
  } catch (e) {
    error.value = e.message
  } finally {
    busy.value = false
  }
}

function number(v) {
  const n = Number(v)
  if (!Number.isFinite(n)) return props.s.value
  const clamped = hasRange.value ? Math.min(props.s.max, Math.max(props.s.min, n)) : n
  return props.s.type === 'int' ? String(Math.round(clamped)) : String(Math.round(clamped * 1e6) / 1e6)
}
</script>

<template>
  <div class="row" :class="{ changed, busy, compact, idle: !!need }">
    <div class="text">
      <div class="name">
        <span>{{ label }}</span>
        <span v-if="meta && meta.layer && !compact" class="layer" :class="meta.layer">{{ LAYER_LABELS[meta.layer] }}</span>
        <span v-if="meta && meta.styles && !compact" class="layer" title="只在这些着色器里起作用">{{ meta.styles.map((x) => STYLE_LABELS[x] || x).join('、') }}</span>
        <span v-if="changed" class="dot" title="已改动（不是默认值）" />
      </div>
      <div v-if="tip && !compact" class="tip">{{ tip }}</div>
      <div class="key faint mono">{{ s.section }} · {{ s.key }}</div>
      <div v-if="need" class="tip">只在“{{ need.name }}”选 {{ need.value }} 时起作用</div>
      <div v-if="error" class="err">{{ error }}</div>
    </div>

    <div class="ctl">
      <label v-if="s.type === 'bool'" class="switch">
        <input type="checkbox" :checked="s.value === 'true'" :disabled="busy" @change="send($event.target.checked ? 'true' : 'false')" />
        <span class="knob" />
      </label>

      <template v-else-if="isNumber">
        <input v-if="hasRange" class="range" type="range" :min="s.min" :max="s.max" :step="step" :value="draft"
          @input="draft = $event.target.value" @change="send(number($event.target.value))" />
        <input class="input num mono" :value="draft" @keydown.enter="send(number($event.target.value))" @blur="send(number($event.target.value))" />
      </template>

      <select v-else-if="choices.length" class="input sel" :value="s.value" :disabled="busy" @change="send($event.target.value)">
        <option v-for="c in choices" :key="c" :value="c">{{ c }}</option>
      </select>

      <input v-else class="input txt mono" :value="draft" @keydown.enter="send($event.target.value)" @blur="send($event.target.value)" />

      <button class="reset" :disabled="!changed || busy" :title="'恢复默认：' + s.default" @click="reset">
        <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 12a8 8 0 1 0 2.4-5.7M4 4v5h5" /></svg>
      </button>
    </div>
  </div>
</template>

<style scoped>
.row { display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: 16px; align-items: center; padding: 11px 0; border-top: 1px solid var(--line); }
.row:first-child { border-top: 0; }
.row.busy { opacity: 0.6; }
.row.idle .ctl { opacity: 0.4; pointer-events: none; }
.row.compact { padding: 7px 0; }
.text { min-width: 0; }
.name { display: flex; align-items: center; gap: 8px; font-weight: 550; }
.tip { color: var(--text-dim); font-size: 12.5px; margin-top: 2px; }
.key { font-size: 11px; margin-top: 2px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.err { color: var(--bad); font-size: 12px; margin-top: 2px; }
.dot { width: 7px; height: 7px; border-radius: 50%; background: var(--accent); flex: none; }
.layer { font-size: 10.5px; font-weight: 500; padding: 1px 7px; border-radius: 999px; background: var(--line); color: var(--text-dim); }
.layer.feature { background: rgba(52, 211, 153, 0.14); color: var(--good); }
.layer.quality { background: var(--accent-soft); color: var(--accent); }
.layer.debug { background: rgba(251, 191, 36, 0.12); color: var(--warn); }
.ctl { display: flex; align-items: center; gap: 10px; }
.range { width: 180px; accent-color: var(--accent); }
.compact .range { width: 120px; }
.compact .num { width: 72px; }
.num { width: 88px; text-align: right; }
.sel { min-width: 160px; max-width: 260px; }
.txt { width: 220px; }
.reset { width: 30px; height: 30px; display: grid; place-items: center; border: 0; border-radius: 8px; background: transparent; color: var(--text-faint); cursor: pointer; }
.reset:hover:not(:disabled) { background: var(--accent-soft); color: var(--accent); }
.reset:disabled { opacity: 0.25; cursor: default; }
.reset svg { width: 16px; height: 16px; fill: none; stroke: currentColor; stroke-width: 2; stroke-linecap: round; stroke-linejoin: round; }

.switch { position: relative; width: 42px; height: 24px; flex: none; cursor: pointer; }
.switch input { position: absolute; inset: 0; opacity: 0; margin: 0; cursor: pointer; }
.knob { position: absolute; inset: 0; border-radius: 999px; background: var(--line-strong); transition: background 0.18s; pointer-events: none; }
.knob::after { content: ''; position: absolute; top: 3px; left: 3px; width: 18px; height: 18px; border-radius: 50%; background: var(--text); transition: transform 0.18s; }
.switch input:checked + .knob { background: var(--accent); }
.switch input:checked + .knob::after { transform: translateX(18px); background: #04111d; }
.switch input:focus-visible + .knob { box-shadow: 0 0 0 3px var(--accent-soft); }

@media (max-width: 640px) {
  .row { grid-template-columns: 1fr; gap: 8px; }
  .range { width: 100%; flex: 1; }
}
</style>
