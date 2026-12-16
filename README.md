# KKS RT Bridge

**简体中文** | [English](README.en.md)

给恋活 Sunshine（Koikatsu Sunshine，Unity 2019.4、D3D11）加上硬件光线追踪的 BepInEx mod，以及建在它上面的一整套渲染改造。

游戏本身跑在 D3D11 上，没有光追接口。这个插件在游戏的 D3D11 设备旁边、同一张显卡上另开一个 D3D12 设备做 DXR 光追，
两边用共享贴图和共享同步对象交换结果，再用自己的统一着色器接管人物和场景的着色。

重点是两件事：**实时光线追踪**（直接光、间接光、反射、空气光）和**皮肤光学**（光在皮肤里的散射、吸收和表面反射）。其余部分围绕它们展开。

**文档站：<https://kksrt.kaltsit.dev/>**（玩家指南、设计文档，和仓库里的 `docs/` 同一份）

**状态：开发中的测试版。** 给玩家的压缩包放在本仓库的 [Releases 页](../../releases)（那里还没有文件，就是还没有发布）；装法见[安装](docs/玩家指南/安装.md)。
代码、设计文档、各领域的接手说明都在这个仓库里，目标是让别的开发者能读懂并接手。只在 RTX 4090 / Windows 11 上开发和测试过；需要支持 DXR 1.1 的显卡（NVIDIA RTX 20 系、AMD RX 6000 系、Intel Arc 起），见下面"依赖和前置 mod"。

## 有什么

| 领域 | 内容 |
|---|---|
| 光照与光追核心 | D3D11↔D3D12 桥、加速结构、灯具识别与多灯、间接光、空气光、眼睛适应式曝光 |
| 着色器与三种风格 | 统一着色器；二次元 / 写实 / 拟真三种渲染风格 |
| 皮肤光学 | 次表面散射、油层、肤色规则、血色与血管；含软组织与黏膜 |
| 液体 | 自研液体模拟（Rust + D3D12）、液体物性、液体表面着色；凝胶类液体的神经网络求解器（RTMPM）仍在早期阶段 |
| 材质 | 衣服、头发、场景物体的接管；人物卡兼容 |
| 插件系统 | 规则包、SDK（C++ / C#）、设置分层、控制面板 |
| 独立渲染器 | 把游戏当资产加载器：多实例、快速加载、少占内存 |
| bot 与测试工具 | 游戏内脚本化渲染、Python API、调度、观感基准集 |
| HDR 与超分 | HDR10 输出；DLSS / FSR 接入 |
| 性能与显存 | 显存账本、贴图压缩、卡死转储 |

每个领域的说明、现状、代码地图、约束和开工提示词在 **[`docs/open/`](docs/open/README.md)**。

## 会自动接管哪些着色器

装好即用，不需要逐张卡设置。人物出现、换装、进地图时自动识别材质并换成光追版本，颜色、贴图、花纹和法线一起搬过去。

| 着色器 | 常见在哪里 | 怎么认出来 |
|---|---|---|
| **恋活原版**：`Shader Forge/main_*`、`Koikano/*`，以及 Studio 道具用的 `main_item_studio` 等 | 官方人物、大多数人物卡、Studio 道具；恋活 1 的老卡也算 | 名单 |
| **Vanilla Plus（V+）**：`xukmi/*`，包括带 Reflect（反射）和 Tess（曲面细分）的版本 | 很多自制卡的皮肤、头发、衣服、眼睛 | 名单；名单外的变体按属性认 |
| **KKUTS / KKUSS**：`KKUTS`、`KKUTSalpha`、`KKUTShair`、`KKUSS` | 偏动画风的自制卡 | 名单；皮肤有专门的判断 |
| **Az 系写实着色器**：`Az/Standard*`（衣服、头发、道具、眼睛） | 偏写实的自制卡 | 名单，并翻译金属度、光滑度 |
| **IBL 系**：`IBL_Shader`、`IBL_Shader_cutoff`、`IBL_Shader_alpha` | 一些衣服和饰品 mod | 名单，同上 |
| **丝袜着色器**：`Custom/MatCapStockingsFresnel_DoubleNormal_Safe` | 个别卡自带的丝袜 | 名单，当成薄纱处理 |
| **Unity 自带的 `Standard`**，以及属性和它一样的着色器 | 道具、衣服、Studio 物件 | 属性 |
| **没听说过的着色器** | 各种 mod | 属性对得上六成以上就接管，见下文 |
| **房间、地图、Studio 场景** | 墙、地板、家具、玻璃、植物、水面、发光的招牌和光晕 | 不看名单，看它的属性和实际画出来的样子 |

