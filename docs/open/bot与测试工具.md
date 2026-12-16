# bot 与测试工具

本文的数字都转述自 `docs/bot/`、`docs/bot_h/`、`docs/standalone/使用手册.md` 和代码注释，写本文时没有运行游戏、没有重新测量。标"未核实"的地方是从代码、文档、git 历史里都没能确认的。

## 1. 这个领域做什么

结果：不用人进游戏，就能按脚本载入场景、摆机位、改设置、拍图、连拍、量帧时间，并自动判定图好不好、两张图是不是在同样条件下拍的。几条开发线共用一台机器和一张显卡时，谁先跑、能不能并行、用户自己开游戏时谁让路，都由工具决定，不靠人协调。

手段：

- 游戏内插件 `KKS_RTBot.dll`（只在带 `-rtbot` / `-rtbot-serve` 参数启动时工作）执行命令；命令是会话目录里的文件（`inbox\<n>.json` 进，`outbox\<n>.json` 出），没有网络。
- Python 包 `kksbot` 把命令包成 `Session` / `Bot` / `HBot`，另有不用游戏的比较、判定、指标模块。
- PowerShell 启动器 `run_jobs.ps1` 负责渲染锁、排队、安装、备份和恢复、看门狗。
- 调度：渲染锁（重任务独占、轻任务共享）、显存名额和优先级、用户游戏优先。
- 观感基准集（look bench）：固定的卡 × 场景 × 机位整组重拍，配原版对照和量化指标。

## 2. 现状

### 已做完并合进 full-test

| 内容 | 位置 |
|---|---|
| 任务文件模式（`key=value`）和脚本 API（bot 0.7.0）；能力声明、审计日志、脚本结束时放回设置 | `tools/rtbot/RtBot.cs`、`BotServer.cs`、`kksbot/` |
| H 与非 H 分开：`kksbot.core.Bot` 拒绝 H 的键，`kksbot.h.HBot` 才有；游戏里的执行器再查一遍 | `kksbot/core.py`、`kksbot/h.py`、`BotServer.cs`（`Module = "h"`） |
| 保留场景反复拍、保留场景里换衣服 / 时段 / 人、按区域取景、帧末读骨骼、异步 4K 截图、连拍期间发命令 | `BotServer.cs`、`BotPng.cs` |
| 每张图一份记录（`<图>.json`：版本、设置、机位、曝光、光照、各插件 `BotStats`、`settle`） | `BotServer.cs` |
| 出图前按帧数和条件等（时间累积帧数、曝光稳定、白平衡、光追场景建完） | `BotSettle.cs`、`BotWatchdog.cs`（`WaitRayTracingReady`） |
| 卡死检测：心跳、单条命令上限、游戏外看门狗 | `BotWatchdog.cs`、`run_jobs.ps1` |
| 渲染设置污染检查（脚本 `hello` 时读会改变渲染器的设置） | `BotRenderCheck.cs` |
| 自动判定 `Checks`、比较和排图 `sheets`、拍摄条件指纹 `fingerprint`、观感指标 `look`、负载记录 `load` / `machine`、设备丢失计数 `losses` | `kksbot/` |
| 负载申报（`light` / `heavy`）、读写锁、先来先得的号牌、一次只启动一个游戏 | `run_jobs.ps1`、`with_lock.ps1`、`kksbot/session.py` |
| 计时前的功率门控（`power_gate`） | `kksbot/session.py`、`kksbot/load.py` |
| 超分模式显式设置并记录；测试副本上的会话默认原生 | `BotUpscale.cs`、`run_jobs.ps1` |
| 实例里跑（`KKSBOT_INSTANCE=1`）时的档位、显存名额、优先级、用户优先 | `tools/standalone/kksr/launch.py` 等（细节在 `docs/open/独立渲染器.md`） |
| 调度看板（只读网页） | `tools/rtbot/sched_view.py` |
| 观感基准集 | `tools/rtbot/look_bench.yaml`、`scripts/look_bench.py`、`look_bench_targets.json` |
| Studio：载入场景、按脚本搭场景并存成场景文件、角色编辑器作为保留场景、场景材质清单、着色器普查 | `BotStudioBuild.cs`、`BotMaker.cs`、`BotSceneMaterials.cs`、`BotShaderCensus.cs` |

