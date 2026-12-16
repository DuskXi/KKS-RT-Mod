# HDR 与超分

本文覆盖两件相邻的事：HDR10 输出，和超分（DLSS / FSR / 双线性拉伸）。两者都落在主相机图像效果链的末尾，互相牵连，所以放在一起。
核对基准：分支 `full-test`（de0d3b4，2026-12-15）。数字都来自 `docs/hdr/`、`docs/release/超分接入设计.md`、`docs/bot/超分默认.md` 和 git 历史，测试机是 RTX 4090、4K。

## 1. 这个领域做什么

- **超分**：主相机按较小的内部分辨率渲染，再放大到屏幕，代替游戏的 8× MSAA。4K 单人场景一帧从约 32.5 ms 降到约 19 ms，同时省掉约 1.27 GB 的 MSAA 相机缓冲；光追的逐像素缓冲也跟着内部分辨率缩小。
- **HDR10 输出**：在支持 HDR 的显示器上把画面按 HDR10 送出去，高光不再被 SDR 的白截断。默认关；关着时 SDR 画面必须与合并 HDR 之前完全一样。
- 手段：超分跑在桥自己的 D3D12 设备上（输入从 Unity 的 D3D11 经共享纹理送过去）；HDR 是桥在游戏窗口上叠的一个不收输入的子窗口，带自己的 HDR10 交换链，不改游戏数据文件，也不钩 Unity 的交换链。

## 2. 现状

### 已合进 full-test

| 项 | 状态 |
|---|---|
| FSR 3.1（`[Performance] Super resolution = Fsr`） | 可用。四档：Quality 1.5×、Balanced 1.7×、Performance 2×、UltraPerformance 3× |
| DLSS 超分，经 Streamline（`= Dlss`） | 主游戏可用。Studio 进程里默认不加载 Streamline，改用 FSR（一次未解释的挂死之后暂停，环境变量 `KKSRT_STREAMLINE=1` 可强制打开） |
| 双线性拉伸（`= Bilinear`） | 只作对照 |
| 选了 DLSS 但跑不了 | 自动换成同档 FSR，面板和日志写原因；FSR 也不行就回到原生分辨率和游戏自己的 MSAA |
| 运动矢量 | 默认取自光追（`Super resolution motion from the rays`）；关掉则用 Unity 的运动矢量加我们自己的 MotionVectors pass |
| 贴图 mip 偏移 | 在统一着色器里做（`_KKSU_MipBias`） |
| 光追与抖动对齐 | 光追用带抖动的投影还原深度（`SuperResolution.RayProjection`） |
| HDR 输出层、显示器检测、纸白 / 峰值、峰值校准图、界面不增亮 | 可用，默认关（`[HDR] HDR output`） |
| HDR 映射（"对比 3"） | 已定稿：0.25 以上对数斜率 1.35、中间调对比 1.7、深度 3 档、眩光保留 0.33、色域朝 P3 推 0.5、暗部按区域 |
| HDR + FSR | 可用：HDR 画面按内部分辨率算，用第二份带 HDR 标志的 FSR 上下文放大 |
| HDR + DLSS | 代码已合（HDR 画面走自己的一个 DLSS 视口）。游戏内验证数字只写在 `hdr10` 分支的文档里，见第 8 节 |
| 机器人会话的超分模式 | 默认原生；`--dlss` 等显式选，结束时放回（`docs/bot/超分默认.md`） |

用户游戏里超分默认是 Off。

### 在分支上、没有合并

| 分支 | 内容 | 状态 |
|---|---|---|
| `hdr10`（360a2c6） | "只放大一次"：HDR 开着时先在场景线性光上放大一次，再分别映射成 SDR 和 HDR（`docs/hdr/单次上采样方案.md`） | 2026-12-13 暂停。FSR、DLSS 的游戏内验证通过；"HDR 关时 SDR 与去掉 HDR 的构建一致"的对拍和 4K 开销没做完 |
| `dlss-bot`（58c5c7a） | 放大器一侧的 `RTB_UpscaleLinear`、FSR 调参调试项 `Debug FSR tuning`、测量脚本 `upscale_edges.py` / `surfaces_ab.py` / `linear_path_check.py` | 2026-12-13 暂停。曝光 ≠ 1 和真正的 HDR 线性输入没验；Studio 显存压力复现一次都没跑成 |

