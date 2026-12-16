<script setup>
// Debugging: the game's picture as it is now (a JPEG taken at the frame's end, refreshed on a timer or by hand), the debug
// views (the ray-traced room and characters' _KKSU_RoomDebug, docs/ARCHITECTURE.md §6; the skin's own), and every
// debug-layer setting by its config section.
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import SettingRow from '../components/SettingRow.vue'
import { api } from '../api.js'
import { ROOM_VIEWS, SKIN_VIEWS, metaOf, state } from '../store.js'

// the picture
const every = ref(0)
const width = ref(1280)
const src = ref('')
const takenAt = ref('')
const loading = ref(false)
const shotError = ref('')
let timer = 0

// one request a picture: fetched as a blob (the old one is let go when the new one is in, so the view never blanks)
async function shoot() {
  if (loading.value) return
  loading.value = true
  try {
    const res = await fetch(api.screenshotUrl(width.value))
    if (!res.ok) throw new Error(res.status + ' ' + res.statusText)
    const url = URL.createObjectURL(await res.blob())
    if (src.value) URL.revokeObjectURL(src.value)
    src.value = url
    takenAt.value = new Date().toLocaleTimeString()
    shotError.value = ''
  } catch (e) {
    shotError.value = '拍不到画面：' + e.message
  } finally {
    loading.value = false
  }
}

function schedule() {
  clearInterval(timer)
  if (every.value > 0) timer = setInterval(shoot, every.value)
}
watch(every, schedule)
watch(width, shoot)
onBeforeUnmount(() => {
  clearInterval(timer)
  if (src.value) URL.revokeObjectURL(src.value)
})
shoot()

// the debug views
const room = ref(0)
const roomError = ref('')
api.debugView().then((r) => { room.value = r.room }).catch(() => {})
async function setRoom(i) {
  roomError.value = ''
  try {
    room.value = (await api.setDebugView(i)).room
    setTimeout(shoot, 250)
  } catch (e) {
    roomError.value = e.message
  }
}

const skinSetting = computed(() => state.settings.find((s) => s.section === 'Skin' && s.key === 'Debug view'))
async function setSkin(i) {
  const s = skinSetting.value
  if (!s) return
  try {
    s.value = (await api.set(s.section, s.key, i)).value
    setTimeout(shoot, 250)
  } catch {
    // the row in the list below shows the error when set there
  }
}

// debug-layer settings by section
const query = ref('')
const open = ref(new Set())
const debugSections = computed(() => {
  const q = query.value.trim().toLowerCase()
  const bySection = new Map()
  for (const s of state.settings) {
    const m = metaOf(s)
    if (state.meta.size && (!m || m.layer !== 'debug')) continue
    if (s === skinSetting.value) continue
    if (q && ![s.key, s.section, s.description].some((x) => x && x.toLowerCase().includes(q))) continue
    if (!bySection.has(s.section)) bySection.set(s.section, [])
    bySection.get(s.section).push(s)
  }
  return [...bySection.entries()].sort((a, b) => a[0].localeCompare(b[0])).map(([section, rows]) => ({ section, rows }))
})
function toggle(section) {
  const next = new Set(open.value)
  next.has(section) ? next.delete(section) : next.add(section)
  open.value = next
}
</script>