### 没合并 / 暂停

- 分支 `dlss-bot` 领先 `full-test` 16 个提交（12-13，最后一个是 `58c5c7a`）：FSR 边缘和闪烁的测量脚本（`upscale_edges.py`、`surfaces_ab.py`）、给 HDR 输出用的"只超分一次"接口、压力运行。分支最后一个提交写明这条线已暂停，并列出没测的部分。DLSS 默认是否切换没有定：测试副本上的会话默认仍是原生，实例默认是均衡档（FSR Quality）。
- `docs/bot/超分默认.md`"实测"一节是空的（"跑完后填写"）。

### 没做

- 观感基准集的 H 场景、"参考路径追踪"对照边（区分渲染错误和美术取向）（`观感基准集.md` 第 5、7 节）。
- 液体、皮肤统计登记进 `BotStats.Providers` 的完成情况：未核实（`使用手册.md` 第 6 节列为"还缺"，之后 `standalone/使用手册.md` 提到皮肤的几项状态量已在 `BotStats` 里）。
- H 场景里换女主。

## 3. 代码地图

| 路径 | 负责什么 |
|---|---|
| `tools/rtbot/RtBot.cs` | 插件入口和任务文件模式：文件头是完整的键表，`Job` 类里每个键有说明；场景载入（自由 H、主游戏）、机位、拍图、连拍、扫描 |
| `tools/rtbot/BotServer.cs` | 脚本 API：文件协议、`hello` / 能力 / 模块检查、审计；命令是标了 `[BotCommand]` 的方法（`Module`、`Caps`） |
| `tools/rtbot/BotSettle.cs`、`BotWatchdog.cs`、`BotRenderCheck.cs` | 出图前的等待；心跳和等光追就绪；渲染设置污染检查 |
| `tools/rtbot/BotPng.cs`、`BotCamera.cs`、`BotUpscale.cs` | 后台线程写 PNG；相机图像效果的列出和开关；会话的超分模式 |
| `tools/rtbot/BotStudioBuild.cs`、`BotMaker.cs`、`BotSceneMaterials.cs`、`BotShaderCensus.cs`、`BotCardCheck.cs` | Studio 搭场景、捏人界面、场景材质清单、zipmod 着色器普查、卡片保存 / 读回检查 |
| `tools/rtbot/kksbot/session.py` | `Session`：经 `run_jobs.ps1 -Serve` 启动或接上一局；`call()` 收发命令并盯 `hung.json`；`instance=` / `tier=` 时转给实例 |
| `tools/rtbot/kksbot/core.py`、`h.py` | `Bot`（非 H）和 `HBot`（H）；`Bot._check` 拒绝 H 的键 |
| `tools/rtbot/kksbot/checks.py`、`sheets.py`、`fingerprint.py`、`look.py` | 自动判定、比较和排图、拍摄条件指纹、观感指标（`METRICS`） |
| `tools/rtbot/kksbot/load.py`、`machine.py`、`losses.py`、`user_look.py` | 测量期间的机器负载、内存和换页情况、设备丢失迹象、把一局调成用户的画面设置 |
| `tools/rtbot/kksbot/standalone.py`、`standalone_h.py` | 实例上的 `Renderer` / `HRenderer` |
| `tools/rtbot/run_jobs.ps1` | 启动器：渲染锁和号牌、`-Install`、`-Vanilla` / `-Hold`、`-Serve`、`-Fast`、超分参数、`-Load`、`-PowerGate`、备份恢复、看门狗循环（搜 `WATCHDOG`） |
| `tools/rtbot/with_lock.ps1` | 在渲染锁下按排队顺序跑任意脚本（构建、离线脚本） |
| `tools/rtbot/build_bot.ps1` | 编译 bot；`-Install` 装进测试副本；检查 `BUILD_HOLD.md` |
| `tools/rtbot/user_first.ps1` | 用户自己的游戏在跑时，运行和构建都不开始；被各启动和构建脚本引用 |
| `tools/rtbot/sched_view.py` | 调度看板：`python tools/rtbot/sched_view.py [端口]`，默认 8765，只读 |
| `tools/rtbot/gen_api.py` | 从 `[BotCommand]` 标注和 Python 文档字符串生成 `docs/bot/API.md`、`docs/bot_h/API.md` |
| `tools/rtbot/jobs/` | 任务文件（约 630 个，多数是历次实验留下的） |
| `tools/rtbot/scripts/`、`scripts_h/` | 非 H 脚本、H 脚本（分开放）；自检 `api_smoke.py`、`watchdog_check.py` |
| `tools/rtbot/look_bench.yaml`、`look_bench_targets.json`、`pins/`、`looks/` | 基准集定义、目标区间、钉住的画面默认值、风格配置 |
| `tools/rtbot/compare_sheet.py`、`ratio_map.py`、`chart_check.py`、`make_test_copy.py` | 较早的对比工具；建第二份测试副本 |
| `tools/standalone/kksr/launch.py`、`usergame.py`、`give_way.py`、`user_first.py`、`gpu_slot.py` | 实例一侧的名额、优先级、让路（与独立渲染器领域共用） |