### 没做

- HDR 截图存 `.jxr`、多显示器分别记峰值。
- 反应遮罩（透明物、植被、水面没有可信的运动矢量）。
- SDR 一路的 8 位抖色仍在放大之前（`单次上采样方案.md` 第 1 节）。
- DLSS 插帧、光线重建（定为下一个大版本）。
- 可变刷新率在游戏里是否照常工作：**未核实**（独立小程序里走的是同一条硬件叠加通路，游戏内没有确认记录）。
- Studio 下的 HDR：`docs/hdr/使用说明.md` 写"没验证"，`hdr10` 分支的方案文档写"正常"；以哪个为准**未核实**。

## 3. 代码地图

| 文件 | 负责什么 |
|---|---|
| `managed/SuperResolution.cs` | 设置项；`Update`（选后端、替补、挂组件）；`PreCull`（缩 `camera.rect`、关 MSAA、选本帧抖动）；`OnPreRender`（把抖动乘进投影）；`RayProjection`（给光追的带抖动投影）；`KeepCamera`（DLSS 的矩阵常数）；类 `UpscalePass`（`OnPostRender` 还原 rect，`OnRenderImage` 交帧并画输出，`Persistent` 常驻输入纹理） |
| `native/Upscale.h` | 原生超分。`Upscale`（渲染线程入口：D3D11 拷入、栅栏）、`UpscaleRecord`（录 FSR / DLSS 的派发）、`UpscaleEnsure` / `UpscaleEnsureHdr`（上下文和共享纹理）、`UpscaleLoadFsr`、`DlssPreInit` / `DlssDeviceReady` / `DlssEvaluate`、`StreamlineAllowed`、`UpscaleRelease`。被 `RTBridge.cpp` 包含 |
| `native/RTBridge.cpp` | 导出 `RTB_UpscaleConfigure / Want / Options / Camera / Frame / HdrPicture / Status / Unavailable / Reason`；渲染事件 200–203 |
| `native/third_party/ffx/`、`native/third_party/streamline/` | 两个 SDK 的头文件和许可证文本（只有头文件，没有二进制） |
| `managed/Hdr/HdrOutput.cs` | `[HDR]` 设置；`Update`（状态机）、`Missing`（不可用的原因）、`Pictures`（HDR 画面和后期比值用的小图）、`Draw` / `AfterCurve`（挂进曝光命令缓冲）、`BeforeUpscale` |
| `managed/Hdr/HdrCalibration.cs` | 峰值校准图 |
| `native/HdrLayer.h` | 输出层：子窗口、HDR10 交换链、帧末合成与呈现；导出 `RTB_HdrOpen / Tick / Params / Look / Sources / Display / Why / Dump / Figures`；渲染事件 210（界面之前）、211（呈现） |
| `native/HdrLayer.hlsl` | 合成着色器：`PSMain`（界面识别、后期比值、中间调对比、Rec.2020、PQ、抖动）、`TurnedPS`、`RegionPS`（暗部按区域） |
| `unity/KKSUnified/Assets/KKSUnified/Shaders/Room/CameraTonemap.shader` | 胶片曲线；关键字 `KKSU_HDR_MAP` 的变体画 HDR 画面 |
| `managed/RtBridgePlugin.cs` | `FillExposureBuffer`：曝光命令缓冲，在这里调用 `HdrOutput.Draw` / `AfterCurve` |
| `tools/rtbot/BotUpscale.cs` | 机器人会话的超分模式：启动参数、设置与放回、写进每张图的记录 |
| `tools/hdr/` | `mapping.py`（离线映射，与着色器同一套步骤）、`stage0.py`、`check_layer.py`（读回输出层后缓冲对码值）、`check_frame.py`（游戏 HDR 帧对离线映射）、`hdr_files.py` + `jxr.cpp`（成对的 SDR PNG / HDR JXR）、`trials/`（输出层前提的独立小程序） |
| `tools/rtbot/scripts/` | `upscale_check.py`、`upscale_quality.py`、`upscale_reasons.py`、`setting_ab.py`；H 场景的在 `tools/rtbot/scripts_h/sr_motion_h.py` |
| `COMPAT.md` 第十节 | 屏幕空间 pass 与超分共存的规则（正式位置） |

