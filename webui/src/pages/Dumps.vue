<script setup>
// Dumps (managed/Diagnostics/Dumps.cs): performance dumps by hand or by trigger (a long frame, slow frames in a row, a low mean
// frame rate), render dumps (the picture, each chosen debug view, the bridge's textures as EXR, the scene record), and the
// dumps on disk under their size limit. The list is read again every 1.5 s while this page is open.
import { computed, onBeforeUnmount, ref } from 'vue'
import SettingRow from '../components/SettingRow.vue'
import { api } from '../api.js'
import { ROOM_VIEWS, SKIN_VIEWS, state } from '../store.js'

const info = ref(null)
const error = ref('')
const note = ref('')
const busy = ref(false)
const message = ref('')
const open = ref(new Set())
const confirming = ref('')

async function refresh() {
  try {
    info.value = await api.dumps()
    error.value = ''
  } catch (e) {
    error.value = e.message
  }
}
refresh()
const timer = setInterval(refresh, 1500)
onBeforeUnmount(() => clearInterval(timer))

const entry = (key) => state.settings.find((s) => s.section === 'Dumps' && s.key === key)
const auto = computed(() => entry('Automatic performance dumps'))
const triggers = [
  { on: 'Trigger: one long frame', values: ['Long frame (ms)'], label: '单帧过长', tip: '一帧超过设定时间（卡顿）' },
  { on: 'Trigger: slow frames in a row', values: ['Slow frame (ms)', 'Slow for at least (s)'], label: '持续掉帧', tip: '每一帧都超过设定时间，并维持设定的秒数' },
  { on: 'Trigger: low mean frame rate', values: ['Mean frame rate below (fps)', 'Mean over (s)'], label: '平均帧率过低', tip: '一段时间内的平均帧率低于设定值' },
]
const general = ['Seconds recorded after a trigger', 'Least seconds between automatic dumps', 'Automatic dumps per session at most', 'Picture in performance dumps']

async function perfNow() {
  busy.value = true
  message.value = ''
  try {
    const r = await api.dumpPerf(note.value.trim())
    message.value = r.ok ? '已开始：' + r.name : r.error
    if (r.ok) note.value = ''
    refresh()
  } catch (e) {
    message.value = e.message
  } finally {
    busy.value = false
  }
}

// render dumps: which views
const roomPick = ref(new Set(ROOM_VIEWS.map((_, i) => i).filter((i) => i > 0)))
const skinPick = ref(new Set())
const textures = ref(true)
function toggle(set, i) {
  const next = new Set(set.value)
  next.has(i) ? next.delete(i) : next.add(i)
  set.value = next
}
function all(set, names, on) {
  set.value = on ? new Set(names.map((_, i) => i).filter((i) => i > 0)) : new Set()
}
const renderMessage = ref('')
async function renderNow() {
  renderMessage.value = ''
  try {
    const r = await api.dumpRender({ room: [...roomPick.value].sort((a, b) => a - b), skin: [...skinPick.value].sort((a, b) => a - b), textures: textures.value })
    renderMessage.value = r.ok ? '已开始：' + r.name : r.error
    refresh()
  } catch (e) {
    renderMessage.value = e.message
  }
}
const frames = computed(() => entry('Render dump: frames per view'))
const estimate = computed(() => {
  const n = 1 + roomPick.value.size + skinPick.value.size
  const f = frames.value ? Number(frames.value.value) : 12
  return n + ' 张图，约 ' + Math.ceil((n * (f + 2)) / 30) + ' 秒（按 30 fps）'
})

// the list
const limit = computed(() => entry('Dump folder size limit (MB)'))
const usage = computed(() => (info.value && info.value.limitBytes ? Math.min(100, (100 * info.value.bytes) / info.value.limitBytes) : 0))
function mb(bytes) {
  return bytes >= 1048576 ? (bytes / 1048576).toFixed(1) + ' MB' : (bytes / 1024).toFixed(0) + ' KB'
}
function expand(name) {
  const next = new Set(open.value)
  next.has(name) ? next.delete(name) : next.add(name)
  open.value = next
}
async function remove(name) {
  if (confirming.value !== name) {
    confirming.value = name
    setTimeout(() => { if (confirming.value === name) confirming.value = '' }, 4000)
    return
  }
  confirming.value = ''
  try {
    await api.dumpDelete(name)
  } catch (e) {
    error.value = e.message
  }
  refresh()
}
async function reveal(name) {
  try {
    await api.dumpOpen(name || '')
  } catch (e) {
    error.value = e.message
  }
}
const isImage = (f) => /\.(png|jpe?g)$/i.test(f)
</script>