<template>
  <div class="grid">
    <section class="panel shot">
      <div class="panel-head">
        <h3>游戏画面</h3>
        <div class="tools">
          <select v-model.number="every" class="input">
            <option :value="0">手动刷新</option>
            <option :value="2000">每 2 秒</option>
            <option :value="1000">每秒</option>
            <option :value="500">每 0.5 秒</option>
          </select>
          <select v-model.number="width" class="input">
            <option :value="640">640 宽</option>
            <option :value="1280">1280 宽</option>
            <option :value="1920">1920 宽</option>
            <option :value="3840">原尺寸（最大 3840）</option>
          </select>
          <button class="btn primary" :disabled="loading" @click="shoot">{{ loading ? '拍摄中…' : '拍一张' }}</button>
          <a v-if="src" class="btn ghost save" :href="src" :download="'kksrt-' + Date.now() + '.jpg'">保存</a>
        </div>
      </div>
      <div class="panel-body">
        <div class="frame">
          <img v-if="src" :src="src" alt="游戏当前画面" />
          <div v-else class="faint none">{{ shotError || '还没有画面' }}</div>
        </div>
        <div class="faint meta">
          <span>{{ takenAt ? '拍摄于 ' + takenAt : '' }}</span>
          <span v-if="shotError" class="bad">{{ shotError }}</span>
          <span>画面在一帧的末尾拍下，含游戏里的界面。部分调试图上下颠倒。</span>
        </div>
      </div>
    </section>

    <section class="panel views">
      <div class="panel-head"><h3>光追调试视图（房间与人物）</h3><span class="faint">不保存</span></div>
      <div class="panel-body">
        <div class="chips">
          <button v-for="(n, i) in ROOM_VIEWS" :key="i" class="opt" :class="{ on: room === i }" @click="setRoom(i)">
            <span class="mono faint">{{ i }}</span> {{ n }}
          </button>
        </div>
        <div v-if="roomError" class="bad small">{{ roomError }}</div>
      </div>
      <div class="panel-head"><h3>皮肤调试视图</h3><span class="faint">Skin · Debug view</span></div>
      <div class="panel-body">
        <div v-if="skinSetting" class="chips">
          <button v-for="(n, i) in SKIN_VIEWS" :key="i" class="opt" :class="{ on: Number(skinSetting.value) === i }" @click="setSkin(i)">
            <span class="mono faint">{{ i }}</span> {{ n }}
          </button>
        </div>
        <div v-else class="faint">皮肤系统没有载入</div>
      </div>
    </section>

    <section class="panel wide">
      <div class="panel-head">
        <h3>调试设置</h3>
        <input v-model="query" class="input find" placeholder="筛选调试设置" />
      </div>
      <div class="panel-body">
        <div v-for="g in debugSections" :key="g.section" class="sec">
          <button class="sec-head" @click="toggle(g.section)">
            <svg viewBox="0 0 24 24" :class="{ open: open.has(g.section) || query }"><path d="m9 6 6 6-6 6" /></svg>
            <span>{{ g.section }}</span><span class="faint">{{ g.rows.length }}</span>
          </button>
          <div v-if="open.has(g.section) || query" class="sec-body">
            <SettingRow v-for="s in g.rows" :key="s.section + s.key" :s="s" compact />
          </div>
        </div>
        <div v-if="!debugSections.length" class="faint">没有调试设置</div>
      </div>
    </section>
  </div>
</template>

<style scoped>
.grid { display: grid; grid-template-columns: minmax(0, 1.6fr) minmax(300px, 1fr); gap: 16px; align-items: start; }
.wide { grid-column: 1 / -1; }
.tools { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }
.tools .input { height: 32px; }
.save { display: inline-flex; align-items: center; text-decoration: none; }
.frame { border-radius: 10px; overflow: hidden; background: #000; aspect-ratio: 16 / 9; display: grid; place-items: center; max-width: 100%; }
.frame img { width: 100%; height: 100%; object-fit: contain; display: block; }
.none { padding: 40px; }
.meta { display: flex; flex-wrap: wrap; gap: 6px 16px; font-size: 12px; margin-top: 8px; }
.bad { color: var(--bad); }
.small { font-size: 12px; margin-top: 6px; }
.chips { display: flex; flex-wrap: wrap; gap: 6px; }
.opt { height: 28px; padding: 0 10px; border-radius: 8px; border: 1px solid var(--line-strong); background: var(--bg-elev); cursor: pointer; font-size: 12.5px; }
.opt:hover { border-color: var(--accent); }
.opt.on { background: var(--accent); border-color: transparent; color: #04111d; font-weight: 600; }
.opt.on .faint { color: inherit; opacity: 0.7; }
.find { height: 30px; width: 220px; }
.sec { border-top: 1px solid var(--line); }
.sec:first-child { border-top: 0; }
.sec-head { display: flex; align-items: center; gap: 8px; width: 100%; height: 38px; border: 0; background: transparent; cursor: pointer; padding: 0 4px; font-weight: 550; }
.sec-head svg { width: 16px; height: 16px; fill: none; stroke: var(--text-faint); stroke-width: 2; transition: transform 0.15s; }
.sec-head svg.open { transform: rotate(90deg); }
.sec-body { padding: 0 8px 8px 28px; }
@media (max-width: 1000px) { .grid { grid-template-columns: 1fr; } }
</style>