## 4. 关键设计与理由

### 超分

- **放在图像效果链的最后一环，不是胶片曲线之前。** 原设计想在 `AfterForwardAlpha` 用线性 HDR 做输入。实测否定了前提：缩小 `camera.rect` 后，Unity 把深度、前向渲染和整条效果链都按内部尺寸分配，放大的结果在链中间放不回去。所以现在的输入是过了曲线的 0–1 画面（FSR 不带 HDR 标志，DLSS `colorBuffersHDR = false`）。代价是输入质量不如线性 HDR；"只放大一次"（`hdr10`）就是为了改这一点，但只在 HDR 开着时走。
- **缩 viewport rect，不用 targetTexture 或 Dynamic Resolution。** targetTexture 会让其他插件的效果一起变小，还要另加呈现相机；Dynamic Resolution 在 2019.4 的 D3D11 上不可用。
- **不复用 Graphics Port 的 FSR3。** 它是 D3D11 compute 移植，没有 DLSS，位置在调色之后却按 HDR 处理，不动 MSAA；整体 GPL-3。
- **抖动在 PreCull 选、在 OnPreRender 加。** 游戏的后处理栈在自己的 OnPreCull 里无条件重置投影，抖动必须在它之后加；而光追在 PreCull 里就要提交相机，所以本帧抖动先选好，经 `RayProjection` 交给光追。矩阵规则：还原深度用带本帧抖动的矩阵，交给放大器的一律用不带抖动的。
- **输入先拷进常驻纹理，原生指针只取一次。** 每帧 `GetNativeTexturePtr` 会让主线程等渲染线程，17 人场景每帧白等 5–9 ms，一度被误判成设备间交接的开销。
- **运动矢量取自光追。** Unity 的运动矢量要把每个角色再画一遍（17 人约 5 ms GPU）；光追本来就算了每个表面上一帧的位置。
- **"晚一帧"开关默认关。** 修掉上一条之后实测不省时间，反而让 3D 画面晚一帧。
- **跑不了就回原生，不拉伸。** 早先后端失效时会把内部分辨率画面拉伸十几分钟。现在后端不可用、或光追设备停了超过 2 秒，游戏按原生分辨率渲染，并说明原因。
- **Streamline 手动挂钩，在 D3D12 设备创建之前 `slInit`。** 只在选了 DLSS 时加载（每次桥启动约省 1.1 秒）；运行中才选 DLSS 会重启一次桥。
- **超分永远是最后一步**（`COMPAT.md` 第十节）：屏幕空间的 pass 尺寸从相机拿、不从 `Screen.*` 拿；矩阵在 pass 发生时拿；不在超分之后再画。放弃的做法是给第三方 pass 假装没有超分的矩阵和分辨率：它们会按假尺寸分配缓冲，再去读只填了内部尺寸的深度。

### HDR

