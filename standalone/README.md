# 独立渲染器的源码（standalone）

「独立渲染器」不是另写的一个渲染程序。它仍然运行游戏自己的引擎（Unity 2019.4）和游戏的程序集，造人、载地图都调游戏的原代码；不同的是它从一个**实例**启动，并由我们的宿主插件接管或跳过游戏流程（Logo、标题菜单、存档）。实例是从测试副本派生出的私有游戏目录：引擎和配置是拷贝，大的资产目录是只读联接，所以可以同时开几个，互不干扰，也不会写回测试副本。mod（`native\`、`managed\`、`unity\`）在实例里原样加载，不为它改一个字节。

这个目录是进到游戏进程里的那部分源码（C#、Rust、C++）。在游戏外负责建实例、启动、排队和分配显存的是 Python，在 `tools\standalone\kksr\`，见 `tools\standalone\README.md`。

领域总览（现状、开关、约束、放弃过的方案）在 `docs\open\独立渲染器.md`，用法在 `docs\standalone\使用手册.md`。

## 目录一览

| 目录 | 语言 | 是什么 | 产出 | 构建脚本 |
|---|---|---|---|---|
| `host\` | C# | 宿主插件 `KKSR Host`：只在实例里工作，接管游戏流程，带各种载入缓存和按条件落定 | `bin\KKSR_Host\KKSR.Host.dll` | `build_host.ps1` |
| `probe\` | C# | 探针 `KKSR Probe` 和定格 `KKSR Stage`（同一个 DLL 里的两个插件）：只读地导出一帧的渲染输入；把人物定在固定时刻 | `bin\KKSR_Probe\KKSR.Probe.dll`，外加 `globals.txt`、`keywords.txt`、`timers.txt` | `build_host.ps1` |
| `texcache\` | Rust | 贴图缓存的原生部分：内容哈希、内存映射读、后台线程写 | `obj\texcache\release\kksr_texcache.dll`，由 `build_host.ps1` 拷进 `bin\KKSR_Host\` | `cargo`（见下） |
| `loader\` | Rust | 并行加载的原生部分：在工作线程上用 Unity 的 D3D11 设备建贴图；BC7 回读（`readback.rs`） | `obj\loader\release\kksr_loader.dll`，同样拷进 `bin\KKSR_Host\` | `cargo`（见下） |
| `app\` | C++ | 我们自己的启动程序：自己加载 `UnityPlayer.dll` 并调用 `UnityMain`，不再启动游戏的 exe | `bin\KKSR_App\KKSR.exe`、`KKSRStudio.exe`（同一个文件两个名字） | `build_app.ps1` |
| `patcher\` | C# | BepInEx 预加载补丁：让插件看到的进程名仍是游戏的名字，按进程名挑游戏的插件才会照常加载 | `bin\KKSR_App\KKSR.AppPatcher.dll` | `build_app.ps1` |

## 各部分

### host\ 宿主插件

入口是 `HostPlugin.cs` 的 `HostPlugin` 类。它只在进程带 `-kksr <会话目录>` 参数启动时工作；装在别处（没有这个参数）时什么都不做。会话目录是一局运行放命令、图片和日志的文件夹。

| 文件 / 子目录 | 内容 |
|---|---|
| `HostPlugin.cs` | 流程重定向：游戏的 Init 场景照常跑完，本来要进的卡片转换和 Logo 改成直接进标题；挡掉游戏的存档写入；到标题后写 `host_ready.json`。还处理后装（`-kksr-late`：mod 和 bot 在到标题后才载入）、预热池待命（`-kksr-pool`）、静音 |
| `HostCommands.cs` | 宿主自己的命令通道：`<会话目录>\host\inbox\<id>.json` 进、`host\outbox\<id>.json` 出，一次一条。Python 一侧是 `tools\standalone\kksr\assemble.py` 的 `host()` |
| `Clock\` | 时间和等待：`Settle.cs` 按条件落定（人物载完、光追就绪、材质接管静下来、曝光到位等全部满足才算稳定，代替固定秒数）；`NoFade.cs` 让淡入淡出一帧完成；`NoRenderWhileLoading.cs` 载入期间不渲染（试验，默认关） |
| `Loader\` | 载入加速：`Residency.cs` 资产驻留、`AssetRepeat.cs` 重复的资产请求直接回答、`CardAhead.cs` 在工作线程预先解析人物卡的扩展数据、`QuietAudio.cs` 静音实例不读地图音频、`Prefetch.cs` 资源预读（已放弃，默认关） |
| `TexCache.cs`、`Bc7Cache.cs`、`MeNormalCheck.cs`、`MeNormalMemo.cs` | 四个缓存或捷径，各自文件头写明开关、键和校验办法。前两个调用 `kksr_texcache.dll` / `kksr_loader.dll` |
| `KksLib\` | 「控制反转」第一步：`Library.cs` 不进标题，`Maps.cs` 由宿主直接调主游戏的地图，`Quit.cs` 走游戏自己的退出。由环境变量 `KKSR_LIB` 控制 |
| `Trials\` | 前置试验和泄漏诊断的命令（`LoopTrials.cs`、`FreeHTrial.cs`、`BundleTrial.cs`、`LoaderTrial.cs`、`Holders.cs`、`ObjectCensus.cs` 等），挂在宿主命令通道上，做完保留供回归 |
| `Json.cs` | 自带的小型 JSON 读写（`probe\Json.cs` 是另一份） |

哪些功能默认开、哪些只是开关后的试验，以 `tools\standalone\kksr\launch.py` 的 `instance_env()` 为准（全部 `KKSR_*` 环境变量的默认值在那里），说明在 `docs\open\独立渲染器.md` 第 2 节。

### probe\ 探针与定格

同一个 DLL 既装进实例，也装进测试副本（`tools\standalone\install_probe.ps1`），这样同一场景在游戏里和在实例里可以逐项比较。两个插件平时什么都不做，等会话目录里出现请求文件。会话目录取自命令行的 `-kksr` 或 `-rtbot-serve`，或环境变量 `KKSR_PROBE_DIR`。

| 文件 | 内容 |
|---|---|
| `Probe.cs` | `ProbePlugin`：`<会话目录>\probe\request.json` 触发，在下一帧末把引擎设置、相机、灯、环境、全局着色器量、每个渲染器及其材质和贴图、人物骨骼、插件及其设置写成 JSON。只读，不改场景 |
| `Stage.cs` | `StagePlugin`（定格）：`<会话目录>\probe\stage.json` 触发，把所有人物定在动画的某个时刻、固定表情，使两次运行的姿势相同 |
| `StageCapture.cs`、`StageClone.cs`、`StageRestore.cs`、`StageCompare.cs` | 整角色的抓取、克隆、重建、比较。试验的结论是不能当功能用，只留作诊断工具（`docs\open\独立渲染器.md` 第 4 节） |
| `Timers.cs`、`timers.txt` | 载入计时：给 `timers.txt` 里列出的方法（一行一个 `类型::方法`）计时 |
| `Phases.cs` | 按 Unity 主循环的各阶段统计主线程时间 |
| `Memory.cs`、`TextureLedger.cs` | 内存账；贴图账（记录每次图片解码，贴图缓存的依据） |

`globals.txt` 和 `keywords.txt` 不是手写的：`build_host.ps1` 扫描 `managed\` 和 `tools\rtbot\` 的 C# 源码，把 mod 设置过的全局着色器量名字和关键字列出来，探针按这两份名单读值。

### texcache\ 与 loader\（Rust）

两个都是只用标准库的小型动态库，被宿主用 `DllImport` 调用。它们不由 `build_host.ps1` 编译，要单独构建，`build_host.ps1` 只把上一次构建的结果带进 `bin\KKSR_Host\`：

```
cd standalone\texcache
cargo build --release --target-dir <仓库根>\obj\texcache

