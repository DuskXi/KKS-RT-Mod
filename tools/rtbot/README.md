# 渲染 bot（tools\rtbot）

渲染 bot 让测试不用人进游戏：一个只在测试时工作的游戏内插件，按任务文件或 Python 脚本载入场景、摆机位、改设置、拍图、连拍、量帧时间；外面一层启动器负责排队、安装、备份和恢复、卡死检测。完整用法在 `docs\bot\使用手册.md`，本文只讲这个目录里有什么、从哪进。

这个目录有一千个左右的文件，其中 `jobs\` 六百多个任务文件、`scripts\` 和 `scripts_h\` 一百多个实验脚本，绝大多数是历次实验留下的记录。日常要用的入口只有：

| 入口 | 做什么 |
|---|---|
| `build_bot.ps1` | 编译 bot 插件 |
| `run_jobs.ps1` | 启动游戏跑任务文件，或给 Python 脚本开一局 |
| `kksbot\` | Python 包：脚本用它发命令、比较和判定图片 |
| `with_lock.ps1` | 在渲染锁下按排队顺序跑任意脚本（构建、离线脚本） |
| `sched_view.py` | 调度看板（只读网页） |
| `scripts\api_smoke.py`、`scripts\look_bench.py` | bot 自检、观感基准集 |

先配好本机路径（`docs\open\本机路径配置.md`），否则需要游戏的脚本会报错停下。下面的 `<测试副本>` 指配置里 `testCopy` 那份专门用来测试的游戏拷贝。

## 组成

### 游戏内插件（C#）

目录顶层的 `.cs` 文件全部由 `build_bot.ps1` 编译成一个 `bin\KKS_RTBot\KKS_RTBot.dll`；加 `-Install` 装进 `<测试副本>\BepInEx\plugins\KKS_RTBot\`（游戏要关着）。插件只在游戏带 `-rtbot <运行文件>` 或 `-rtbot-serve <会话目录>` 参数启动时工作，平时不起作用。

| 文件 | 负责什么 |
|---|---|
| `RtBot.cs` | 插件入口和任务文件模式。文件头注释是任务文件的完整键表；场景载入、机位、拍图、连拍、扫描都在这里 |
| `BotServer.cs` | 脚本 API（bot 0.7.0 起）：从会话目录收发命令文件，检查脚本声明的能力，写审计日志。命令是标了 `[BotCommand]` 的方法 |
| `BotSettle.cs` | 每张图之前的等待：按帧数和曝光是否稳定，而不是按秒 |
| `BotWatchdog.cs` | 每秒从主线程写心跳，供游戏外的看门狗判断卡死；等光追就绪 |
| `BotRenderCheck.cs` | 脚本开始时检查会改变渲染器或整体亮度的设置是否被别的运行留下了脏值 |
| `BotPng.cs` | 在后台线程编码 PNG，截图不卡主线程 |
| `BotCamera.cs` | 列出和开关主相机上的图像效果（实验用） |
| `BotUpscale.cs` | 一局的超分模式（原生 / DLSS / FSR / 双线性），显式设置并在结束时放回 |
| `BotStudioBuild.cs` | 在 Studio 里按脚本搭一个场景并存成场景文件 |
| `BotMaker.cs` | 把角色编辑器当作一个可以拍图的场景 |
| `BotSceneMaterials.cs` | 把当前场景每个渲染器的材质写成清单，供接管前后对比 |
| `BotShaderCensus.cs` | 着色器普查的游戏内一侧（配合 `scripts\zipmod_shader_census.py`） |
| `BotCardCheck.cs` | 人物卡保存 / 读回的检查（显存线用） |

### 启动与排队（PowerShell）

| 文件 | 负责什么 |
|---|---|
| `build_bot.ps1` | 编译；`-Install` 安装。仓库根有 `BUILD_HOLD.md` 时拒绝安装 |
| `run_jobs.ps1` | 启动器：拿渲染锁、排队、可选 `-Install`、备份和恢复（存档、`FreeHDefaults`、窗口设置、用户上次的日志）、启动游戏、看门狗循环、收集输出。常用参数：`-Jobs`、`-Serve`、`-Install`、`-Studio`、`-Fast`、`-Vanilla`、`-Load`、`-PowerGate`、`-Dlss` / `-Upscale` |
| `with_lock.ps1` | 在渲染锁下跑别的脚本：`-Script <脚本> -Arguments "<一整串参数>" [-Load light]` |
| `user_first.ps1` | 「用户优先」的判断（函数 `Get-UserHold`、`Wait-UserFirst`），被上面几个脚本和仓库根的构建脚本点引用 |

### Python 包 kksbot\

脚本通过它和游戏里的 bot 说话。通信方式是会话目录里的文件（`inbox\<n>.json` 进、`outbox\<n>.json` 出），没有网络。

| 模块 | 内容 |
|---|---|
| `session.py` | `Session`：一局游戏。经 `run_jobs.ps1 -Serve` 启动，或接上已经开着的一局；`BotError` |
| `core.py` | `Bot`：非 H 的全部命令（`scene`、`shots`、`set`、`job`、`job_file`、`studio_scene`、`locate`、`comparable`、`leave` 等） |
| `h.py` | `HBot`：H 场景和体液相关的命令，单独一个类，普通脚本不导入 |
| `checks.py` | `Checks`：对拍出的图做自动判定（是否全黑、过曝、缺着色器、噪点超标，两张图该相同或该不同），不需要游戏 |
| `sheets.py` | `compare`、`sheet`、`changed_region`：并排对比、排图、找两帧变化的区域，并列出两张图记录里不同的设置 |
| `fingerprint.py` | 拍摄条件指纹：比较两张图之前先看它们是不是在同样条件下拍的。`python -m kksbot.fingerprint a.png b.png` |
| `look.py` | 观感指标 `measure`、`METRICS`，观感基准集用，任何图都能量 |
| `load.py` | `LoadMonitor`：测量期间的机器负载；`gpu_quiet`：计时前等显卡安静 |
| `machine.py` | 内存和换页情况的记录（`load_now`、`load_line`） |
| `losses.py` | 从游戏日志里数显卡设备丢失的迹象 |
| `user_look.py` | 把一局调成「自己的游戏」里的画面设置（只读那份配置） |
| `standalone.py`、`standalone_h.py` | 在实例（独立渲染器的私有游戏目录）上用的 `Renderer` / `HRenderer`，见 `tools\standalone\README.md` |

调用表 `docs\bot\API.md` 和 `docs\bot_h\API.md` 是 `python tools\rtbot\gen_api.py` 从 C# 的命令标注和 Python 文档字符串生成的，不手改。

### 其它顶层文件

| 文件 | 是什么 | 状态 |
|---|---|---|
| `sched_view.py` | 调度看板：`python tools\rtbot\sched_view.py [端口]`，默认 8765，浏览器打开本机该端口。显示渲染锁、排队、显存名额、谁在载入；只读，不改任何状态 | 在用 |
| `gen_api.py` | 生成两份 `API.md`，改了命令之后跑 | 在用 |
| `make_test_copy.py` | 建第二份测试副本（大文件硬链接）：`python -I make_test_copy.py <已有副本> <新副本>` | 偶尔用 |
| `look_bench.yaml`、`look_bench_targets.json` | 观感基准集的定义（卡 × 场景 × 机位）和各指标的目标区间 | 在用 |
| `pins\picture_defaults.json` | 钉住的画面设置默认值，由 `scripts\defaults_pin.py` 从源码生成，基准集等脚本用 | 在用 |
| `looks\*.cfg` | 几组画面风格配置，脚本里用 `kksbot.user_look.apply(bot, 路径)` 载入 | 实验用 |
| `compare_sheet.py`、`ratio_map.py`、`chart_check.py` | 较早的独立对比工具：多轮渲染并排、两图亮度比、色卡和灰球的定量。后来的脚本多用 `kksbot.sheets` | 历史，仍可用 |
| `semen_test.ps1`、`semen_tune.ps1`、`semen_sheet.py` | 早期的体液（H）实验入口；`scripts_h\semen_test.py` 的文件头写明它取代了 `semen_test.ps1` | 历史 |
| `semen_tune\`、`semen_net\`、`semen_optics\` | 上述实验临时安装的试验规则包。`semen_tune\` 由 `semen_tune.ps1` 使用；另外两个没有找到引用它们的脚本 | 历史 |
| `run_last.txt` | 看内容是某次 `run_jobs.ps1` 运行的输出记录；由谁写入未核实 | 未核实 |

工作目录里还可能有 `*.bak_*` 手动备份，`docs\open\bot与测试工具.md` 说明它们被 `.gitignore` 排除，不用管。

## 两种用法

### 任务文件方式

一个任务文件描述一个或几个场景和要拍的机位。`run_jobs.ps1` 一次启动游戏跑完列出的任务，bot 在任务之间回标题，最后自己退出：

```
tools\rtbot\run_jobs.ps1 -Jobs 03_minshuku,04_pool
```

名字是 `jobs\` 里的文件名（不带 `.txt`），也可以给完整路径；任务文件里的 `name=` 要和文件名一致。输出在 `renders\<日期_时间>\`：每张图一个 PNG，`run.log`（bot 的日志）、`game.log`（整个游戏日志）。

任务文件长这样（节选自 `jobs\03_minshuku.txt`）：

```
# 主线（大世界）民宿外景
name=03_minshuku
mode=action
map=1
mapmatch=MinsyukuOutside
cycle=Daytime|Night
member=%CARDS%\2026-10新增\Vulpisfoglia.png|4
shots=group
settle=8
```

### Python 会话方式

bot 0.7.0 起，新实验写成 Python 脚本：可以有循环和变量，可以在同一局里改设置前后各拍一次。下面是按 `scripts\night_repeat.py` 缩减的最小例子，放在 `scripts\` 下运行：

```python
import os, sys
sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..'))  # tools\：kks_paths
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))        # tools\rtbot：kksbot
import kks_paths
from kksbot import Bot, Session

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')   # 测试副本的 UserData\chara\female 下，换成自己有的卡