- **自己的输出层（方案 A），不钩 Unity 的交换链（方案 B）。** A 关着时没有窗口也没有钩子，SDR 路径一字不差；出错藏掉窗口就回到 SDR。B 没有额外延迟，但要和其他钩呈现的工具抢位置，出错可能黑屏。A 的代价量过：独立小程序全屏 4K 下呈现到上屏多 3.2–3.6 ms，不到一帧。
- **不用引擎自带的 HDR 输出。** 它要改游戏的 `globalgamemanagers`；`boot.config` 的 `hdr-display-enabled` 实测是死键。
- **用 Unity 的 D3D11 设备呈现，不用桥的 D3D12。** 画面本来就在 D3D11 上。
- **交换链不改尺寸，尺寸变了就换一个新的层。** 渲染线程上 `ResizeBuffers` 可能给窗口线程发消息，而窗口线程正在等渲染线程。
- **不能用 `DXGI_PRESENT_DO_NOT_WAIT`。** 帧率顶到刷新率时 400 帧跳了 397 帧。
- **HDR 从场景线性光自己映射，不是 SDR 乘增益。** 第一轮"中间调同 SDR、只延长高光"被否决（与 SDR 的差别不够明显）。按电视的 OOTF 把场景 1.0 当漫反射白也试过，更灰更平。还试过把曲线趾部的光还回暗部、移动曝光、分区补光，都被否决：任何缩小明暗差的办法都不用。
- **SDR 画面照旧走完整条后期链，HDR 另走一路。** 后期（暗角、调色）用"最终 SDR ÷ 刚过曲线的 SDR"的低分辨率平滑比值带到 HDR 上。开超分时分子分母必须取放大前的同一帧，否则把抖动乘回画面（12-13 修过）。
- **界面不增亮。** 界面画上去之前留一份画面，帧末逐像素比，被界面盖过的按纸白显示；半透明界面下的高光因此退回 SDR 亮度，是已知取舍。
- **曝光沿用 SDR 的测光**，切换 HDR 时画面不跳，测光代码不分叉。
- **峰值不能只靠自动读取。** 测试显示器报告 455 尼特，按校准图到约 1200 以上才分不出层次；所以有手填值和校准图。`Paper white nits` 留 0 时跟随 Windows 的 SDR 亮度。
- **暗场景太黑不在映射里找补。** 自发光面共用一个亮度、纸灯罩偏暗的问题归场景照明（`docs/hdr/发现_自发光面亮度.md`），不做"只给 HDR 看的亮度"。

## 5. 约束

| 规则 | 原因 |
|---|---|
| HDR 关着时，SDR 画面必须与合并 HDR 之前逐像素一致，不管开不开超分；关着时不建窗口、不加命令缓冲、不发事件 | 前提：SDR 优先，HDR 是可选输出。任何"HDR 关着也走新路"的方案都不接受 |
| 每个 HDR 合并请求附证据：着色器字节码比对，加 HDR 关时的对拍（原生、FSR、DLSS 各一份） | 渲染有噪声，画面对拍只能做到"跨构建之差不大于同构建两局之差"；字节码相同才是逐像素一致的硬证据 |
| 动到原生分辨率的 SDR 路径之前先问主线 | 同上 |
| DLSS / FSR / Streamline 的 DLL 不进仓库。FSR 的两个 DLL 和 Streamline 的三个 DLL 可以放进发行包；`nvngx_dlss.dll` 不分发，由使用者在设置面板里从 NVIDIA 下载或自行放入（`docs/上手/超分运行库.md`） | 仓库是 MIT。FidelityFX SDK 2.3.0 的许可证把签名 DLL 列在 MIT 条款下，Streamline 是 MIT，两者只需附许可证文本；`nvngx_dlss.dll` 是 NVIDIA RTX SDKs 许可（只能并入应用以目标码分发、不得使其受开源许可证约束、有署名和商标要求）。仓库里只有头文件和许可证文本 |
| 不含 NVIDIA SDK 源码；只用厂商签名的原版 DLL | 许可；另外只有 AMD 签名的 DLL 才能被驱动升级到 FSR 4.x |
| 超分是相机图像效果链的最后一步；屏幕空间 pass 按 `COMPAT.md` 第十节写 | 否则第三方和我们自己的屏幕空间效果在缩小的视口下错位 |
| 相机带 `targetTexture` 时超分让路；录像期间按原生分辨率 | 超采样截图和录像不能被缩小或带抖动 |
| 机器人会话默认原生；观感结论不在超分下得出，除非显式写明 | 11-13 的对照里 DLSS / FSR 清晰度约为原生的 72%；之后是否改善**未核实** |
| 设置键名里不能有撇号、引号、方括号（圆括号可以，现有键名里就有） | BepInEx 的 `Bind` 会抛异常，插件构造静默中断 |
| 不可用时面板写原因和办法 | 要求：不能只说"用不了" |