## 4. 关键设计与理由

- **脚本 API 代替"每个实验改一次 C#"**。任务文件只是一组固定的键，没有顺序、循环、变量；0.7.0 起实验写成 Python 脚本，可审计（开头声明能力，逐条记进 `audit.jsonl`）、可复用。调用文档从代码生成，不维护两份。（`完善需求.md`）
- **文件协议，不用网络**：命令整个写好再改名到位，一次一条。
- **锁是"把文件独占打开"**，不看内容：进程无论怎么结束，系统都会放开。重任务独占打开，轻任务共享打开再独占各自副本的锁。（`双实例.md`）
- **等待按帧数和状态，不按秒**：人眼测光和光追累积按帧推进，垂直同步或 CPU 被占满时同样的秒数帧数少，换机位后的首张图曝光差到过 1.5 档。（`BotSettle.cs` 文件头）
- **看门狗在游戏外**，心跳必须从主线程写：主线程冻住、设备挂死都会让心跳停。看门狗检查放在启动器循环的最前面，因为第一次实测时对冻住的窗口调 `SetWindowPos` 把启动器自己卡住了。（`卡死检测.md`"实测"）
- **功率门控看功率不看利用率**：利用率对几乎不干活的内核也显示 99 %；一次 70 % 的变慢曾被归到错的进程上。
- **每张图自带条件记录，比较前先看指纹**：共用测试副本的配置会被别的运行留下脏值，一整局曾在参考路径追踪和曝光 4 下拍完才被发现。
- **默认原生，DLSS 显式**：本想默认 DLSS，11-13 的对照显示 DLSS / FSR 只有原生清晰度的约 72 %，于是保持原生，免得观感结论被污染。（`超分默认.md`）12-12 起实例里非保真需求默认用均衡档减轻压力。
- **显存名额按整卡实时读数**，上限 19 GB，一次只有一个实例在载入（峰值不叠加）；另有物理内存和提交余量门槛，因为名额只算显存时四个实例把 64 GB 内存用到只剩 1.8 GB。
- **用户优先分两级**：用户在玩任何游戏时，我们的进程降 CPU 和 GPU 调度优先级、同时最多 1 个；用户自己的 KKS 在跑时，所有实例结束游戏、放开名额和锁，不开始任何运行和构建，结束后脚本从头重跑（半截结果不当整份用）。
- **放弃过的**：`loadasync=1`（瓶颈在主线程不在读取）；`steady=` 靠缩略图判断稳定（多数时候等到超时），后来改为按条件等，`pershot` 默认 0。

## 5. 约束