session = Session(idle=300, install='--install' in sys.argv).start()   # 开一局；--install 先装本目录编好的插件
try:
    with Bot(session=session, name='beach_night') as bot:
        bot.scene('night', map=4, mapmatch='Beach', door='', cycle='Night', member=[(CARD, 1)], settle=6)
        r = bot.shots('night', shots='group', groupviews='front', portraits='', steady=20)
        print(r['pictures'])          # 这一步写出的图，在 session.folder 里
        bot.leave()                   # 回标题
finally:
    session.close()                   # 结束游戏，放开渲染锁
```

要点：

- `Session` 是一局游戏，`Bot` 是一个脚本在这一局里的身份。不传 `session=` 时 `Bot()` 自己开一局、结束时关掉。
- 要改设置的脚本须在开头声明能力：`Bot(caps=['config'])`，没声明的命令会被拒绝。每条命令记进会话目录的 `audit.jsonl`，脚本改过的设置在它结束时放回。
- 每张图旁边有一份 `<图名>.json` 记录（版本、设置、机位、曝光、各插件的统计），`kksbot.sheets.compare` 和 `kksbot.fingerprint` 靠它判断两张图能不能比。
- 现成的任务文件也能从脚本里跑：`python tools\rtbot\scripts\run_job_files.py hs01 hs02 --config`。
- `Bot` 拒绝 H 的任务键（`mode=freeh`、`nude` 等），那些只能用 `kksbot.h.HBot`。

## 任务文件 jobs\

格式要点：

- UTF-8 文本，一行一个 `键=值`，`#` 开头是注释，`name=` 开始一个任务。
- 完整的键表在 `RtBot.cs` 顶部注释和其中的 `Job` 类里；常用键的分类说明在 `docs\bot\使用手册.md` 第 3 节（场景、机位、设置和扫描、性能、连拍）。
- 路径用占位符：`%CARDS%`（测试副本的 `UserData\chara\female`）、`%GAME%`（测试副本）、`%USERCARDS%` / `%USERGAME%`（「自己的游戏」的对应位置，只读）。`run_jobs.ps1` 和 Python 接口在交给游戏前展开，见 `docs\open\本机路径配置.md`。
- 人物卡和场景的文件名是原开发机上的资产，仓库不含，换成自己有的。