对不上的特效（滚动贴图、噪声、漫画眼等）留着原样，只调整亮度。保存人物卡和场景时会先换回原来的着色器，**不会改动你的卡**。角色编辑器里不接管。

**怎么做到的。** 着色器像画师，决定光照过来时哪里亮、哪里暗。每个着色器都有一张表格，格子有固定的名字：主贴图、颜色、凹凸、金属度……
很多 mod 着色器是照着恋活原版或 Unity Standard 改的，格子几乎一样，就像充电口形状相同。我们把“有哪些格子”定成一份**协议**：
没见过的着色器，只要六成以上的格子对得上，就按最像的那份协议接管，把内容一格一格搬过来。认得一种表格，就认得用这种表格的一大批着色器。

**为什么要换掉，而不保留原来的风格。**

1. 原来的着色器写出来时没有光追，看不见光追算出的影子、反弹光和反射。
2. 很多着色器的明暗是“画死”的，灯动了它不动，和光追的明暗会打架。
3. 亮度的尺子不同，混在一起，夜里眉毛、饰品会像灯泡一样发白。
4. 一张卡常混用好几种着色器，各画各的，脸和脖子的明暗会对不上。统一以后才像被同一盏灯照着。

代价是：原着色器特有的明暗分界、画死的高光和特殊效果会改变。想要动画感，用默认的二次元风格。
详细说明见 [`docs/玩家指南/接管哪些着色器.md`](docs/玩家指南/接管哪些着色器.md)，技术细节见 [`docs/materials/着色器协议.md`](docs/materials/着色器协议.md)。

## 依赖和前置 mod

### 运行时需要

