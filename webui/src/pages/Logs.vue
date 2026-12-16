<script setup>
// The BepInEx log as it comes in (every plugin's, not only this one's), filtered by level, source and text. The newest
// 1500 matching lines are drawn; "暂停" freezes the view while the log keeps coming in underneath.
import { computed, nextTick, ref, watch } from 'vue'
import { state } from '../store.js'

const SHOWN = 1500
const RANK = { Fatal: 0, Error: 1, Warning: 2, Message: 3, Info: 4, Debug: 5 }
const LEVEL_LABELS = { Fatal: '致命', Error: '错误', Warning: '警告', Message: '消息', Info: '信息', Debug: '调试' }

const level = ref(4)
const source = ref('')
const query = ref('')
const follow = ref(true)
const paused = ref(false)
const frozen = ref([])
const list = ref(null)
const copied = ref(false)

function rankOf(l) {
  // BepInEx levels are flags; "Error, Warning" and the like rank by the worst
  let best = 9
  for (const part of String(l || '').split(/[,\s]+/)) if (part in RANK) best = Math.min(best, RANK[part])
  return best === 9 ? 4 : best
}

const sources = computed(() => [...new Set(state.logs.map((l) => l.source))].sort())
const all = computed(() => (paused.value ? frozen.value : state.logs))
const lines = computed(() => {
  const q = query.value.trim().toLowerCase()
  const out = []
  for (let i = all.value.length - 1; i >= 0 && out.length < SHOWN; i--) {
    const l = all.value[i]
    if (rankOf(l.level) > level.value) continue
    if (source.value && l.source !== source.value) continue
    if (q && !String(l.text).toLowerCase().includes(q)) continue
    out.push(l)
  }
  return out.reverse()
})
const counts = computed(() => {
  let warn = 0
  let err = 0
  for (const l of state.logs) {
    const r = rankOf(l.level)
    if (r <= 1) err++
    else if (r === 2) warn++
  }
  return { warn, err }
})

watch(paused, (p) => { if (p) frozen.value = state.logs.slice() })
watch(() => lines.value.length && lines.value[lines.value.length - 1], async () => {
  if (!follow.value || paused.value) return
  await nextTick()
  if (list.value) list.value.scrollTop = list.value.scrollHeight
})

function onScroll() {
  const el = list.value
  if (el) follow.value = el.scrollHeight - el.scrollTop - el.clientHeight < 40
}

async function copy() {
  const text = lines.value.map((l) => `[${l.time}] [${l.level}] [${l.source}] ${l.text}`).join('\n')
  try {
    await navigator.clipboard.writeText(text)
    copied.value = true
    setTimeout(() => { copied.value = false }, 1500)
  } catch {
    // the clipboard refused (not a secure context in some browsers): nothing to do but say so
    copied.value = false
  }
}

function cls(l) {
  const r = rankOf(l.level)
  return r <= 1 ? 'err' : r === 2 ? 'warn' : r >= 5 ? 'dbg' : ''
}
</script>

<template>
  <div class="page">
    <div class="bar panel">
      <select v-model.number="level" class="input">
        <option :value="5">全部级别</option>
        <option :value="4">信息及以上</option>
        <option :value="2">警告及以上</option>
        <option :value="1">只看错误</option>
      </select>
      <select v-model="source" class="input src">
        <option value="">全部来源</option>
        <option v-for="s in sources" :key="s" :value="s">{{ s }}</option>
      </select>
      <input v-model="query" class="input q" placeholder="搜索日志文字" />
      <span class="chip warn">警告 {{ counts.warn }}</span>
      <span class="chip bad">错误 {{ counts.err }}</span>
      <div class="right">
        <button class="btn ghost" @click="paused = !paused">{{ paused ? '继续' : '暂停' }}</button>
        <button class="btn ghost" @click="copy">{{ copied ? '已复制' : '复制所显示的' }}</button>
      </div>
    </div>

    <div ref="list" class="panel log mono" @scroll="onScroll">
      <div v-for="(l, i) in lines" :key="i" class="line" :class="cls(l)">
        <span class="t">{{ l.time }}</span>
        <span class="lv">{{ LEVEL_LABELS[String(l.level).split(',')[0].trim()] || l.level }}</span>
        <span class="s">{{ l.source }}</span>
        <span class="x">{{ l.text }}</span>
      </div>
      <div v-if="!lines.length" class="faint empty">没有符合条件的日志</div>
    </div>
    <div class="foot faint">
      显示 {{ lines.length }} 行（最多 {{ SHOWN }}），共收到 {{ state.logs.length }} 行。
      <button v-if="!follow" class="link" @click="follow = true; list.scrollTop = list.scrollHeight">跳到最新</button>
    </div>
  </div>
</template>

<style scoped>
.page { display: flex; flex-direction: column; gap: 12px; height: calc(100vh - 32px); min-height: 400px; }
.bar { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; padding: 12px 14px; }
.src { max-width: 220px; }
.q { flex: 1 1 200px; }
.right { margin-left: auto; display: flex; gap: 8px; }
.log { flex: 1; overflow: auto; padding: 8px 0; font-size: 12px; line-height: 1.55; }
.line { display: grid; grid-template-columns: 70px 42px 150px minmax(0, 1fr); gap: 10px; padding: 1px 14px; }
.line:hover { background: var(--accent-soft); }
.t { color: var(--text-faint); }
.lv { color: var(--text-dim); }
.s { color: var(--text-faint); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.x { white-space: pre-wrap; word-break: break-word; }
.line.warn .lv, .line.warn .x { color: var(--warn); }
.line.err .lv, .line.err .x { color: var(--bad); }
.line.dbg .x { color: var(--text-dim); }
.empty { padding: 24px; text-align: center; font-family: var(--sans); }
.foot { font-size: 12px; display: flex; gap: 12px; align-items: center; }
.link { border: 0; background: none; color: var(--accent); cursor: pointer; padding: 0; }
@media (max-width: 760px) {
  .page { height: auto; }
  .log { max-height: 70vh; }
  .line { grid-template-columns: 62px minmax(0, 1fr); }
  .lv, .s { display: none; }
}
</style>