| 规矩 | 原因 |
|---|---|
| H 内容（彻底脱光、H 场景、体位、H 动作、抽插、体液）的 API 只在 `kksbot.h.HBot`，文档只在 `docs/bot_h/`，脚本只在 `scripts_h/`；非 H 的文档和脚本完全不涉及 | 唯一的硬要求；普通渲染不用看 H 那边，审计一眼看得出脚本会不会做这些 |
| 非 H 的拍摄默认穿泳装（`outfit=1`），换装后有人没穿衣服时 `Bot` 报错 | 同上 |
| A/B 两边同条件：同档位（超分图不和原生图比）、都单开或都并开、都新载入或都复用，前后紧挨着交替跑 | 并开时噪声高一级；机器负载会漂（一下午 15–20 %）；第一次载入的曝光会在两个状态间跳 |
| 性能数字必须带负载条件：`LoadMonitor` 的摘要、`power_gate.json`、`machine.py` 的内存和换页情况、有没有别的实例或构建 | 没有它，变慢归不到原因上 |
| 结果正好符合预期时，先核对测量工具本身（被比的东西确实换过了吗、量的是不是画面里那个角色、拍到的是不是有光追的帧） | Studio 量错过角色；缺插件的实例被当成功能差异；一整局测的是路径追踪噪点 |
| 看门狗和清理只结束自己启动的游戏进程（按自己记下的进程对象 / PID），永远不结束用户的游戏 | 用户自己开的游戏没有看门狗，一律不碰 |
| 渲染结果和渲染缓存不删 | 留作前后对比 |
| 有游戏在跑时不编译原生 / 着色器；用户的游戏在跑时什么都不编、什么运行都不开始 | 构建抢 CPU 和内存会让游戏卡顿，曾撞上实机测试 |
| 计时测量独占显卡（`load='heavy'`，可加 `power_gate`）；其余按档位并行：`fastest` / `fast` / `balanced` / `faithful` / `heavy` | 并行时 GPU 被分摊，帧时间不能当性能数据 |
| 不要在自己的 shell 里打开锁文件"等空闲" | 自己等自己，后面的线一起卡住（11-12 发生过） |
| 安装只在拿到锁、确认那份游戏关着之后；`BUILD_HOLD.md` 在时不安装 | 共用的测试副本不能被半途换掉插件 |
| 只装进测试副本；用户的稳定版和用户自己玩的那份永远不碰 | — |
| DLSS / FSR / Streamline 的二进制不随仓库分发，使用者自行获取 | 许可证 |

## 6. 档位、名额、优先级（实例里）

| 档 | 画面 | 载入峰值 / 稳定显存 | 同时最多 |
|---|---|---|---|
| `fastest` | 1080p 输出加超分 | 约 5.2 / 3.3 GB（没实测，按快速档推） | 6 |
| `fast` | 1080p，无 MSAA | 约 6.1 / 3.9 GB | 4 |
| `balanced`（默认） | 4K 输出，FSR Quality | 约 8.4 / 4.7 GB | 3 |
| `faithful` | 4K 原生，MSAA 8x | 约 9 / 6 GB | 2 |
| `heavy` | 17 人地图、大 Studio 场景 | 12 GB | 1（独占） |

数值取自 `launch.py` 的 `TIERS`；使用手册里的写法略有出入（如均衡 8.2 / 4.6 GB、快速 6.0 / 3.8 GB），以代码为准。

- 保真档只用于：最终验收整图、逐像素对拍、噪点 / 锐度 / 抗锯齿判断。
- `KKSBOT_PRIORITY=high|normal|low`：有更高优先级的在等时不拿名额；每等 10 分钟升一级，但不会升到 high（`e6a032c`）。
- 看板：`python tools/rtbot/sched_view.py`。

## 7. 构建与验证

仓库里的脚本写死了原开发机的盘符和目录（`-Game` 默认值、锁文件和队列目录、看板读的状态目录）。接手后先改成自己的路径；检出根目录的 `local.game.txt`（不进 git）决定这条线用哪份测试副本。

```
tools\rtbot\build_bot.ps1 [-Install]                         # bin\KKS_RTBot\KKS_RTBot.dll；-Install 要游戏关着
python tools/rtbot/gen_api.py                                # 改了命令之后重新生成两份 API.md
python tools/rtbot/scripts/api_smoke.py                      # 自检：该拒绝的被拒绝、设置放回、任务跑通、各类命令、自动判定
python tools/rtbot/scripts/watchdog_check.py --install       # 冻住主线程 300 s，约 180 s 后被结束并报出原因
python tools/rtbot/scripts/look_bench.py --install --note "改了什么"
python -m kksbot.fingerprint 修前.png 修后.png                # 在 tools/rtbot 下运行
```

