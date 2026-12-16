# webui：控制面板的网页界面

这个目录是「网页控制器」的页面源码：游戏运行时，在同一台电脑的浏览器里看实时指标、改插件设置、切调试视图、看日志、触发转储。
页面只是前端；提供数据的 HTTP 服务在插件里（`managed\Web\WebControl.cs`），只监听 `127.0.0.1`，每次启动生成一个访问令牌。

| 问题 | 回答 |
|---|---|
| 技术栈 | Vue 3（界面）、Vite 5（开发服务器与打包）、uPlot（实时曲线图），包管理用 pnpm。版本见 `package.json` |
| 产出什么 | `dist\`：一组静态文件（`index.html`、`assets\`、`layers.json`）。`dist\` 和 `node_modules\` 不进仓库 |
| 谁用它 | 插件把它当静态文件提供给浏览器；最终用户是玩家和开发者 |
| 入口文件 | `index.html` → `src\main.js` → `src\App.vue` |
| 从哪读起 | `src\App.vue`（五个页面的切换），再看 `src\api.js`（怎样调插件的接口）和 `src\store.js`（各页面共享的状态） |

## 目录内容

| 路径 | 负责什么 |
|---|---|
| `src\App.vue` | 外壳：导航和页面切换 |
| `src\pages\` | 五个页面：`Overview.vue` 概览、`Settings.vue` 设置、`Debug.vue` 调试、`Logs.vue` 日志、`Dumps.vue` 转储 |
| `src\components\` | `Chart.vue`（uPlot 曲线图）、`SettingRow.vue`（一行设置项） |
| `src\api.js` | 调插件的 `/api` 接口；令牌从地址里的 `?t=…` 读，放在请求头 `X-KKSRT-Token` 里 |
| `src\store.js` | 共享状态：指标历史、设置及其分层、日志 |
| `src\style.css` | 样式 |
| `vite.config.js` | 构建配置；其中一个小插件把 `docs\release\settings_layers.json`（每个设置的层、门类、中文名）裁成 `layers.json` 随页面发布 |
| `dev-mock.js` | 只在开发时用的假后端，见下 |
| `pnpm-lock.yaml`、`pnpm-workspace.yaml` | 依赖的锁定版本和 pnpm 的设置 |

插件一侧提供的全部接口列在 `managed\Web\WebControl.cs` 的文件头注释里。

## 开发

```
cd webui
pnpm install
pnpm dev          # 开发服务器在 http://127.0.0.1:47625，打开时在地址后加 ?t=dev
```

`dev-mock.js` 是 `pnpm dev` 时挂进开发服务器的替身：它用和插件相同的数据形状回答 `/api` 请求（设置取自 `settings_layers.json`，
指标是随机游走的假数据，还有假日志和一张灰色图片），令牌固定为 `dev`。这样不开游戏也能改页面。它不会进入构建产物的运行路径，
也不代表插件的真实行为；接口有改动时两边要一起改。

## 构建，以及产物怎样被插件带上

```
pnpm build        # 生成 webui\dist
```

通常不用手动跑：仓库根的 `build.ps1` 在页面源码或 `settings_layers.json` 比 `dist\index.html` 新、并且机器上装了 pnpm 时，
会自动执行 `pnpm build`，然后把 `dist\` 复制成 `bin\KKS_RTBridge\webui\`；`build.ps1 -Install` 再把它同步到测试副本的插件目录。
没装 pnpm 时沿用已有的 `dist\` 并给出提示；第一次构建前要先在这里手动 `pnpm install` 一次。

运行时，`WebControl` 从插件 DLL 所在目录下的 `webui\` 读这些文件。地址（带令牌）写在游戏日志的 `Web control: http://127.0.0.1:<端口>/?t=<令牌>` 一行，
游戏内面板上也有打开它的按钮；端口是配置项 `[Web control] Port`，开关是 `[Web control] Enabled`。
`webui\` 文件夹缺失时接口照常工作，只是没有页面，日志里会说明。

## 验证

- 改页面：`pnpm dev` 下五个页面各点一遍；设置页的新项应出现在正确的门类下、有中文名。
- 改接口或上线前：`build.ps1 -Install` 后进游戏，用日志里的地址打开，确认指标在动、改一个设置后游戏里生效。
