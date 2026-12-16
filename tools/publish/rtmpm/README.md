# KKS_RTMPM：神经网络液体求解器

RTMPM 是一个用神经网络做大步长 MPM（物质点法）的液体求解器。装上它以后，KKS RT Bridge 里的精液由它来模拟，
比插件自带的模拟更细（约 4 毫米的格子）。它还在早期阶段：现在用的是 v0.2.5，只训练了 15.6 毫秒和 31 毫秒两种时间步。

**不装它也能用液体**：KKS RT Bridge 自带一套液体模拟。RTMPM 是可选的增强。

## 要求

| 项目 | 要求 |
|---|---|
| KKS RT Bridge | 0.10.84 或更新，已经装好 |
| 显卡 | **NVIDIA**，驱动 580 版或更新（CUDA 13.0）。AMD 和 Intel 显卡用不了：RTMPM 用的是 PyTorch 的 CUDA 版 |
| 显存 | RTMPM 和游戏共用一块显卡，它自己要多少还没有量过；显存紧的话先只用插件自带的液体 |
| 磁盘 | 约 4 GB（Python、PyTorch 和依赖都装在本文件夹里） |
| 网络 | 安装时下载约 2.5 GB：uv 来自 GitHub（astral-sh/uv），Python 和依赖来自 PyPI 和 download.pytorch.org |

## 安装

1. 把压缩包**解压到游戏文件夹**（和 `KoikatsuSunshine.exe` 放在一起），系统问合并文件夹时选"是"。
   解压后是 `游戏文件夹\BepInEx\KKS_RTMPM\`。
   不要放进 `BepInEx\plugins`：BepInEx 会把那里所有的 DLL 当插件加载，而 PyTorch 自带大量 DLL。
2. 双击 `BepInEx\KKS_RTMPM\Install_RTMPM.cmd`，等它跑完，看到"安装完成"。第一次要几分钟到几十分钟，看网速。
   中途断了就再双击一次，已下载的部分不会重下。

## 使用

双击 `Start_Game_with_RTMPM.cmd`（或 `Start_Studio_with_RTMPM.cmd`）。它会：

1. 在后台启动 RTMPM（任务栏里一个最小化的窗口，第一次要编译约 4 分钟，之后快得多），等它就绪；
2. 把游戏设置里的"精液：动态网格 MPM"在这一局打开（RTMPM 接在它下面）；
3. 启动游戏；
4. 游戏退出后关掉 RTMPM，并把那一项改回原来的值。

直接双击 `KoikatsuSunshine.exe` 启动时，不用 RTMPM，液体用插件自带的模拟。

RTMPM 只在本机（127.0.0.1）上和游戏通信，不连外网。

## 卸载

删掉整个 `BepInEx\KKS_RTMPM` 文件夹即可，所有东西都在里面。

## 出问题时

- 安装的记录在 `logs\install.log`，RTMPM 运行的记录在 `logs\sidecar.log`。
- 安装和启动脚本失败时会写明原因和下一步怎么做。

## 文件夹里有什么

| 位置 | 是什么 |
|---|---|
| `rtmpm\` | RTMPM 本体：代码（`src\`）、权重（`weights\`）、依赖锁定文件（`pyproject.toml`、`uv.lock`）、它自己的说明 |
| `sidecar\` | 把 RTMPM 接到游戏上的程序，以及它读的液体参数（`rules\`，和 KKS RT Bridge 内置规则包里的一样） |
| `install.ps1`、`start.ps1` | 安装和启动脚本，上面的 `.cmd` 调用它们 |
| 安装后出现的 `tools\`、`python\`、`cache\`、`rtmpm\.venv\`、`logs\` | uv、Python、下载和编译缓存、运行环境、记录 |

## 许可证

RTMPM 和本文件夹里的脚本按 MIT 许可证发布，见 `LICENSE`。安装时下载的 Python、PyTorch 等按它们各自的许可证使用，
不随本压缩包分发。