| 名称 | 必须吗 | 开发和测试用的版本 | 用来做什么 |
|---|---|---|---|
| 恋活 Sunshine（Koikatsu Sunshine）本体 | **必须** | | 支持主游戏 `KoikatsuSunshine.exe` 和 Studio `CharaStudio.exe` |
| [BepInEx 5](https://github.com/BepInEx/BepInEx)（x64） | **必须** | 5.4.23.2 | 插件加载器；HarmonyX 随它一起提供。不支持 BepInEx 6 |
| [KKSAPI](https://github.com/IllusionMods/IllusionModdingAPI)（`marco.kkapi`） | 推荐 | 1.41 | 角色编辑器侧栏和 Studio 工具栏的入口、面板里的"角色卡"栏、把设置存进人物卡。没有它，其余功能照常运行，用 F7 打开面板 |
| [BepisPlugins](https://github.com/IllusionMods/BepisPlugins)（ExtensibleSaveFormat） | 装 KKSAPI 时必须 | 20.0 | KKSAPI 的前置；人物卡里的扩展数据靠它读写 |

没有别的强制前置 mod。

**装了 [HF Patch](https://github.com/ManlyMarco/KKS-HF_Patch) 的玩家**：前置已经齐了。恋活 Sunshine 的 HF Patch v2.2（2026-09）自带的是 BepInEx 5.4.23.5，
不是 BepInEx 6，不受上面“不支持 BepInEx 6”的影响；KKSAPI（1.48）和 BepisPlugins（21.1.4）也包含在内。用这三个版本在主游戏里实测过：能启动，光追、三种画面风格、FSR 和设置面板都正常；角色编辑器和 Studio 里的入口还没有用这组版本试过。

### 装了会配合，没装不影响

| 名称 | 配合的内容 |
|---|---|
| [MaterialEditor](https://github.com/IllusionMods/KK_Plugins)（KK_Plugins，测试版本 3.9.1） | 识别它替换的材质和贴图；把统一着色器的属性登记进去，可以逐材质调整 |
| VideoExport（测试版本 1.3.0） | 逐帧录像时，每一帧先累积到没有噪点再交给它 |
| [ConfigurationManager](https://github.com/BepInEx/BepInEx.ConfigurationManager)（测试版本 18.3） | 在它的界面里也能改本 mod 的设置，包括打开面板的热键 |

### 系统和图形 API

| 项目 | 要求 |
|---|---|
| 系统 | 64 位 Windows；只在 Windows 11 上测试过 |
| 图形 API | Direct3D 11（游戏本身）和 Direct3D 12（功能级别 12_0） |
| 光线追踪 | **DXR 1.1**（`D3D12_RAYTRACING_TIER_1_1`）。不支持时光追自动关闭，游戏按原来的画面运行 |
| 显卡 | 支持 DXR 1.1 的：NVIDIA RTX 20 系及以后、AMD RX 6000 系及以后、Intel Arc。GTX 10 / 16 系只有 DXR 1.0，不行。只在 RTX 4090 上测试过 |
| 显存 | 按屏幕分辨率和是否开超分：1080p 6 GB 起，2K 6–8 GB，4K 保守要 10–12 GB，4K 人多要 16–20 GB 以上；开超分主要省帧时间，显存只在 1080p 下省约 1 GB。依据是 4090 上的实测峰值，见 [`我的电脑能用吗`](docs/玩家指南/我的电脑能用吗.md) |
| 超分（可选） | FSR：AMD FidelityFX SDK 2.3.0 的运行库；DLSS：NVIDIA Streamline 2.14.16 加 `nvngx_dlss.dll` 310.9.16，需要 RTX 显卡。见 [`docs/上手/超分运行库.md`](docs/上手/超分运行库.md) |

从源码编译另外需要的工具见下面的“构建”。编译时测试副本里必须有 KKSAPI 和 BepisPlugins，因为 C# 插件要引用它们的程序集。

## 已知不足、待办和性能优化

全文见 [已知不足、待办和性能优化](docs/玩家指南/已知不足与计划.md)。要点：

- **已知不足**：只在 RTX 4090 / Windows 11 上测过；测光和自动曝光还有不少问题（忽亮忽暗、近景过曝、画风间亮度不一）；暗的室内仍有噪点（已减少）；头发和衣服偏灰、部分棕发偏金黄；
  超分下画面顶部约 6 行彩色杂点、远处树叶闪烁；Studio 里暂用 FSR 代替 DLSS；液体还在早期阶段。
- **待办**：RTMPM 在设置面板里一键安装；**肉体物理碰撞**（身体之间、身体和液体之间的碰撞与形变）；液体进光追场景；
  光追次表面散射；头发衣服发灰；显存档位（12 GB / 8 GB 卡）；4K 60 / 120 帧。
- **对原版的性能优化**：这是光追 mod，但它也改掉了原版的一批性能问题——动态骨骼多线程（12 人 50.4 → 3.3 ms）、
  混合形状放到显卡上、人物卡贴图压缩成 BC7 并后台解码（775 → 194 MB）、回收换装丢下的贴图（13.5 → 9.6 GB）、
  人物不再重复进原版阴影贴图（57.5 → 44.4 ms）、关掉空跑的相机和画面效果、不画东西的相机不开 MSAA（4K 省约 800 MB）、
  远处人物不画描边、换地图不重启光追，以及 DLSS / FSR 超分。

## 目录

```
native\          原生桥（C++17）、DXR 着色器（HLSL）、液体宿主（native\rust，Rust）
managed\         BepInEx 插件（C#）
unity\KKSUnified 统一着色器的 Unity 工程（打成着色器包）
standalone\      独立渲染器（宿主、加载器、补丁器、贴图缓存）
sdk\             给第三方插件的 SDK 与示例、规则的 JSON Schema
rules\           默认规则包；rules-extra\ 为示例扩展包
tools\           bot（tools\rtbot）、独立渲染器的启动与调度（tools\standalone）、液体离线工具、发布脚本等
webui\           控制面板的网页界面
docs\            设计文档；docs\open 为接手指南
test\            不开游戏的桥接测试程序
```

## 构建

先告诉脚本你的游戏在哪：把 `local.paths.example.json` 复制成 `local.paths.json` 并改成自己的路径
（测试副本、共享状态目录、自己玩的那份游戏）。仓库里不写死盘符和用户目录，见 [`docs/open/本机路径配置.md`](docs/open/本机路径配置.md)。

需要：Visual Studio 2022（C++ 桌面开发 + Roslyn）、Windows SDK（带 `dxc.exe` 和 `dxil.dll`）、Rust 1.97+、
一份恋活 Sunshine，里面装好 BepInEx 5、KKSAPI 和 BepisPlugins（编译 C# 插件要引用它们和游戏的程序集）；
DirectX-Headers 1.619.1（解压到 `third_party\DirectX-Headers\`，见 [`THIRD_PARTY.md`](THIRD_PARTY.md)）；重新打着色器包另需 Unity 2019.4。

```
.\build.ps1                       # DXR 着色器 + 原生 DLL + C# 插件 + 测试程序，产物在 bin\KKS_RTBridge
.\build_shaders.ps1                # 第一次编译、以及改了 unity\ 下的着色器之后：打着色器包 kks_unified.unity3d
.\tools\rtbot\build_bot.ps1        # 测试用的 bot 插件
```

Rust 依赖用 `--offline --locked` 构建：新机器先在 `native\rust` 里跑一次 `cargo fetch`。

不开游戏先验证桥接链路：

```
bin\test\BridgeTest.exe bin\KKS_RTBridge\KKS_RTBridgeNative.dll
```

最后一行 `PASS` 表示这张显卡上 D3D11↔D3D12 共享和 DXR 可用。

## 安装（测试用）

先装好[前置](#依赖和前置-mod)，再把 `bin\KKS_RTBridge` 放进游戏的 `BepInEx\plugins`。建议只装进一份单独的测试用游戏副本。
超分是可选的：DLSS / FSR 的运行库不随仓库分发，见 [`THIRD_PARTY.md`](THIRD_PARTY.md)。

任务文件和脚本里引用的人物卡、场景是原开发机上的资产（仓库不含），换成自己有的即可。

## 文档

文档是一个 Material for MkDocs 站点，源文件在 `docs\`：`pip install -r tools\docs\requirements.txt` 后 `mkdocs serve`，
浏览器打开 `http://127.0.0.1:8000`。也可以直接读 Markdown：

- [`docs/上手/index.md`](docs/上手/index.md)：装工具、配置路径、编译、验证

- [`docs/open/README.md`](docs/open/README.md)：接手指南（从这里开始）
- [`docs/open/协作方式.md`](docs/open/协作方式.md)：多条线并行开发的方式、合并与验收规矩
- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)：结构、每帧数据流、单位与曝光约定、调试视图
- [`docs/REFERENCES.md`](docs/REFERENCES.md)：实现所依据的论文
- [`COMPAT.md`](COMPAT.md)：人物卡兼容的经验
- [`docs/工作记录/`](docs/工作记录/README.md)：项目历程（按时间的阶段史、各条线的经过）

## 许可证

[MIT](LICENSE)。第三方内容及其许可证见 [`THIRD_PARTY.md`](THIRD_PARTY.md)。
本项目不含 NVIDIA NRD / RTX SDK 的源码，相关算法按公开论文自行实现。

本项目与 ILLUSION / ILLGAMES 无关，仓库里不含任何游戏资产。恋活 Sunshine 是成人向游戏，部分文档涉及成人内容的渲染。