<template>
  <div class="grid">
    <section class="panel">
      <div class="panel-head"><h3>性能转储</h3><span class="faint">逐帧帧时间、光追各步骤、显存、设置、日志、截图</span></div>
      <div class="panel-body">
        <div class="now">
          <input v-model="note" class="input" placeholder="备注（可选）：刚才在做什么" @keydown.enter="perfNow" />
          <button class="btn primary" :disabled="busy || (info && (info.writing || info.pending))" @click="perfNow">立即转储</button>
        </div>
        <div v-if="message" class="msg faint">{{ message }}</div>

        <div class="sub">自动触发</div>
        <SettingRow v-if="auto" :s="auto" compact />
        <div class="triggers" :class="{ off: auto && auto.value !== 'true' }">
          <div v-for="t in triggers" :key="t.on" class="trigger">
            <div class="th"><b>{{ t.label }}</b><span class="faint">{{ t.tip }}</span></div>
            <template v-for="k in [t.on, ...t.values]" :key="k">
              <SettingRow v-if="entry(k)" :s="entry(k)" compact />
            </template>
          </div>
          <div class="trigger">
            <div class="th"><b>节制</b><span class="faint">载入场景时、游戏在后台时、以及之后 5 秒内不触发</span></div>
            <template v-for="k in general" :key="k">
              <SettingRow v-if="entry(k)" :s="entry(k)" compact />
            </template>
          </div>
        </div>
        <div v-if="info" class="status faint">
          本次游戏已自动转储 {{ info.automaticSoFar }} 次<span v-if="info.lastTrigger">；最近一次：{{ info.lastTrigger }}</span>
          <span v-if="info.pending">；等待写入：{{ info.pending }}</span>
        </div>
      </div>
    </section>

    <section class="panel">
      <div class="panel-head"><h3>渲染调试转储</h3><span class="faint">最终画面 + 各调试视图 + 光追中间纹理</span></div>
      <div class="panel-body">
        <div class="pick-head"><b>光追调试视图</b>
          <button class="link" @click="all(roomPick, ROOM_VIEWS, true)">全选</button><button class="link" @click="all(roomPick, ROOM_VIEWS, false)">全不选</button>
        </div>
        <div class="chips">
          <button v-for="(n, i) in ROOM_VIEWS.slice(1)" :key="i + 1" class="opt" :class="{ on: roomPick.has(i + 1) }" @click="toggle(roomPick, i + 1)">
            <span class="mono faint">{{ i + 1 }}</span> {{ n }}
          </button>
        </div>
        <div class="pick-head"><b>皮肤调试视图</b>
          <button class="link" @click="all(skinPick, SKIN_VIEWS, true)">全选</button><button class="link" @click="all(skinPick, SKIN_VIEWS, false)">全不选</button>
        </div>
        <div class="chips">
          <button v-for="(n, i) in SKIN_VIEWS.slice(1)" :key="i + 1" class="opt" :class="{ on: skinPick.has(i + 1) }" @click="toggle(skinPick, i + 1)">
            <span class="mono faint">{{ i + 1 }}</span> {{ n }}
          </button>
        </div>
        <label class="check"><input v-model="textures" type="checkbox" /> 光追中间纹理（遮蔽、间接光、反射、空气光、多灯，EXR）</label>
        <SettingRow v-if="frames" :s="frames" compact />
        <div class="now">
          <span class="faint">{{ estimate }}，期间画面会切换调试视图</span>
          <button class="btn primary" :disabled="info && (info.render || info.writing)" @click="renderNow">开始渲染转储</button>
        </div>
        <div v-if="info && info.render" class="progress"><span class="bar" /> {{ info.render }}</div>
        <div v-if="renderMessage" class="msg faint">{{ renderMessage }}</div>
      </div>
    </section>

    <section class="panel wide">
      <div class="panel-head">
        <h3>已有转储</h3>
        <div class="tools">
          <span class="faint mono">{{ info ? mb(info.bytes) + ' / ' + mb(info.limitBytes) : '' }}</span>
          <button class="btn ghost" @click="reveal('')">打开文件夹</button>
        </div>
      </div>
      <div class="panel-body">
        <div class="usage"><span :style="{ width: usage + '%' }" :class="{ high: usage > 85 }" /></div>
        <SettingRow v-if="limit" :s="limit" compact />
        <div v-if="info && info.root" class="faint small mono">{{ info.root }}</div>
        <div v-if="error" class="err">{{ error }}</div>
        <div v-if="info && info.lastError" class="err">上一次出错：{{ info.lastError }}</div>
        <div v-if="info && !info.dumps.length" class="faint empty">还没有转储</div>
        <div v-for="d in info ? info.dumps : []" :key="d.name" class="dump">
          <div class="row">
            <span class="chip" :class="d.kind === 'perf' ? 'warn' : ''">{{ d.kind === 'perf' ? '性能' : '渲染' }}</span>
            <div class="what">
              <div class="mono">{{ d.name }}</div>
              <div class="faint small">{{ d.made }} · {{ mb(d.bytes) }} · {{ d.files.length }} 个文件<span v-if="d.detail"> · {{ d.detail }}</span></div>
            </div>
            <button class="btn ghost" @click="expand(d.name)">{{ open.has(d.name) ? '收起' : '文件' }}</button>
            <button class="btn ghost" @click="reveal(d.name)">打开</button>
            <button class="btn ghost danger" @click="remove(d.name)">{{ confirming === d.name ? '确认删除？' : '删除' }}</button>
          </div>
          <div v-if="open.has(d.name)" class="files">
            <a v-for="f in d.files" :key="f.name" class="file" :href="api.dumpFileUrl(d.name, f.name)" target="_blank" rel="noopener">
              <img v-if="isImage(f.name)" :src="api.dumpFileUrl(d.name, f.name)" loading="lazy" alt="" />
              <span class="mono">{{ f.name }}</span><span class="faint">{{ mb(f.bytes) }}</span>
            </a>
          </div>
        </div>
      </div>
    </section>
  </div>
