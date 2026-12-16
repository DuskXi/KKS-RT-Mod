# RTMPM 一键安装（设计，未实现）

目标：玩家在设置面板（F7）的"液体"栏里点一次，就把神经网络液体求解器 RTMPM 装好；之后打开液体时它自动启动，游戏退出时自动关闭。
不需要手动装 Python、不需要设环境变量。

## 1. 发布物

同一个 GitHub Release（仓库 `DuskXi/KKS-RT-Mod`，标签 `v0.10.84`）里放两个文件：

| 文件 | 内容 | 大小 |
|---|---|---|
| `KKS_RTBridge_v0.10.84.zip` | 插件本体（含液体模拟），解压到游戏文件夹 | 约 28 MB |
| `KKS_RTMPM_v0.2.5.zip` | RTMPM 包 `rtmpm_v02_semen`（`src/`、`weights/`、`pyproject.toml`、`uv.lock`、`README.md`、`LICENSE`）、边车脚本 `rtmpm_sidecar_v2.py`、规则包里液体用到的文件 | 约 45 MB |

RTMPM 在完成第一阶段训练之前没有自己的公开仓库，这一段时间它的代码和权重只以 `KKS_RTMPM_*.zip` 的形式随本仓库的 Release 发布（不提交进本仓库的 git）。

PyTorch 环境不进发布物：解压后 2.9 GB，超过 GitHub 单文件 2 GB 的上限；它里面的 CUDA 运行库也不由本项目再分发。
安装时按 `uv.lock` 从官方源装（PyPI、`download.pytorch.org/whl/cu130`），约 2.5 GB 下载。

插件里写死下载地址和 SHA-256：

```
https://github.com/DuskXi/KKS-RT-Mod/releases/download/v0.10.84/KKS_RTMPM_v0.2.5.zip
```

所以 RTMPM 包要先打好、算出 SHA-256，再编最终的插件。

## 2. 安装步骤（插件里）

沿用 `managed/Ui/DlssRuntimeDownload.cs` 的做法：只在玩家点击后联网，不跟随跳转，先写临时文件，校验通过才改名，每种失败都说原因和下一步。

1. **下载 RTMPM 包**：上面的地址，校验大小和 SHA-256，解压到 `游戏文件夹\BepInEx\KKS_RTMPM\v0.2.5\`
   （不放进 `plugins`：BepInEx 会把 `plugins` 下所有 DLL 当插件加载，而 PyTorch 自带大量 DLL）。
2. **下载 uv**：固定版本的 `uv-x86_64-pc-windows-msvc.zip`（astral-sh/uv 的 GitHub Release），校验写死的 SHA-256，放到同一文件夹。
3. **建环境**：`uv sync --frozen --python 3.12`，在包目录下生成 `.venv`。uv 自己下载 Python 3.12（python-build-standalone）。
   输出逐行写进日志，面板显示进度（下载了多少、在装哪个包）。
4. **自检**：用 `.venv` 里的 Python 跑 `import torch; torch.cuda.is_available()`，再跑一次边车的 `--device cuda` 预热。失败时说清楚原因：
   显卡驱动太旧（CUDA 13.0 需要的驱动版本）、显存不够、下载中断等。
5. 写一个 `installed.json`（版本、SHA-256、时间），面板据此显示"已安装"。

卸载：面板里一个按钮，删掉 `BepInEx\KKS_RTMPM\`。

## 3. 运行时

- 液体栏里"神经网络求解器（RTMPM）"开关打开、并且已安装时，插件在液体启动**之前**：
  1. 用 `CREATE_NO_WINDOW` 启动边车：`.venv\Scripts\python.exe -I rtmpm_sidecar_v2.py --port <端口> --pkg <包目录> --rules <规则目录>`，
     只监听 `127.0.0.1`；
  2. 把进程放进 Job 对象（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`），游戏退出或崩溃时它一定跟着结束；
  3. 在本进程里设 `LIQUID_AMPM_NEURAL=127.0.0.1:<端口>`（`ampm_rt.rs` 在 AMPM 启动时读环境变量，所以要赶在它之前）。
- 边车预热要几十秒：期间液体用插件自带的模拟，面板显示"RTMPM 预热中"。
- 关掉开关：结束边车，下一次液体启动回到自带模拟。

## 4. 边车脚本要改的地方

- 现在它从 `tools/kks_paths.py` 找包目录、从仓库的 `rules/kksrt-default` 读规则：打包版改成只认命令行参数 `--pkg`、`--rules`，
  找不到时直接报错退出，不依赖仓库目录结构。
- 端口被占用时换一个，并把实际端口写到标准输出的第一行，插件读它。

## 5. 还要定的和已定的

- RTMPM 包带一个 MIT 的 `LICENSE` 文件，版权行为 `Copyright (c) 2026 DuskXi`。
- CUDA 13.0 对显卡驱动的最低版本要求，写进面板提示和 `我的电脑能用吗.md`。
- 显存：RTMPM 和游戏共用一块显卡，要给出需要多少显存，以及显存档位低时是否默认不让开。
- RTMPM 有了自己的公开仓库以后（第一阶段训练完成后），`THIRD_PARTY.md` 和面板里改为给出它的链接。