算通过：

- `api_smoke.py` 退出码 0（`Checks` 全过）。
- `watchdog_check.py`：`hung.json` 写明最后的命令，`game_hung.log` 在，启动器结束、锁放开。
- 观感基准集：`renders\look_bench\<时间>\report.md` 里"比上一次变差的项"为空或逐项有解释；"塑料 / 廉价 / 没有肉感"仍要看并排图下排的脸部局部，指标只是佐证。
- 比较两张图前 `fingerprint` 没有 `!` 警告。

## 8. 已知问题与下一步

- `docs/bot/使用手册.md` 第 4 节"启动到标题约 14 s"与后来 185 次启动的中位数 27 s 不符，手册没改。
- 工作目录的 `tools/rtbot/` 里有二十多个 `.bak_*` 手动备份，它们被 `.gitignore` 排除、不在 git 里，不用管。
- `look_bench.yaml` 的参考图（壁纸视频帧、卡作者原图）在仓库外，换机器要重放并改路径；这些图不能随仓库分发。
- 主体遮罩是骨骼胶囊，近似；Studio 只量一个角色；快速模式和 4K 的锐度类指标不能互比。
- `kksbot/fingerprint.py` 首次提交（`e37744a`）说明里写"还没在游戏里跑过"；之后是否补跑：未核实。
- `dlss-bot` 的 16 个提交待恢复后再合。

## 9. 工作过程

| 阶段 | 内容 | 代表提交 | 文档 |
|---|---|---|---|
| 10-30 起 | 任务文件模式的 bot（0.6.x）：自由 H / 主游戏场景、机位、扫描、连拍 | `ccee8ed`、`b8b0cc4`、`061abda` | `RtBot.cs` 文件头 |
| 11-03 | 用户玩游戏时由启动器占着渲染锁 | `be38344` | — |
| 11-04 | 0.7.0 脚本 API、保留场景、每张图的记录、比较工具、自动判定；H 分开 | `c79b344`、`63c5d85`、`807a653` | `完善需求.md`、`使用手册.md` 第 0 节、`docs/bot_h/` |
| 11-12 | 观感基准集；Studio 角色选择修正 | `1ad0007`、`0a97666` | `观感基准集.md` |
| 11-13 | 看门狗、超分模式（先默认 DLSS、同日改回原生）、功率门控、`with_lock.ps1`、安装重试和回滚、排队号牌、安装冻结 | `b9f9fda`、`232ed30`、`ad74cf0`、`73e951b`、`72e3015`、`5095a6d`、`46dfeb8` | `卡死检测.md`、`超分默认.md` |
| 11-14 | 负载申报、两个轻任务并行（分支 `dual-instance`） | `5ccd368` | `双实例.md` |
| 11-17/18 | 实例开关、保留场景复用的防护、`pershot` 默认 0、自由 H 直接进入、`HBot.reset()` | `aeb4ae4` 等 | `docs/standalone/使用手册.md` |
| 12-12 | E 核构建、内存门槛、均衡档默认、拍摄条件指纹 | `a53eadf`、`48d703d`、`725c93c`、`e37744a` | `双实例.md` 后三节、`使用手册.md` 4a |
| 12-13 | 用户优先、让路、调度看板、Studio 搭场景 | `d4b41cb`、`6877ee8`、`76fb89b`、`adda437` | — |
| 12-14/15 | 对照拍摄 `comparable()`、灰卡 | `6f39414`、`b01ea45` | `使用手册.md`"对照拍摄" |

分支：`look-bench`（`0a97666`）和 `dual-instance`（`5ccd368`）已全部在 `full-test` 里；`dlss-bot` 见第 2 节。bot 的大部分工作直接提交在主线和各线的分支上，没有单独的长期分支（`git log full-test -- tools/rtbot docs/bot docs/bot_h` 约 770 个提交）。

接手时的阅读顺序：`docs/bot/使用手册.md` → `docs/bot/API.md`（生成的调用表）→ `双实例.md` → `卡死检测.md` → 需要时再看 `观感基准集.md`、`超分默认.md`；H 只在做 H 时看 `docs/bot_h/`。