</template>

<style scoped>
.grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 16px; align-items: start; }
.wide { grid-column: 1 / -1; }
.now { display: flex; gap: 10px; align-items: center; justify-content: space-between; margin: 4px 0 8px; }
.now .input { flex: 1; }
.msg { font-size: 12.5px; }
.sub { margin: 14px 0 2px; font-weight: 600; color: var(--text-dim); font-size: 13px; }
.triggers { display: flex; flex-direction: column; gap: 10px; transition: opacity 0.2s; }
.triggers.off { opacity: 0.55; }
.trigger { padding: 4px 14px; border-radius: 12px; border: 1px solid var(--line); background: color-mix(in srgb, var(--bg-elev) 55%, transparent); }
.th { display: flex; flex-wrap: wrap; gap: 4px 10px; align-items: baseline; padding-top: 8px; font-size: 13px; }
.status { font-size: 12.5px; margin-top: 10px; }
.pick-head { display: flex; gap: 12px; align-items: baseline; margin: 6px 0; font-size: 13px; }
.link { border: 0; background: none; color: var(--accent); cursor: pointer; padding: 0; font-size: 12.5px; }
.chips { display: flex; flex-wrap: wrap; gap: 6px; margin-bottom: 8px; }
.opt { height: 28px; padding: 0 10px; border-radius: 8px; border: 1px solid var(--line-strong); background: var(--bg-elev); cursor: pointer; font-size: 12.5px; }
.opt.on { background: var(--accent-soft); border-color: var(--accent); color: var(--accent); }
.check { display: flex; align-items: center; gap: 8px; margin: 10px 0 4px; color: var(--text-dim); cursor: pointer; }
.check input { accent-color: var(--accent); }
.progress { display: flex; align-items: center; gap: 10px; color: var(--accent); font-size: 13px; }
.progress .bar { width: 14px; height: 14px; border-radius: 50%; border: 2px solid var(--accent); border-top-color: transparent; animation: spin 0.8s linear infinite; }
@keyframes spin { to { transform: rotate(360deg); } }
.tools { display: flex; gap: 10px; align-items: center; }
.usage { height: 8px; border-radius: 6px; background: var(--line); overflow: hidden; margin-bottom: 6px; }
.usage span { display: block; height: 100%; background: linear-gradient(90deg, var(--accent), #818cf8); }
.usage span.high { background: linear-gradient(90deg, var(--warn), var(--bad)); }
.small { font-size: 12px; }
.err { color: var(--bad); font-size: 12.5px; margin: 6px 0; }
.empty { padding: 20px; text-align: center; }
.dump { border-top: 1px solid var(--line); padding: 10px 0; }
.row { display: flex; align-items: center; gap: 10px; }
.what { flex: 1; min-width: 0; }
.what .mono { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.danger:hover { border-color: var(--bad); color: var(--bad); }
.files { display: grid; grid-template-columns: repeat(auto-fill, minmax(170px, 1fr)); gap: 8px; margin-top: 10px; }
.file { display: flex; flex-direction: column; gap: 4px; padding: 8px; border-radius: 10px; border: 1px solid var(--line); text-decoration: none; color: var(--text); font-size: 12px; min-width: 0; }
.file:hover { border-color: var(--accent); }
.file img { width: 100%; aspect-ratio: 16 / 9; object-fit: cover; border-radius: 6px; background: #000; }
.file .mono { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
@media (max-width: 1000px) { .grid { grid-template-columns: 1fr; } .row { flex-wrap: wrap; } }
</style>
