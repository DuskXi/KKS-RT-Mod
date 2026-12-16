# tools 目录说明

这里放的是开发和测试用的工具，不是 mod 本身（mod 在 `native\`、`managed\`、`unity\`）。文件一千多个，绝大多数集中在 `rtbot\jobs`（任务文件）和 `rtbot\scripts`、`rtbot\scripts_h`（一次性的实验脚本）里；真正的入口只有十来个，下面先列入口，再逐个目录说明。

几个反复出现的词：

- **测试副本**：专门用来测试的一份游戏拷贝，插件只装进它；自己玩的那份游戏不碰。
- **实例**：从测试副本派生的一个私有游戏目录（大文件用只读联接），可以几个同时运行，见 `standalone\`。
- **bot**：装在游戏里的测试插件，按任务文件或 Python 脚本载入场景、摆机位、拍图，见 `rtbot\`。
- **渲染锁**：一个锁文件，决定谁现在可以开游戏或做重的构建，见 `rtbot\README.md`。

## 我想做某事，用哪个工具

| 我想 | 用 | 说明在 |
|---|---|---|
| 告诉脚本游戏和状态目录在哪 | 仓库根的 `local.paths.json`；`python tools\kks_paths.py` 打印脚本实际读到的值 | `docs\open\本机路径配置.md` |
| 编译 bot 并装进测试副本 | `tools\rtbot\build_bot.ps1 [-Install]` | `rtbot\README.md` |
| 按任务文件出一组图 | `tools\rtbot\run_jobs.ps1 -Jobs <名字>,<名字>` | `rtbot\README.md` |
| 写一个实验脚本（载场景、改设置、拍图、比较） | Python 包 `tools\rtbot\kksbot`，脚本放 `tools\rtbot\scripts\` | `docs\bot\使用手册.md` 第 0 节、`docs\bot\API.md` |
| 画面改动后整组重拍并出指标报告 | `python tools\rtbot\scripts\look_bench.py --install` | `docs\bot\观感基准集.md` |
| 检查 bot 自身是否正常 | `python tools\rtbot\scripts\api_smoke.py` | `rtbot\README.md` |
| 建一个实例、同时开多个实例 | `python tools\standalone\kksr\instance.py build <名字>`；现有脚本加环境变量 `KKSBOT_INSTANCE=1` | `standalone\README.md`、`docs\standalone\使用手册.md` |
| 看调度状况（谁占着锁、谁在排队、显存名额） | `python tools\rtbot\sched_view.py [端口]`，只读网页 | 文件头注释 |
| 看调度为什么认为「用户在玩游戏」 | `python tools\standalone\kksr\usergame.py` | `docs\standalone\使用手册.md` |
| 让一个离线 GPU 程序和实例一起排队 | `python tools\standalone\kksr\gpu_slot.py --mb <显存上限> -- <程序>` | `docs\standalone\使用手册.md` |
| 在渲染锁下跑一个构建或离线脚本 | `tools\rtbot\with_lock.ps1 -Script <脚本>` | `docs\bot\双实例.md` |
| 做第二份测试副本 | `python -I tools\rtbot\make_test_copy.py <已有副本> <新副本>` | 文件头注释 |
| 自己开游戏时让 bot 自动排队等待 | `tools\launch\launch.bat`、`launch_studio.bat` | `launch\KKS_launch_with_lock.ps1` 文件头 |
| 查卡死转储 | `python tools\hang_read.py <转储文件夹>` | 文件头注释 |
| 读显存探针的记录 | `tools\vram\` 下的脚本 | `vram\README.md` |
| 本地看文档站 | `pip install -r tools\docs\requirements.txt` 后 `mkdocs serve` | 仓库根 `README.md` |

## 顶层文件

| 文件 | 是什么 | 状态 |
|---|---|---|
| `kks_paths.py` | 本机路径配置的 Python 一侧：测试副本、共享状态目录、「自己的游戏」等都从这里读。常用函数 `game()`、`card()`、`state()`、`notes()`、`user_game()`、`expand_job()`。直接运行会打印当前读到的值 | 在用，几乎所有脚本都引用 |
| `kks_paths.ps1` | 同一套配置的 PowerShell 一侧（点引用）：给出 `$KksTestCopy`、`$KksStateRoot` 等变量和 `Assert-KksTestCopy`、`Test-KksUserGame`、`Expand-KksJobLine` 等函数 | 在用 |
| `build_affinity.ps1` | 构建时的 CPU 亲和性：有游戏在跑时把构建限制在一部分核心上，由 `build.ps1` 和 `build_shaders.ps1` 点引用。掩码按一种 32 逻辑核的处理器写的，别的核数下不设置；环境变量 `KKS_BUILD_AFFINITY` 可覆盖 | 在用 |
| `hang_read.py` | 读原生桥写出的卡死转储（`hang_*` 文件夹），打印一页报告：卡在哪一帧哪个阶段、可疑的加速结构实例等。可以给单个转储，也可以给转储目录（读最新的一份） | 在用 |

两份路径文件的键和读取顺序相同，说明在 `docs\open\本机路径配置.md`。写新脚本时不要写盘符路径，经它们取。

## 子目录

| 目录 | 是什么 | 入口 | 状态 |
|---|---|---|---|
| `rtbot\` | 渲染 bot：游戏内插件的 C# 源码、启动与排队脚本、Python 包 `kksbot`、任务文件、实验脚本、调度看板。文件最多的目录 | `rtbot\README.md` | 在用，测试的主要手段 |
| `standalone\` | 独立渲染器的 Python 一侧 `kksr\`（建实例、启动、显存名额、让路、对拍），加两个 PowerShell 小工具 | `standalone\README.md` | 在用 |
| `launch\` | 给人用的游戏启动器：启动游戏并在游戏开着期间持有渲染锁，bot 自动排队。`launch.bat` / `launch_studio.bat` 调 `KKS_launch_with_lock.ps1`；`KKS_install_and_launch.ps1` 先安装本工作目录的构建再启动 | `launch.bat` | 在用 |
| `publish\` | `check_paths.py`：查脚本里残留的盘符路径（应为 0） |
| `vram\` | 显存线的测量脚本：读性能探针的 CSV、按进程看显存、内存归因等，约三十个。自带 `README.md`（只介绍了其中几个，其余看各文件头） | `vram\README.md` | 领域专用 |
| `hdr\` | HDR10 输出的离线检查：`stage0.py`（离线做 SDR / HDR 成对图）、`mapping.py`（离线映射）、`check_layer.py` 和 `check_frame.py`（读回输出层核对码值）、`hdr_files.py`（写给人眼看的 HDR 图片）、`jxr.cpp`（JPEG XR 读写小程序）、`trials\`（输出层的三个 C++ 试验） | 各文件头的用法行 | 领域专用，现状见 `docs\open\HDR与超分.md` |
| `liquid_neural\` | 液体线的神经网络 MPM 旁路进程（与游戏同机、经本地套接字通信）：`rtmpm_sidecar_v2.py` 是当前版本，`rtmpm_sidecar.py` 是它取代的 v0.1；其余是不带游戏的检查（`gpu_probe_run.py`、`sidecar_probe.py`、`v2_*.py`）和 `start_user_test.ps1`。网络本身的运行包在仓库之外（v2 用 `--pkg` 指定位置） | `rtmpm_sidecar_v2.py` | 领域专用，现状见 `docs\open\液体.md` |
| `liquid_offline\` | 液体离线模拟的两个辅助：`prep_scene.py`（把导出的场景和规则包压平成求解器测试能读的文本）、`encode.sh`（把原始帧编码成视频和排图） | 各文件头 | 领域专用 |
| `materials\` | 材质系统的工具：`KKSRT.Tool\`（游戏外校验规则包的命令行程序，`build_tool.ps1` 编译）、`build_examples.ps1`（编译 `sdk\examples` 的示例插件）、`gen_shader_manual.py`（生成 `docs\materials\着色器参数手册.md`）、`port_legacy.py`（把旧的硬编码材质表搬进默认规则包）、`make_ab_jobs.py` 和 `ab_compare.py`（材质系统上线时的 A/B 任务生成与像素比较）、`water_wave_check.py`（水面波的数值核对） | 各文件头 | 前三个在用；`port_legacy.py`、`make_ab_jobs.py` 是迁移时的工具 |
| `photoreal\` | 拟真风格的相机依据：`camera_response.py` 从公开的色卡 RAW / JPEG 数据集量真实相机的响应，`camera_judge.py` 逐台评判 | 各文件头 | 一次性的测量，留作依据 |
| `psotime\` | 一个 C++ 小程序 `psotime.cpp`：量显卡驱动编译光追管线各着色器的耗时。编译方法未核实（仓库里没有找到对应的构建脚本） | `psotime.cpp` 文件头 | 一次性的测量 |
| `skin\` | 只有 `nipple_relief\`：三个离线脚本，在导出的贴图上预览乳头浮雕算法的效果（`nip_relief.py`、`nip_sheet.py`、`nip_v2.py`） | 各文件头 | 一次性的实验 |
| `docs\` | 只有 `requirements.txt`：文档站（MkDocs）的 Python 依赖 | — | 在用 |

## 怎么分辨「工具」和「实验脚本」

- **工具**有稳定的用法，文档里会提到：上面两张表里的入口、`rtbot\` 顶层的脚本、`rtbot\kksbot\`、`standalone\kksr\` 顶层的模块。
- **实验脚本**是为回答某一个问题写的，文件头第一段写着日期和起因，跑完留作记录和以后回归用。它们在 `rtbot\scripts\`、`rtbot\scripts_h\`、`rtbot\jobs\`、`standalone\kksr\trials\`，以及 `vram\`、`hdr\trials\` 里。可以当范例读，但不要当成稳定接口，参数和引用的人物卡、场景随时可能对不上。
- 实验脚本和任务文件里引用的人物卡、Studio 场景是原开发机上的资产，仓库不含；换成自己有的再跑（`docs\open\本机路径配置.md`「已知的例外」）。
- `rtbot\scripts_h\` 是成人内容（H 场景、体液）相关的测试脚本，与其它脚本分开放，对应的文档在 `docs\bot_h\`。做普通渲染不需要看它。

## 运行环境

- 需要本机路径的 PowerShell 脚本在开头点引用 `kks_paths.ps1`，Python 脚本在开头 `import kks_paths`。它们按脚本自己的位置找到 `tools\`，所以从哪个目录运行都可以。
- Python 脚本的第三方依赖没有统一的清单（`tools\docs\requirements.txt` 只管文档站）。从导入语句看，绝大多数只用标准库加 `numpy` 和 `Pillow`；个别脚本另用 `yaml`、`scipy`、`psutil`、`torch`。是否还有别的未核实，缺什么按报错装。
- 文件头用法里写 `python -I` 的脚本按那样运行（Python 的隔离模式：忽略 `PYTHON*` 环境变量和用户的 site 目录）。

## 几条通用的规矩

这些规矩由脚本自己执行，理由和细节在 `docs\open\bot与测试工具.md` 第 5 节：

- 插件只装进测试副本和实例；配置里 `userGame`（自己玩的那份游戏）永远不是安装或运行的目标。
- 有游戏在跑时不做原生、Rust、着色器的构建；机器的主人自己在玩游戏时，任何运行和构建都不开始。
- 脚本只结束自己启动的游戏进程。
- 渲染结果和渲染缓存不删，留作前后对比。

## 先读什么

1. `docs\open\本机路径配置.md`：不配路径，需要游戏的脚本会直接报错停下。
2. `rtbot\README.md`：bot 的组成、两种用法、排队规矩。
3. `docs\bot\使用手册.md`：bot 的完整用法。
4. 需要并行跑多局时：`standalone\README.md`，再看仓库根 `standalone\README.md`（独立渲染器的源码）。
