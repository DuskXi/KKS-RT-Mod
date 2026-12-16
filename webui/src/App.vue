<script setup>
// The console's frame: the pages on the left, the connection's state on top. The page in the address (#overview ...) so a
// reload keeps it.
import { computed, onMounted, ref } from 'vue'
import { connection } from './api.js'
import { start, state } from './store.js'
import Overview from './pages/Overview.vue'
import Settings from './pages/Settings.vue'
import Debug from './pages/Debug.vue'
import Logs from './pages/Logs.vue'
import Dumps from './pages/Dumps.vue'

const pages = [
  { id: 'overview', label: '概览', icon: 'M3 13h4v8H3zM10 3h4v18h-4zM17 9h4v12h-4z', component: Overview },
  { id: 'settings', label: '设置', icon: 'M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8zm9 4-2.1-.7-.6-1.5 1-2-1.6-1.6-2 1-1.5-.6L13.5 3h-3l-.7 2.1-1.5.6-2-1L4.7 6.3l1 2-.6 1.5L3 10.5v3l2.1.7.6 1.5-1 2 1.6 1.6 2-1 1.5.6.7 2.1h3l.7-2.1 1.5-.6 2 1 1.6-1.6-1-2 .6-1.5L21 13.5z', component: Settings },
  { id: 'debug', label: '调试', icon: 'M8 4h8M9 4v3m6-3v3M6 10h12M7 10v6a5 5 0 0 0 10 0v-6M3 13h3m12 0h3M4 19l3-2m13 2-3-2', component: Debug },
  { id: 'dumps', label: '转储', icon: 'M12 4v10m0 0-4-4m4 4 4-4M5 19h14', component: Dumps },
  { id: 'logs', label: '日志', icon: 'M5 5h14M5 10h14M5 15h9M5 20h6', component: Logs },
]

const current = ref((location.hash || '#overview').slice(1))
const page = computed(() => pages.find((p) => p.id === current.value) || pages[0])
function go(id) {
  current.value = id
  history.replaceState(null, '', '#' + id)
}

const status = computed(() => {
  if (connection.state === 'live') return { text: '已连接', cls: 'good' }
  if (connection.state === 'reconnecting') return { text: '重连中', cls: 'warn' }
  return { text: '连接中', cls: '' }
})

window.addEventListener('hashchange', () => { current.value = (location.hash || '#overview').slice(1) })
onMounted(start)
</script>

<template>
  <div class="shell">
    <aside class="nav panel">
      <div class="brand">
        <svg viewBox="0 0 32 32" aria-hidden="true"><circle cx="16" cy="16" r="13" fill="var(--accent)" /><circle cx="16" cy="16" r="6" fill="var(--bg)" /></svg>
        <div>
          <div class="name">KKS RT Bridge</div>
          <div class="ver faint mono">{{ state.info ? state.info.version + ' · ' + (state.info.build === 'release' ? '发布版' : '开发版') : '—' }}</div>
        </div>
      </div>
      <nav>
        <button v-for="p in pages" :key="p.id" class="item" :class="{ on: p.id === page.id }" @click="go(p.id)">
          <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="p.icon" /></svg>
          <span>{{ p.label }}</span>
        </button>
      </nav>
      <div class="foot">
        <span class="chip" :class="status.cls">{{ status.text }}</span>
      </div>
    </aside>
    <main class="main">
      <div v-if="connection.error" class="banner">{{ connection.error }}</div>
      <div v-if="state.settingsError && !state.info" class="banner bad">
        连不上游戏：{{ state.settingsError }}。请从游戏里的按钮打开本页（网址里带令牌）。
      </div>
      <!-- 2026-12-12: why super resolution does not run, what to do (UpscaleDiagnosis.cs) -->
      <div v-if="state.latest && state.latest.notice" class="banner lines">{{ state.latest.notice }}</div>
      <component :is="page.component" />
    </main>
  </div>
</template>

<style scoped>
.shell { display: grid; grid-template-columns: 216px minmax(0, 1fr); gap: 16px; height: 100%; padding: 16px; }
.nav { display: flex; flex-direction: column; padding: 14px 10px; }
.brand { display: flex; align-items: center; gap: 10px; padding: 4px 8px 18px; }
.brand svg { width: 30px; height: 30px; flex: none; }
.name { font-weight: 650; letter-spacing: 0.01em; }
.ver { font-size: 11px; }
nav { display: flex; flex-direction: column; gap: 4px; }
.item {
  display: flex; align-items: center; gap: 10px; height: 38px; padding: 0 12px; border: 0; border-radius: 10px;
  background: transparent; color: var(--text-dim); cursor: pointer; text-align: left; transition: background 0.15s, color 0.15s;
}
.item svg { width: 18px; height: 18px; fill: none; stroke: currentColor; stroke-width: 1.7; stroke-linecap: round; stroke-linejoin: round; }
.item:hover { background: var(--accent-soft); color: var(--text); }
.item.on { background: var(--accent-soft); color: var(--accent); font-weight: 600; }
.foot { margin-top: auto; padding: 8px; }
.main { min-width: 0; overflow: auto; padding-right: 4px; }
.banner { margin-bottom: 12px; padding: 10px 14px; border-radius: 10px; background: rgba(251, 191, 36, 0.12); color: var(--warn); }
.banner.lines { white-space: pre-line; overflow-wrap: anywhere; }
.banner.bad { background: rgba(248, 113, 113, 0.12); color: var(--bad); }
@media (max-width: 760px) {
  .shell { grid-template-columns: 1fr; padding: 10px; }
  .nav { flex-direction: row; align-items: center; padding: 8px; }
  .brand { padding: 0 8px 0 0; }
  .brand .ver { display: none; }
  nav { flex-direction: row; overflow-x: auto; }
  .foot { margin: 0 0 0 auto; padding: 0; }
}
</style>