目录里 628 个 `.txt` 加一个子目录。文件名前缀大致分这几类（两三个字母的前缀多是当时那轮实验的缩写，准确含义以各文件第一行注释为准）：

| 前缀 | 数量级 | 含义 | 是否固定回归用 |
|---|---|---|---|
| `01_` … `05_` | 6 | 基础场景：自由 H 房间、民宿外景、泳池。`run_jobs.ps1` 不带 `-Jobs` 时默认跑的就是这六个 | 是 |
| `c1_` … `c4_`（`*_cmp`） | 4 | 版本对比用的固定站位和机位（民宿、泳池、自由 H 中午和夜晚），`compare_sheet.py` 的机位表和 `tools\materials\make_ab_jobs.py` 引用这些名字 | 是 |
| `87_` … `99_`、`n1_`、`n2_` | 十几个 | 早期在同样站位上做的诊断和灯光实验 | 否 |
| `hs01` … `hs12` | 12 | 头发普查：单人头部近景，同一次渲染里开 / 关某个开关 | 当时那轮用 |
| `sv_`、`vf_`、`fm_`、`fn_`、`wx_`、`nt_`、`nx_`、`sun_` | 各几个到二十几个 | 「阶段一普查」：逐张地图（室内、室外、夜景、mod 地图）过一遍画质和灯光 | 否，留作记录 |
| `pf_`、`tm_`、`ml_`、`di_`、`em_`、`bl_`、`rf_`、`gn_`、`cmp_` | 各几个到十几个 | 某个版本某项功能的开 / 关对比和计时（直射采样、发光面、泛光、反射、间接光等） | 否 |
| `ix_`、`dx_`、`cal_` | 各几个到十几个 | 针对某个具体画面问题的诊断；`cal_` 带色卡和灰球 | 否 |
| `hair_`、`eye_`、`metal_` 等 | 各几个到十几个 | 按部位或材质的专项实验 | 否 |
| `mat_` | 30 | 材质系统上线时的 A/B，由 `tools\materials\make_ab_jobs.py` 生成（`mat_<变体>_<场景>.txt`） | 否 |
| `skin_` | 136 | 皮肤线的实验，按主题再分（`skin_hs_`、`skin_vein_`、`skin_sq_` 等） | 否 |
| `semen_archive\` | 25 | 旧的体液（H）任务，已移出任务列表，只留档 | 否 |

也就是说：除了前两行，其余都是历史记录。新实验请写 Python 脚本，不要再往这里加任务文件，除非确实只需要固定的几个键。

## 实验脚本 scripts\ 与 scripts_h\

`scripts\` 有 81 个 `.py` 和 48 个 `.json`，`scripts_h\` 有 45 个 `.py`。**它们绝大多数是为回答某一个问题写的一次性脚本，不是 API**：文件头第一段写着日期、起因和用法，跑完留作记录。里面的人物卡、Studio 场景、参考图路径是原开发机的。`.json` 多数是皮肤调参时一轮轮的候选设置（`skin_match_it*.json` 等），由对应的 `skin_*.py` 读取。

`scripts_h\` 是需要 H 场景或成人内容的脚本（脱衣、体位、体液，以及只能在 H 场景里看的皮肤和私处渲染），用 `HBot`，文档在 `docs\bot_h\`。按项目的规矩它们与非 H 脚本分目录放，普通渲染工作不涉及。

长期在用的：

| 脚本 | 用途 | 出处 |
|---|---|---|
| `scripts\api_smoke.py` | bot API 自检：该拒绝的被拒绝、设置放回、任务跑通、各类命令、自动判定。退出码 0 算通过 | `docs\bot\使用手册.md` 第 0 节 |
| `scripts\watchdog_check.py` | 故意冻住主线程，检查看门狗能否结束游戏并报出原因 | `docs\bot\卡死检测.md` |
| `scripts\look_bench.py` | 观感基准集：固定的卡 × 场景 × 机位整组重拍，出并排图和指标报告 | `docs\bot\观感基准集.md` |
| `scripts\run_job_files.py` | 经脚本 API 跑任务文件（带审计） | 使用手册第 0 节 |
| `scripts\night_repeat.py`、`scripts\cycle_check.py` | 回归检查：同一夜景一局里进两次应相同；原地换时段应与直接载入一致 | 使用手册第 0 节 |
| `scripts\perf_baseline.py`、`perf_m1.py`、`perf_profile.py` | 固定场景的帧时间和脚本耗时 | 使用手册第 3 节「性能」 |
| `scripts\defaults_pin.py` | 生成 `pins\picture_defaults.json` | 文件头 |
| `scripts_h\h_smoke.py` | H 模块的自检 | 文件头 |

其余按用途大致分这几类，各举几个适合当范例读的：

| 类别 | 范例 | 可以学到什么 |
|---|---|---|
| 单项设置的前后对比 | `scripts\setting_ab.py`、`scripts\face_ab.py`、`scripts\studio_variants.py` | 同一场景、同一机位，`set` 后再 `shots` 的基本写法 |
| 整幅画面与风格对比 | `scripts\whole_frame_ab.py`、`scripts\style_ab.py`、`scripts\realistic_compare.py` | 改前 / 改后 / 原版并排；两种风格并排 |
| 稳定性复现 | `scripts\tdr_repro.py`、`scripts\studio_scene_loop.py`、`scripts\room_enter_repeat.py` | 反复载入场景并统计显卡设备挂起 |
| Studio | `scripts\studio_check.py`、`scripts\studio_takeover.py`、`scripts\studio_water.py` | 逐个载入场景文件、带调试视图拍图、导出材质清单 |
| 普查 | `scripts\protocol_census.py`、`scripts\zipmod_shader_census.py`、`scripts\skin_settings_census.py` | 在一个保留场景里逐张换卡；遍历设置 × 风格 |
| 超分与画质测量 | `scripts\upscale_quality.py`、`scripts\look_noise.py`（配 `look_noise_selftest.py`） | 匀速移镜头连拍；对收敛静帧量噪声 |
| 显存 | `scripts\vram_baseline.py`、`scripts\vram_check.py` | 固定路线上的显存测量 |
| H 场景里的皮肤和私处（`scripts_h\`） | `photoreal_ab.py`、`realistic_body_set.py`、`intimate_skin_h.py` | 固定体位和机位的前后对比 |
| 体液（`scripts_h\`） | `semen_test.py`、`semen_suite.py`、`semen_scene.py` | 从某一刻起按游戏时间连拍的写法 |
| 给液体线导出场景（`scripts_h\`） | `liquid_scenes.py`、`scene_export_tools.py` | 导出模型和落点，供离线模拟 |

## 排队的规矩

几条开发线共用一台机器和一张显卡，下面这些由工具执行，不靠人协调。状态文件都在配置的 `stateRoot`（共享状态目录）下，所有工作目录必须指向同一个。

- **渲染锁**：`stateRoot` 下的文件 `.rtbot_run.lock`。「持有锁」就是把这个文件打开着，进程无论怎么结束系统都会放开，不看文件内容。开游戏、往测试副本安装插件都要先拿锁。不要自己在 shell 里打开这个文件来「等空闲」，那会把后面排队的都卡住；`run_jobs.ps1` 和 `with_lock.ps1` 自己会排队。细节：`docs\bot\使用手册.md` 第 2 节。
- **排队**：拿不到锁的运行在 `.rtbot_queue` 里领一张号牌，先来先得；等锁默认最多 3 小时。占着锁的会话 2 分钟没有命令、又有人在等时会自己结束。细节：使用手册第 0 节「少占渲染锁」。
- **轻 / 重负载**：每次运行要申报负载。重（`heavy`，默认）独占整台机器，凡是计时、性能或显存数字、多人大地图都算重。轻（`light`）是至多两个角色、不取性能数字的运行，以共享方式持锁，可以并行；重任务等满 30 分钟后轻任务不再插到它前面。写法：`Session(load='light')`、`run_jobs.ps1 -Load light`、`with_lock.ps1 -Load light`。并行时显卡被分摊，轻任务的帧时间不能当性能数据。细节：`docs\bot\双实例.md`。
- **用户优先**：机器的主人自己开着这款游戏（命令行里没有 `-rtbot` / `-kksr` 的 `KoikatsuSunshine` / `CharaStudio` 进程）时，以及它退出后的 2 分钟内，渲染、计时运行和构建都不开始（`user_first.ps1`）；实例一侧还会主动结束自己的游戏让出显存（`tools\standalone\kksr\user_first.py`、`give_way.py`）。看门狗和清理只结束自己启动的游戏进程，从不结束别人的。细节：`tools\standalone\kksr\user_first.py` 文件头、`docs\standalone\使用手册.md`「优先级让路」。
- **卡死检测**：bot 每秒写心跳，`run_jobs.ps1` 发现主线程停住过久或命令超时就结束游戏、写 `hung.json`、放开锁，Python 端抛出带原因的 `BotError`。细节：`docs\bot\卡死检测.md`。
- **要并行跑很多局**：用实例和显存名额，见 `tools\standalone\README.md`。

## 接着读

`docs\bot\使用手册.md` → `docs\bot\API.md` → `docs\bot\双实例.md` → `docs\bot\卡死检测.md`；需要时看 `docs\bot\观感基准集.md`、`docs\bot\超分默认.md`。领域总览和约束在 `docs\open\bot与测试工具.md`。H 相关只在做 H 时看 `docs\bot_h\`。