cd standalone\loader
cargo build --release --target-dir <仓库根>\obj\loader
```

`kksr_texcache.dll` 缺失时，`tools\standalone\kksr\instance.py` 建实例前会自动构建它（机器上有 `cargo` 的话）；`kksr_loader.dll` 没有找到自动构建的地方，需要手动。原生构建应在没有游戏运行时做。

### app\ 与 patcher\

「控制反转」第二步，默认关（环境变量 `KKSR_APP=1` 打开）。`kksr_app.cpp` 的文件头解释了原理：游戏的 exe 只是一个调用 `UnityMain` 的外壳，`KKSR.exe` 自己做这件事，于是进程是我们的，游戏成了其中的库。程序从自己的文件名推出数据目录（实例里有名为 `KKSR_Data`、`KKSRStudio_Data` 的目录链接指向游戏的数据目录）。它还用作业对象保证自己结束时子进程跟着结束，并接受 `-kksr-owner <脚本的进程号>`，脚本没了就让宿主走正常退出。

`patcher\ProcessName.cs` 解决随之而来的问题：很多插件声明了只在名为 `KoikatsuSunshine` / `CharaStudio` 的进程里加载，补丁让 BepInEx 把 `KKSR.exe` 报成那个名字。它不修改任何程序集，在别的进程里不起作用。

## 构建

```
.\standalone\build_host.ps1 [-Game <测试副本>]     # 探针和宿主（C#），并带上已有的两个 Rust 动态库
.\standalone\build_app.ps1  [-Game <测试副本>]     # KKSR.exe、KKSRStudio.exe、KKSR.AppPatcher.dll
```

- 不给 `-Game` 时用本机路径配置里的测试副本（`docs\open\本机路径配置.md`）；编译只读它的程序集，不往里装东西。
- `build_host.ps1` 自己会等：机器主人自己的游戏在跑、或有重任务独占着渲染锁时不开始。所以**不要**把它包在 `tools\rtbot\with_lock.ps1` 里跑，里外会互相等（`docs\open\独立渲染器.md` 第 5 节）。
- `build_app.ps1` 用 MSVC 编译 C++，开始前等机器主人的游戏退出。
- 两个脚本都不安装。探针进测试副本用 `tools\standalone\install_probe.ps1`；宿主、探针、`KKSR_App` 进实例由 `instance.py build` 完成。
- `build_host.ps1` 文件头提到的 `install_probe.py` 并不存在，实际文件是 `tools\standalone\install_probe.ps1`。

## 各部分怎么配合

一局运行从外到内是这样的：

1. `instance.py build <名字>` 建实例：拷贝引擎、数据目录和 BepInEx，联接资产目录，把本工作目录 `bin\` 里的 mod、bot、`KKSR_Host`、`KKSR_Probe`（以及有的话 `KKSR_App`）放进去。
2. `launch.py` 的 `InstanceSession` 排队拿渲染锁和显存名额，然后带 `-rtbot-serve <会话目录> -kksr <会话目录>` 启动实例里的游戏 exe（或 `KKSR.exe`）。
3. 进程里 BepInEx 照常加载全部插件；`KKSR Host` 看到 `-kksr`，把流程引到标题并挡掉存档；需要时调用两个 Rust 库做缓存和并行建贴图。
4. 渲染 bot（`tools\rtbot`，同一个 `KKS_RTBot.dll`）和在普通游戏里一样从会话目录收命令：载场景、拍图。
5. 出图前的准备走另外两条通道：按条件落定是宿主命令通道上的 `settle`，定格是写 `probe\stage.json`（格式见 `Stage.cs` 文件头）。
6. 需要对拍时，脚本写 `probe\request.json`，探针导出这一帧；`tools\standalone\kksr\parity.py` 比较游戏和实例的两份导出，以及两边的图。

## 与 tools\standalone\kksr\ 的分工

| | 这个目录（`standalone\`） | `tools\standalone\kksr\` |
|---|---|---|
| 在哪运行 | 游戏进程里（插件、原生库），或就是那个进程（`KKSR.exe`） | 游戏进程外，Python |
| 负责 | 接管流程、载入缓存、落定、导出渲染输入、定格 | 建实例、启动、渲染锁和显存名额、优先级和让路、对拍和判定、各试验的驱动脚本 |
| 怎么对话 | 读会话目录里的请求文件，写回答文件 | 写请求文件，读回答；环境变量 `KKSR_*` 传开关 |
| 脚本作者看到的接口 | 无（不直接调用） | `tools\rtbot\kksbot\standalone.py` 的 `Renderer`，或给现有脚本设 `KKSBOT_INSTANCE=1` |

## 阅读顺序

1. `docs\standalone\使用手册.md`：先知道它怎么用、有哪些规矩。
2. `host\HostPlugin.cs` 的文件头和 `Awake` 附近：实例和普通游戏的全部差别从这里开始。
3. `probe\Probe.cs` 的文件头：探针导出什么、怎么触发。然后 `probe\Stage.cs`。
4. `host\HostCommands.cs`，再看 `host\Clock\Settle.cs`：命令通道和最常用的一条命令。
5. `host\TexCache.cs` 和 `texcache\src\lib.rs`：一个缓存从 C# 到 Rust 的完整例子，包括键和校验的约定。
6. `host\Loader\`，需要时看 `loader\src\lib.rs`。
7. `host\KksLib\`、`app\kksr_app.cpp`、`patcher\ProcessName.cs`：控制反转的两步。
8. `host\Trials\` 只在要复查某个试验时看。

## 文档

`docs\standalone\` 下：

| 文档 | 内容 |
|---|---|
| `使用手册.md` | 建实例、Python 接口、多实例和名额、落定、预热池、控制反转的开关、对拍 |
| `设计.md`、`系统设计.md` | 最初的取舍和设计稿。`系统设计.md` 里有一部分后来没有实现，清单见 `docs\open\独立渲染器.md` 第 2 节 |
| `控制反转规划.md` | 第二阶段（流程归宿主、并行加载）的规划和各前置试验 |
| `渲染管线.md`、`加载与并行.md`、`缓存与预装配.md` | 分专题的调研和设计 |
| `进度.md` | 按时间的实测记录和数字 |
| `提速总表_20261118.md` | 各项提速与原游戏同一步骤耗时的对照 |
| `开发任务书.md`、`交主线.md` | 工作包（WP）的划分；调研中发现、交给主线处理的事项 |
| `调研\` | 只读查游戏程序集得到的资料（渲染管线、加载链路、插件普查等） |
