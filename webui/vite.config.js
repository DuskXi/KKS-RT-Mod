// The web controller's build: dist\ with relative paths (the plugin serves it from its webui\ folder). `pnpm dev` serves the
// page with a stand-in for the plugin's API (dev-mock.js: made-up settings, metrics and logs), so the page can be worked on
// without the game.
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import devMock from './dev-mock.js'

const here = path.dirname(fileURLToPath(import.meta.url))
const LAYERS = path.join(here, '..', 'docs', 'release', 'settings_layers.json')

// layers.json next to the page: each setting's layer, category, feature and Chinese name, from the one list in
// docs/release/settings_layers.json (only the fields the page reads, so the notes and descriptions stay out)
function layersFile() {
  const read = () => {
    if (!fs.existsSync(LAYERS)) return '[]'
    const rows = JSON.parse(fs.readFileSync(LAYERS, 'utf8'))
    return JSON.stringify(rows.map((r) => ({
      section: r.section, key: r.key, layer: r.layer, category: r.category,
      feature_id: r.feature_id ?? null, label_zh: r.label_zh ?? null, tooltip_zh: r.tooltip_zh ?? null,
      // 2026-12-13: the styles a setting acts in and what it needs chosen were left out here, so the page listed every
      // style's settings whatever the style
      styles: r.styles ?? null, needs: r.needs ?? null,
    })))
  }
  return {
    name: 'kksrt-layers',
    configureServer(server) {
      server.middlewares.use('/layers.json', (req, res) => {
        res.setHeader('Content-Type', 'application/json; charset=utf-8')
        res.end(read())
      })
    },
    generateBundle() {
      this.emitFile({ type: 'asset', fileName: 'layers.json', source: read() })
    },
  }
}

export default defineConfig({
  base: './',
  plugins: [vue(), layersFile(), devMock()],
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    assetsDir: 'assets',
    chunkSizeWarningLimit: 600,
  },
  server: { host: '127.0.0.1', port: 47625 }, // 5173 sits in a block Windows reserves on this machine
})
