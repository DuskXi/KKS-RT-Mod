# 代码导览

仓库里每个主要目录都有一份 `README.md`，回答四个问题：这是什么、产出什么、入口在哪、从哪读起。这里把它们收在一起。

## 一张图看懂各目录的关系

```mermaid
flowchart LR
    game["游戏进程<br/>Koikatsu Sunshine（Unity 2019.4，D3D11）"]
    managed["managed\\<br/>BepInEx 插件（C#）"]
    native["native\\<br/>原生桥 DLL（C++）+ DXR 着色器（HLSL）"]
    rust["native\\rust\\<br/>液体宿主（Rust，D3D12）"]
    unity["unity\\KKSUnified<br/>统一着色器（打成着色器包）"]
    rules["rules\\<br/>规则包（YAML）"]
    webui["webui\\<br/>控制面板网页"]
    bot["tools\\rtbot<br/>渲染 bot + Python API"]
    sa["standalone\\ + tools\\standalone<br/>独立渲染器、实例与调度"]

    game --> managed
    managed -- "P/Invoke（RTB_*）" --> native
    native --> rust
    unity -- "着色器包" --> managed
    rules -- "材质 / 皮肤 / 灯的判定" --> managed
    webui -- "HTTP" --> managed
    bot -- "脚本驱动游戏出图" --> game
    sa -- "启动私有实例" --> game
```

## 每个目录

| 目录 | 是什么 | 入口 | 说明 |
|---|---|---|---|
| `native\` | 原生桥：在游戏的 D3D11 设备旁开 D3D12 设备做光追，DXR / 计算着色器 | `RTBridge.cpp` 末尾的导出函数、`RunFrame` | [原生桥](native.md) |
| `native\rust\` | 液体模拟的宿主（Rust） | `kks_liquid` | [液体宿主](rust.md) |
| `managed\` | BepInEx 插件：收集场景、接管材质、驱动原生桥、设置与面板 | `RtBridgePlugin.cs` | [插件](managed.md) |
| `unity\KKSUnified\` | 统一着色器的 Unity 工程，`build_shaders.ps1` 把它打成着色器包 | `Assets\KKSUnified\Shaders` | [统一着色器](unity.md) |
| `standalone\` | 独立渲染器的宿主、加载器、补丁器、贴图缓存 | `build_host.ps1` | [独立渲染器](standalone.md) |
| `tools\` | 构建之外的全部工具 | 见说明里的「想做某事 → 用哪个」表 | [工具](tools.md) |
| `tools\rtbot\` | 渲染 bot：游戏内插件、排队、Python 库、任务文件、实验脚本 | `run_jobs.ps1`、`kksbot\` | [渲染 bot](rtbot.md) |
| `tools\standalone\` | 实例的建立、启动、显存名额与让路 | `kksr\launch.py` | [实例与调度](kksr.md) |
| `rules\` | 默认规则包 | `kksrt-default\pack.yaml` | [规则包](rules.md) |
| `sdk\` | 给第三方插件的 SDK、示例、Schema | `examples\` | [SDK](sdk.md) |
| `webui\` | 控制面板的网页界面（Vue） | `src\` | [控制面板](webui.md) |
| `test\` | 不开游戏的测试程序 | `BridgeTest.cpp` | [测试程序](test.md) |

## 已知的结构问题

目录说明讲的是现状。下面这些是读代码时确实会绊住人的地方，尚未整理：

- `native\RTBridge.cpp` 约 9900 行、`managed\RtBridgePlugin.cs` 约 16000 行，都是单文件、没有分节标记；`native\README.md` 末尾有拆分建议。
- `native\` 里几个头文件不是独立头，在 `RTBridge.cpp` 中途被包含并依赖前文。
- `managed\` 顶层平铺了皮肤、身体、体液的十几个文件，个别文件所在目录与内容不符。
- `tools\rtbot\jobs\` 的六百多个任务文件和 `scripts\` 的实验脚本大多是一次性的，固定回归用的只有少数几个（见渲染 bot 的说明）。