## 6. 构建与验证

构建（有游戏在跑时不编译）：

```
tools\rtbot\with_lock.ps1 -Script .\build.ps1 -Load light
tools\rtbot\with_lock.ps1 -Script .\build_shaders.ps1 -Load light     # 动了 CameraTonemap.shader 等才需要
tools\rtbot\with_lock.ps1 -Script .\tools\rtbot\build_bot.ps1 -Load light
```

`build.ps1` 用 fxc 把 `HdrLayer.hlsl` 编成 `native/gen/` 下的头文件。超分的六个 DLL（`amd_fidelityfx_loader_dx12.dll`、`amd_fidelityfx_upscaler_dx12.dll`、`sl.interposer.dll`、`sl.common.dll`、`sl.dlss.dll`、`nvngx_dlss.dll`）要自己下载：`build.ps1` 在检出目录旁的 `sdk_downloads\` 下找（子路径见脚本里的 `$vendorDlls`），找到就拷进 `bin\KKS_RTBridge\`；开发构建没有也能构建，对应后端报"不可用"。发行构建（`-Release`）带 FSR 的两个和 Streamline 的三个，不带 `nvngx_dlss.dll`，五个里缺任何一个就停止并报错。设计文档记的版本是 FidelityFX SDK v2.3.0、Streamline v2.14.16。

验证：

| 要证明什么 | 怎么做 | 通过标准 |
|---|---|---|
| 输出层码值正确 | `[HDR] Debug HDR picture = 1`，用 `RTB_HdrDump` 读回后缓冲，`python tools/hdr/check_layer.py pattern <dump>` | 记录值：32 格最大差 0.54 个 10 位码值 |
| 游戏 HDR 帧与离线映射一致 | `python tools/hdr/check_frame.py` | 记录值：平均差 1.5–2.6 个码值（界面除外） |
| HDR 关时 SDR 不变 | 对照构建 = 同一主干去掉 HDR 的全部改动；两种构建各两局，曝光锁定，街景和房间 × 原生 / FSR / DLSS，8×8 平均后比 | 跨构建之差不大于同构建两局之差；`CameraTonemap` 不带 HDR 变体的第 0 遍字节码与基准逐字节相同 |
| 超分真的在跑 | 日志每 10 秒一行 `Super resolution: the last 10 s N frames upscaled, stretched …`；每张图的 json 里 `superResolution.running` | stretched 为 0 |
| 超分下三种拍法正确 | `tools/rtbot/scripts/upscale_check.py` | 见 `docs/bot/超分默认.md` |
| 画质 | `upscale_quality.py`；`dlss-bot` 上的 `upscale_edges.py`（边缘台阶和逐帧闪烁） | 与原生同机位比 |
| 开销 | `setting_ab.py --section Performance --key "Super resolution" --values Off,Fsr,Dlss`，独占显卡 | 记录值：HDR 开着多 0.7–1.3 ms、230–570 MB（4K） |

HDR 的观感由人在 HDR 显示器上判断：模型拿到的图是普通 RGB，没有绝对亮度。成对文件用 `tools/hdr/hdr_files.py` 出。

## 7. 已知问题与下一步

- **时间性超分下画面最上面约 6 行是彩色垃圾像素**（2026-12-15 复现，未修）。DLSS 和 FSR 都有；原生和纯双线性拉伸没有，所以问题在放大器的输入，不在输出或呈现。嫌疑是运动矢量或深度的边缘行，或历史重投影越界；具体是哪一个**未核实**。相关代码：`native/Upscale.h` 的 `UpscaleRecord`，和 `Upscale` 里颜色、运动矢量、深度的拷贝框（`D3D11_BOX`，按 `renderWidth × renderHeight` 从左上角取）；`managed/SuperResolution.cs` 的 `PreCull`（`camera.rect` 的取整）。
- **实机测试观察到超分下树叶背景剧烈闪烁，原生抗锯齿没有。** 静止机位未复现，原因**未核实**。可查的方向：植被的风没有运动矢量，也没有反应遮罩。
- Studio 里 DLSS 暂停：一次换场景挂死（显存超预算时）没查完，显存压力复现一次没跑成。
- DLSS / FSR 清晰度低于原生的问题：mip 偏移已改到着色器里，之后的整体对照**未核实**。
- 换时段后头几帧 HDR 整屏偏亮（自动曝光重来），记为后续项（`hdr10` 分支文档）。
- 下一步：两条线都要先把主分支合进来重编；`hdr10` 补完"HDR 关时对拍"和 4K 开销后提"只放大一次"的合并请求；`dlss-bot` 验曝光 ≠ 1 和真正的 HDR 线性输入，并跑 Studio 的显存压力复现。旧的第二份上下文 / 视口删不删由主线定。恢复步骤写在 `hdr10` 的 `docs/hdr/单次上采样方案.md` 和 `dlss-bot` 的 `docs/bot/DLSS线_暂停_20261213.md` 里。

## 8. 工作过程

分支：`hdr10`（HDR 线）、`dlss-bot`（DLSS 线）。两条都基于 full-test 的 de6ad32，各有未合并的提交。

| 阶段 | 内容 | 代表提交 |
|---|---|---|
| 11-11 超分设计与第 0 步 | 设计文档；实测缩 rect 后各缓冲的尺寸，推翻"放在曲线之前" | ca09465、f89640e |
| 11-11 FSR、DLSS 接通 | FSR 3.1；角色 MotionVectors pass；DLSS 经 Streamline | 22c8125、a4e9d82、2b34fcc |
| 11-11 多人变慢的根因 | 常驻输入纹理、光追运动矢量、"晚一帧"选项 | 1f0093b |
| 11-12 – 11-14 稳定性 | 旧设备的围栏值、桥重启后的 DLSS、抖动与光追对齐、mip 偏移进着色器、跑不了就回原生、DLSS 不行换 FSR | 29891db、444467d、161d2af、5436374、d275552 |
| 11-13 机器人与规则 | 机器人默认原生；屏幕空间规则移到 COMPAT.md | 232ed30、cd840df |
| 12-12 DLSS 重新放开 | 挂死自动转储；面板写不可用的原因；DLSS 跨桥重启保留 | d237bf0、77a3fde、7b564c0 |
| 12-12 HDR 阶段 0 | 计划、显示器实测、离线成对文件，评审后决定继续 | b0244ba、32a2f83 |
| 12-12 HDR 输出层与映射 | 输出层；第二到第五轮映射，定为"对比 3"；界面边缘 | fb32f89、629fded、7c2cc70、600f623 |
| 12-12 HDR + FSR、校准、SDR 对拍 | 第二份 FSR 上下文；校准图；对拍通过；开销 | c867527、4502d12、dea34be、190266e |
| 12-13 修复 | HDR 下 FSR 抖动、所选胶片曲线、肤色、暗部按区域；HDR + DLSS 视口；Studio 只暂停 DLSS | d0459e0、a237504、d6848c9 |
| 12-13 只放大一次（未合并） | 曲线拆成放大前 / 后两段；放大器一侧 `RTB_UpscaleLinear`；暂停 | 7135193、c880a48、4b3bae8、360a2c6、58c5c7a |

设计文档：`docs/hdr/方案.md`（调查、输出层、映射各轮、实测）、`docs/hdr/使用说明.md`、`docs/hdr/单次上采样方案.md`、`docs/hdr/发现_自发光面亮度.md`、`docs/release/超分接入设计.md`、`docs/bot/超分默认.md`、`COMPAT.md` 第十节。

读这些文档时注意两处过时：`docs/hdr/方案.md` 第 7 节写纸白默认 203、开关名 `Show calibration picture`，代码里是默认 0（跟随 Windows）和 `Peak calibration`；`docs/hdr/使用说明.md` 写"DLSS 选了会自动换成 FSR"，那是 DLSS 在构建里停用期间写的，现在主游戏的 DLSS 是放开的。以代码为准。
