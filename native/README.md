# native：原生桥

本页是 `native/` 目录的导览，写给第一次读这部分代码的图形程序员。它只描述现有代码的结构，不改变任何文件；函数名、结构名都可以直接在文件里搜索到，不写行号。背景在 `docs/ARCHITECTURE.md` 和 `docs/open/` 下的各领域文档。

## 这个目录是什么

游戏（Unity 2019.4）用 D3D11 渲染，D3D11 没有光线追踪接口。这个目录编出一个 DLL，在同一块显卡上另建一个 D3D12 设备做 DXR（DirectX 的光线追踪接口），和游戏的 D3D11 设备并排运行。

| 项 | 内容 |
|---|---|
| 产出 | `KKS_RTBridgeNative.dll`（C++17，静态 CRT），输出到 `bin/KKS_RTBridge/` |
| 组成 | 一个 C++ 翻译单元 `RTBridge.cpp`（其余 `.h` 都被它包含）、离线编好的着色器字节码（`native/gen/*.h`，构建生成，不进版本库）、Rust 静态库 `kks_liquid.lib`（液体模拟宿主） |
| 调用方 | `managed/` 里的 C# 插件（BepInEx）通过 P/Invoke（.NET 调用原生 DLL 导出函数的机制）调用；`test/BridgeTest.cpp` 扮演 Unity 做无游戏测试 |
| 与 Unity 交换数据的方式 | 共享贴图（D3D11 创建、带 NT 共享句柄、D3D12 打开的同一张纹理）加一个共享围栏（fence，两个设备互相等待对方 GPU 工作完成的同步对象） |

### 导出函数的命名规律

所有导出都以 `RTB_` 开头；`build.ps1` 在链接后用 `dumpbin` 检查，出现别的导出名就让构建失败（Rust 代码不允许漏出符号）。按源码里的定义行计数共 207 个：`RTBridge.cpp` 174 个、`Liquid.h` 23 个、`HdrLayer.h` 10 个。

| 形式 | 含义 | 例子 |
|---|---|---|
| `RTB_Set<名词>` | 主线程设置场景或开关；多数只写进互斥量保护的全局量，渲染线程下一帧读取 | `RTB_SetMesh`、`RTB_SetRoomLights`、`RTB_SetReSTIR` |
| `RTB_Get<名词>` | 主线程读取状态、统计或共享贴图的 D3D11 视图 | `RTB_GetState`、`RTB_GetStepMs`、`RTB_GetGIView` |
| `RTB_Remove* / RTB_Clear*` | 删除网格、材质、调色板 | `RTB_RemoveMesh`、`RTB_ClearMaterials` |
| `RTB_CommitFrame` | 提交一帧的场景快照（见"一帧里的调用顺序"） | |
| `RTB_GetRenderEventFunc`、`RTB_GetRenderEventAndDataFunc` | 返回渲染线程回调，C# 把它交给 `GL.IssuePluginEvent` 或命令缓冲 | |
| `RTB_<子系统><动作>` | 子系统自己的一组 | `RTB_Upscale*`（超分）、`RTB_TexCompress*`（BC7 压缩）、`RTB_Image*`（图片解码）、`RTB_ReadBuffer*`（读 Unity 的 GPU 缓冲）、`RTB_Liquid*`（液体）、`RTB_Hdr*`（HDR 输出层） |

返回 `int` 的设置函数一般用 0 表示接受、负数表示拒绝（例如 `RTB_SetMesh` 对越界索引返回 -1）。

### 怎么编译

仓库根的 `build.ps1` 负责全部步骤，这里只列与本目录有关的顺序，参数和细节看脚本本身：

1. `dxc` 把 `RtShaders.hlsl` 编成 DXIL 库（`lib_6_5`）并写成字节数组头文件 `gen/RtShaders.h`；`Skin.hlsl` 编成 `gen/SkinCS.h`。
2. `fxc` 把 D3D11 用的小着色器（`Composite / Alpha / RoomAO / Copy / HdrLayer / Bc7`）编成 `gen/*.h`。
3. 在 `native/rust` 里 `cargo build --release --offline --locked`，得到 `kks_liquid.lib`；它的 `build.rs` 用同一个 `dxc` 编液体的 HLSL。`-Release` 构建跳过这一步并定义 `KKSRT_NO_LIQUID`。
4. `cl` 只编 `RTBridge.cpp` 一个文件（`/LD`），链接上一步的静态库。
5. 同一步里顺带编 `test/BridgeTest.cpp`（发布构建不编）。

脚本按"源文件及其 `#include "..."` 链是否比产物新"决定跳过哪一步，所以新增被包含的文件不需要改脚本，新增独立的 `.cpp` 需要。

## 从哪读起

1. `RTBridge.cpp` 文件头的注释：三个里程碑、快照为什么存在、"任何失败都不能拖垮游戏"的总规则。
2. `enum RenderEvent` 和 `HandleEvent`：渲染线程上只有这几种事件，整个 DLL 的入口都在这里分发。
3. `struct SceneMesh`、`struct SceneMaterial`、`struct Snapshot` 和 `RTB_CommitFrame`：C# 一侧怎样描述场景，一帧的快照怎样冻结。
4. `struct Bridge`：GPU 一侧的全部状态（设备、围栏、每个目标纹理、着色器表、加速结构）。字段的注释按功能加入的先后排列，读一遍就知道有哪些渲染目标。
5. `Init` 以及它依次调用的 `CreateDevices → CreateSharedObjects → CreatePipeline → CreateStatic`。
6. `Trace → RunFrame`：每帧路径。先只看 `StageMark(...)`、`MarkTrace(...)` 和 `DispatchNamed(...)` 这些调用，它们把 1400 多行的函数切成了有名字的阶段。
7. `RtShaders.hlsl` 里的 `cbuffer Frame`、`struct GeometryRecord`、`struct Payload`，再从 `ShadowRayGen` 读起；它们分别对应 C++ 一侧的 `FrameConstants` 和 `GeometryRecord`。
8. 需要哪个子系统再读对应头文件：`Upscale.h`、`Liquid.h`、`HdrLayer.h`、`Omm.h`。

## 文件一览

`native/` 顶层的源文件（`*.bak_*` 是改动前的手工备份，不参与构建，被 `.gitignore` 排除；`gen/` 是构建生成物）：

| 文件 | 负责什么 | 怎样进入构建 |
|---|---|---|
| `RTBridge.cpp` | 桥的主体，见下一节 | `cl` 编译的唯一翻译单元 |
| `Omm.h` | 不透明度微图（OMM，DXR 1.2 里把镂空三角形预先分成"透明 / 不透明 / 未知"的小三角形）的 CPU 烘焙和工作线程；`omm::Baker` | 文件开头被包含，独立命名空间 `omm` |
| `MeshNormals.h` | 网格的平滑法线和缝合组（`SeamGroups`、`PositionsAndNormals`），以及算第一份法线的工作线程 `meshnormals::Worker` | 文件开头被包含，命名空间 `meshnormals` |
| `ImageDecode.h` | 用 Windows 自带的 WIC 在工作线程解码卡片图片（PNG / JPEG），给 `RTB_ImageSize / RTB_ImageDecode` | 文件开头被包含，命名空间 `imagedecode` |
| `Liquid.h` | 液体的薄壳：`liquid::Create / Record / EndFrame / Destroy` 转发到 Rust 的 `lq_*`，并定义全部 `RTB_Liquid*` 导出 | 文件开头被包含 |
| `kks_liquid.h` | Rust 宿主的 C ABI：`lq_*` 函数、`LqCreateInfo / LqFrame / LqRecordOwner` 等结构 | 被 `Liquid.h` 包含；Rust 侧对应 `kks_liquid/src/abi.rs` |
| `kks_liquid_stub.h` | 发布构建（`KKSRT_NO_LIQUID`）里代替 Rust 宿主应答 `lq_*` 的空实现 | 仅发布构建由 `Liquid.h` 包含 |
| `HangProbe.h` | 最近 256 帧各自做了什么的记录（`FrameNote`、`SlotNote`、`MarkList`） | 在 `RTBridge.cpp` 的匿名命名空间内部包含，依赖前面的定义 |
| `Upscale.h` | 超分（FSR 3.1 经 AMD 的加载器 DLL，DLSS 经 NVIDIA Streamline）：`Upscale`、`UpscaleRecord`、`UpscaleEnsure`、`DlssPreInit` 等 | 同上，在 `CreateSharedTexture` 之后包含 |
| `TexCompress.h` | 在游戏的 D3D11 设备上把卡片贴图压成 BC7；命名空间 `TexCompress`，渲染事件 300 / 301 | 同上；不依赖光追是否可用 |
| `HangDump.h` | 设备丢失时把现场写成 `hang_<时间>` 文件夹（`HangDump`、`HangWrite*`） | 同上，在 `LogDeviceRemoved` 之后包含 |
| `HdrLayer.h` | HDR10 输出层：盖在游戏窗口上的子窗口和交换链；命名空间 `HdrLayer`，自己的状态和事件（210 / 211），`RTB_Hdr*` 导出 | `RTBridge.cpp` 最后一行包含 |
| `RtShaders.hlsl` | 全部光线追踪着色器，见后面的导览。它还包含 Unity 着色器工程里的 `KKSUClouds.cginc`（云的公式两边共用） | `dxc -T lib_6_5` → `gen/RtShaders.h`（`g_RtShaders`） |
| `Skin.hlsl` | GPU 蒙皮的计算着色器 `SkinCS` | `dxc -T cs_6_0` → `gen/SkinCS.h` |
| `Composite.hlsl` | 全屏三角形顶点着色器 `VSMain` 和把光追阴影遮罩并入 Unity 屏幕空间阴影的 `PSMain` | `fxc` → `gen/CompositeVS.h`、`CompositePS.h` |
| `Alpha.hlsl` | 把任意格式贴图的 alpha 拷成 R8 小图（给 any-hit 着色器读）`AlphaPS` | `fxc` → `gen/AlphaPS.h` |
| `Copy.hlsl` | 光线读的颜色副本和光照图副本 `CopyPS` | `fxc` → `gen/CopyPS.h` |
| `RoomAO.hlsl` | 把房间的遮蔽乘进相机画面 `RoomAOPS` | `fxc` → `gen/RoomAOPS.h` |
| `HdrLayer.hlsl` | HDR 输出层的编码（Rec.2020、PQ 曲线）：`PSMain`、`TurnedPS`、`RegionPS` | `fxc` → `gen/HdrLayerPS.h` 等三个 |
| `Bc7.hlsl` | BC7 编码器（计算着色器 `Bc7CS`） | `fxc -T cs_5_0` → `gen/Bc7CS.h` |
| `Liquid.hlsl` | 粒子液体的全部计算核；末尾包含下面两个 `.hlsli` | 由 `native/rust/kks_liquid/build.rs` 用 `dxc` 按核逐个编（`cs_6_5`） |
| `LiquidMpm.hlsli` | 帧内的均匀网格 MPM（物质点法）求解器 | 被 `Liquid.hlsl` 包含 |
| `LiquidAmpmBridge.hlsli` | AMPM（自适应多级网格的 MPM）在桥这一帧里的部分：建固体砖、把快照溅射进液面 | 被 `Liquid.hlsl` 包含 |
| `LiquidAmpm.hlsl` | AMPM 求解器本身的各遍 | `build.rs` 用 `dxc` 编（`cs_6_6`） |
| `LiquidAmpmCommon.hlsli` | AMPM 的数据布局和公共定义 | 被 `LiquidAmpm.hlsl` 包含 |

`third_party/` 里只有两套 SDK 的头文件，没有二进制：`ffx/`（AMD FidelityFX SDK 的 API 头，许可证 `ffx/license_fidelityfx_sdk_v2.3.0.md`）和 `streamline/`（NVIDIA Streamline 的头，许可证 `streamline/license_streamline.txt`，另附 `nvngx_dlss.license.txt`）。对应的 DLL 是运行时可选件，由使用者自行获取，缺少时对应的超分后端报告不可用。Rust 一侧静态链接进 DLL 的第三方代码的声明在 `rust/THIRD_PARTY_NOTICES.txt`。DirectX-Headers 在仓库根的 `third_party/`，不在本目录。

## RTBridge.cpp 导览

文件没有分节标记。从上到下大致是下面 20 块；除最后的导出函数外，几乎全部代码都在一个匿名命名空间里，所以块与块之间靠"先定义后使用"的顺序连接。

| # | 逻辑块 | 负责什么 | 搜这些名字 | 与其它块的关系 |
|---|---|---|---|---|
| 1 | 常量与描述符堆布局 | 事件号、桥的状态、帧槽数、实例掩码位、各类上限、着色器可见描述符堆里每个槽的编号 | `enum RenderEvent`、`enum BridgeState`、`FrameSlots`、`MaskScene`、`MaskRoom`、`MaxMeshSlots`、`HeapOutput` … `HeapCount` | `Heap*` 和 `Max*` 必须与 `RtShaders.hlsl`、`Liquid.hlsl`、Rust 的根签名一致 |
| 2 | 与主线程共享的状态、日志 | C# 轮询的原子量、统计、日志队列、渲染线程分段计时、新工作预算 | `g_state`、`g_log`、`Log`、`SetInfo`、`g_passMs`、`g_stepMs`、`enum RenderPart`、`StageMark`、`struct NewWorkBudget`、`CHECK` | 被所有块使用；块 20 的 `RTB_Get*` 读它 |
| 3 | 场景描述与快照（CPU 侧） | C# 描述的网格、蒙皮、形变、材质、光照图、相机；每帧冻结的快照环 | `struct SceneMesh`、`SkinData`、`MorphData`、`Palette`、`SceneMaterial`、`SceneLightmap`、`Camera`、`Snapshot`、`g_sceneMutex`、`g_scene`、`g_materials`、`g_snapshots` | 块 20 的 `RTB_Set*` 写，块 14 读；顶点数组是不可变的 `shared_ptr`，快照持有当时的版本 |
| 4 | 送进着色器的每帧数据 | 每个几何体一条的记录和每帧常量块的 C++ 定义，以及大量渲染开关全局量 | `struct GeometryRecord`、`struct FrameConstants`、`ConstantsSize`、`g_unified`、`g_rayClamp`、`g_rtScale` | 与 `RtShaders.hlsl` 的 `GeometryRecord`、`cbuffer Frame` 逐字段对应，大小由 `static_assert` 检查 |
| 5 | GPU 侧状态 | 每个网格的 GPU 资源、贴图副本、微图、以及装下一切的 `Bridge` | `struct GpuMesh`、`AlphaTexture`、`GpuOmm`、`struct Bridge`、`g_bridge` | 只在渲染线程创建和使用；几乎所有函数的第一个参数是 `Bridge& b` |
| 6 | D3D12 小工具、围栏、延迟释放 | 建缓冲、状态转换、描述符槽分配、等围栏、把被替换的资源留到 GPU 用完再放 | `CreateBuffer`、`Transition`、`GlobalUavBarrier`、`Discard`、`CollectGarbage`、`TakeSlot`、`GiveSlotBack`、`WaitForFence`、`ReleaseWaiters`、`HeapSlot`、`WriteUav`、`WriteSrv` | 被 8、10–14 使用；`ReleaseWaiters` 是故障路径（17、19）的关键一步 |
| 7 | 诊断记录 | 每帧的 pass 顺序和标记（挂起转储用）、显存账本 | `HangProbe.h`、`KeepPassOrder`、`PassName`、`MarkTrace`、`DispatchNamed`、`enum LedgerCategory`、`UpdateLedger`、`LedgerBytes` | 块 14 每次派发都经过 `DispatchNamed`；块 17 的转储读这些记录 |
| 8 | 初始化 | 取游戏的 D3D11 设备、按适配器 LUID 建 D3D12 设备、查 DXR 级别、建共享对象、光追管线和着色器表、测试三角形和徽标 | `CreateDevices`、`CreateSharedTexture`、`CreateCompositeObjects`、`CreateSharedObjects`、`CreatePipeline`、`CreateStaticBlas`、`CreateStatic`、`Init`、`g_initStep` | 由块 19 的 `StartInit` 在独立线程上调用；`CreatePipeline` 里列出 `RtShaders.hlsl` 的全部入口名 |
| 9 | 中途包含的子系统 | 超分和 BC7 压缩 | `#include "Upscale.h"`、`#include "TexCompress.h"` | 依赖块 5、6 和 `CreateSharedTexture`；块 14 调 `UpscaleRecordPending`、`UpscaleTraceSubmitted`，块 19 分发它们的事件 |
| 10 | 光线读的贴图副本 | 用 D3D11 把材质贴图的 alpha、颜色、发光、光照图画成小的共享贴图，并按闲置时间淘汰 | `ExtractAlpha`、`CopyTexture`、`EnsureCopy`、`GatherMaterials`、`EnsureAlphaTextures`、`EvictAlphaTextures` | 结果的槽号写进块 4 的 `GeometryRecord`；受块 2 的 `NewWorkBudget` 限流 |
| 11 | 网格、蒙皮与 BLAS | 每个网格一个 BLAS（底层加速结构，装三角形）；上传顶点、法线，构建或 refit；GPU 蒙皮 | `UpdateMesh`、`struct ResolvedSurface`、`SkinMeshes`、`BottomInputs`、`EnsureRecordCapacity`、`EnsureInstanceCapacity`、`Invert4` | 被块 14 逐网格调用；用 `MeshNormals.h` 的工作线程和块 13 的微图 |
| 12 | 屏幕尺寸的目标 | 深度副本、阴影遮罩、灯可见度、半尺寸的遮蔽 / 间接光 / 反射 / 体积光 / 多灯 / 皮肤目标及其历史和蓄水池；尺寸变化时重建 | `EnsureDepthResources`、`CreateOcclusionTargets`、`EnsureCharacterSmoothness`、`g_depthMutex` | `Trace` 每帧先调；给 Unity 的 D3D11 视图通过 `g_aoSrv`、`g_giSrv` 等原子量交给块 20 |
| 13 | 计数器回读与微图 | 读回着色器写的计数器（深度行序判定、间接光平均、灯到达度）；alpha 副本回读后烘焙微图并建成 GPU 数组 | `ReadCounters`、`EffectiveRows`、`RequestAlphaReadbacks`、`CompleteAlphaReadbacks`、`BuildOmmArrays` | 计数器由 `ShadowRayGen` 等写入；微图供块 11 的 BLAS 构建使用 |
| 14 | 帧主体 | 一帧的全部 D3D12 工作：见下一小节 | `struct FrameWork`、`RunFrame`、`Frame`、`Trace`、`LogTlasFrames` | 调用 6、7、9–13 和 `liquid::Record`；是文件里最长的函数 |
| 15 | D3D11 合成 | 在 Unity 的渲染目标上画：阴影遮罩并入 Unity 的屏幕空间阴影，房间遮蔽乘进画面；用 `SwapDeviceContextState` 隔离 Unity 的状态 | `Composite`、`RoomComposite`、`compositeState` | 由块 19 分发 `EventComposite`、`EventRoomAO`；只在对应帧已追踪时才画 |
| 16 | 只在 GPU 上的网格回读 | Unity 不保留 CPU 数据的网格，从它的 D3D11 缓冲拷出来再当普通网格用 | `struct GpuMeshRead`、`IssueStaging`、`TryReadStaging`、`ReadGpuMesh`、`ProcessGpuMeshReads`、`CommitGpuMesh` | 由 `RTB_SetMeshFromGpu`、`RTB_SetMeshFromGpu2` 排队；每个帧事件开头处理；结果写回块 3 的 `g_scene` |
| 17 | 关闭、设备丢失与转储 | 释放顺序、设备移除原因的日志、挂起转储、把桥切到失败状态 | `Shutdown`、`LogDeviceRemoved`、`HangDump.h`、`Stop`、`DeviceRemoved`、`enum FailureKind`、`g_failureKind` | 任何块返回 `false` 最终都走到 `Stop`；C# 用 `RTB_GetFailureKind` 决定是否重试 |
| 18 | Unity 自己工作的 GPU 计时 | 成对的渲染事件在 D3D11 上打时间戳，量 Unity 某段命令缓冲的 GPU 时间 | `struct UnityTimers`、`UnityTimerEvent`、`EventUnityTimerBase` | 事件号 64–95；结果由 `RTB_GetUnityGpuMs` 读 |
| 19 | 事件分发与异常防护 | 渲染线程入口；初始化线程；用 SEH（Windows 结构化异常）兜住驱动里的访问违例，出错只停桥 | `HandleEvent`、`StartInit`、`InitThread`、`StopInit`、`ExceptionFilter`、`ExceptionFilterWhere`、`Guarded`、`OnRenderEvent`、`OnRenderEventAndData` | 所有渲染线程工作的唯一入口；超分事件 200–203 和压缩事件 300 / 301 也从这里转出去 |
| 20 | 导出函数 | `RTB_*`：参数检查后写块 2–4 的全局量，或读统计 | 注释 `// ---- exports`、`SetCameraFields`、`Finite`、`CopyText`、`ReleaseMaterialTextures` | 在匿名命名空间之外；中间为一个辅助函数又短暂开了一次匿名命名空间。文件最后一行包含 `HdrLayer.h` |

### 线程

| 线程 | 做什么 |
|---|---|
| Unity 主线程 | 调 `RTB_Set* / RTB_Get* / RTB_CommitFrame`，只碰互斥量或原子量保护的全局量 |
| Unity 渲染线程 | 执行 `OnRenderEvent*`，D3D11 和 D3D12 的工作都在这里录制和提交 |
| 初始化线程 | `InitThread`，仅当游戏的 D3D11 设备不是单线程设备时使用 |
| 工作线程 | 法线（`meshnormals::Worker`）、微图烘焙（`omm::Baker`）、图片解码（调用者自己的线程）；液体宿主另有自己的线程（见 `rust/README.md`） |

### 一帧里的调用顺序

C# 一侧在一帧里的调用点（事件挂载位置取自 `RTBridge.cpp` 文件头和 `enum RenderEvent` 的注释，以及 `managed/RtBridgePlugin.cs` 里的 `IssuePluginEvent*` 调用；各个 `RTB_Set*` 之间的先后次序未核实）：

1. 主线程：`RTB_SetMesh / RTB_SetSkin / RTB_SetPalette / RTB_SetMaterial* / RTB_SetRoomLights / RTB_SetRoomAmbient …` 更新场景和开关。
2. 主线程，相机的 `onPreCull`（动画之后）：`RTB_CommitFrame(frame, …)` 把当前网格表、调色板和相机复制进 `g_snapshots[frame % SnapshotRing]`。需要快照是因为渲染线程比主线程晚一帧。
3. 渲染线程，相机 `AfterDepthTexture`：事件 `EventTrace`（数据为帧号）→ `HandleEvent → ProcessGpuMeshReads → Trace → RunFrame`。
4. 渲染线程，主光的 `AfterScreenspaceMask`：事件 `EventComposite` → `Composite`。
5. 渲染线程，相机 `BeforeForwardAlpha`：事件 `EventRoomAO` → `RoomComposite`。
6. 开着超分时：主线程 `RTB_UpscaleFrame` 填一个环形槽并发事件 `200 + 槽号` → `Upscale`。
7. 没有相机帧的画面（标题、菜单）：`GL.IssuePluginEvent(EventFrame)` → `Frame → RunFrame`，只画预览和徽标。

`RunFrame` 内部（`shadows` 表示这是带深度的相机帧；各步是否执行还取决于各自的开关，条件以代码为准）：

```mermaid
flowchart TD
    A["等本帧槽的围栏 WaitForFence<br/>CollectGarbage / ReadCounters / CompleteAlphaReadbacks<br/>读上次的时间戳 → g_passMs、g_stepMs；UpdateLedger"]
    B["GatherMaterials + EnsureAlphaTextures<br/>（D3D11 画贴图副本）"]
    C["D3D11 Signal → D3D12 队列 Wait<br/>Unity 已排队的工作先完成"]
    D["UpscaleRecordPending<br/>RequestAlphaReadbacks + BuildOmmArrays"]
    E["SkinMeshes：GPU 蒙皮（计算着色器）"]
    F["逐网格 UpdateMesh：BLAS 构建或 refit<br/>填 GeometryRecord、实例表、liquid::RecordOwner"]
    G["建 TLAS（顶层加速结构，装全部实例）<br/>写 FrameConstants"]
    H["liquid::Record：液体模拟和液面"]
    I["DispatchRays 序列（下表）"]
    J["liquid::EndFrame；关闭并提交命令列表<br/>D3D12 队列 Signal；D3D11 Wait"]
    K["记下本帧相机作历史；frameIndex++；EvictAlphaTextures"]
    A --> B --> C --> D --> E --> F --> G --> H --> I --> J --> K
```

`DispatchRays` 的顺序（每步之后一个全局 UAV 屏障，让每个时间戳只包住自己那一步）：

| 顺序 | 光线生成着色器 | 尺寸 |
|---|---|---|
| 1 | `CloudMapRayGen` | 云图固定尺寸 |
| 2 | `EmitterPowerRayGen` → `EmitterCdfRayGen` | 发光面列表 |
| 3 | `ShadowRayGen` → `LightTemporalRayGen` | 深度图尺寸 |
| 4 | `AORayGen`，随后可选 `ScreenMotionRayGen`（给超分的运动矢量） | 降分辨率；运动矢量为深度图尺寸 |
| 5 | `ProbeRayGen` → `ProbeStateRayGen` → `ProbeIrradianceRayGen` → `ProbeDistanceRayGen` | 探针体 |
| 6 | `GIRayGen` → `GISpatialRayGen` | 降分辨率 |
| 7 | `ReflectionRayGen` → `ReflTemporalRayGen` → `ReflFilterRayGen` | 降分辨率 |
| 8 | `ReferenceRayGen`（调试用参考路径追踪），否则 `FogRayGen` → `FogFilterRayGen` | 降分辨率 |
| 9 | `ManyLightRayGen` → `ManySpatialRayGen` → `ManyFilterRayGen` | 降分辨率 |
| 10 | `SkinTransmissionRayGen`、`SkinScatterRayGen` | 降分辨率 |
| 11 | `AOTemporalRayGen` | 降分辨率 |
| 12 | `AOBlurRayGen` → `AOFilter2RayGen` → `AOFilter4RayGen` | 降分辨率 |
| 13 | `RayGen`（预览窗口） | 预览尺寸 |
| 14 | `BadgeRayGen`（角标） | 192 × 192 |

## RtShaders.hlsl 导览

一个 DXIL 库，所有入口共用一份全局根签名、一个 miss 表和两个命中组（`HitGroup`、`BadgeHitGroup`，在 `CreatePipeline` 里定义）。文件大致按功能加入的先后排列，前面有一段前置声明，所以函数的定义顺序和调用顺序不一致。

| 逻辑块 | 入口着色器 | 关键函数和结构 |
|---|---|---|
| 绑定与公共结构 | — | 文件开头的 `register(...)` 声明、`struct GeometryRecord`、`cbuffer Frame`、`struct Payload`、`NewPayload` |
| 坐标与深度重建 | — | `Unproject`、`FromDepth`、`DepthNdc`、`DepthWorld`、`DepthNormal`、`HalfTexelSurface`、`HalfTexelWorld`、`PackNormal`、`HashTexel` |
| 可见性查询 | — | `Transmittance`、`Visible`、`TraceThroughGaps`、`HitInGap`、`TransmittanceIndirect`、`VisibleIndirect` |
| 预览与角标 | `RayGen`、`BadgeRayGen`、`BadgeHit` | `InstanceColor`、`Background` |
| 前四盏灯的直接光 | `ShadowRayGen`、`LightTemporalRayGen` | `PenumbraCount`、`SpiralPoint`、`TerminatorOffset`、`LastLightVisibility`；同时写深度行序和灯到达度的计数器 |
| 灯与天空模型 | `CloudMapRayGen` | `RoomLight`、`LightFalloff`、`LightReach`、`LightShare`、`LightBlockers`、`RoomDirect`、`SkyRadiance`、`CieClearSky`、`EscapedSky`、`RoomAmbientAt`、`CloudLight`、`CloudSkyAt` |
| 发光面当灯 | `EmitterPowerRayGen`、`EmitterCdfRayGen` | `struct EmitterRange`、`PickEmitter`、`EmitterDirect`、`NearListedLamp` |
| 命中点的材质与着色 | — | `SurfaceAlbedo`、`SurfaceEmission`、`SurfaceSmoothness`、`BounceBrdf`、`HitRadiance`、`SecondaryDirect`、`HitUV`、`HitWetness`（读液体的湿度图集） |
| 遮蔽与间接光 | `AORayGen`、`GIRayGen`、`GISpatialRayGen`、`ScreenMotionRayGen` | ReSTIR GI（蓄水池重采样：每个像素保留一个带权重的候选样本，跨帧、跨邻域复用）：`struct GIReservoir`、`ReSTIRCandidates`、`GIHistoryHolds`、`SecondBounce`、`SurfaceMotion` |
| 时间累积与滤波 | `AOTemporalRayGen`、`AOBlurRayGen`、`AOFilter2RayGen`、`AOFilter4RayGen` | `AtrousFilter`（à-trous：步长逐遍加倍的边缘保持滤波）、`PreviousTexel`、`HistoryFrames` |
| 体积光 | `FogRayGen`、`FogFilterRayGen` | `FogPhase`、`LampAlongRay` |
| 水面与反射 | `ReflectionRayGen`、`ReflTemporalRayGen`、`ReflFilterRayGen` | `WaterHit`、`WaterWaveSlope`、`SampleGgxVisibleNormal`、`MirroredLight`、`ReflRoughness` |
| 参考路径追踪 | `ReferenceRayGen` | `RefBrdf`、`RefRandom` |
| 第 5 盏起的灯（ReSTIR DI） | `ManyLightRayGen`、`ManySpatialRayGen`、`ManyFilterRayGen` | `struct DIReservoir`、`DIInitial`、`DISampleLight`、`DIVisible` |
| 探针体（DDGI 式：规则网格上的辐照度探针，接管多次反弹） | `ProbeRayGen`、`ProbeStateRayGen`、`ProbeIrradianceRayGen`、`ProbeDistanceRayGen` | `ProbeIrradianceAt`、`ProbeIrradianceCover`、`OctEncode`、`ProbeRayDirection` |
| miss 与命中 | `Miss`、`ShadowMiss`、`SceneAnyHit`、`ClosestHit` | `PassesLight`（镂空和透光表面） |
| 皮肤 | `SkinTransmissionRayGen`、`SkinScatterRayGen` | `SkinSlabThrough`、`SkinDiffuseAlbedoOf`、`SkinScatterPdf` |

## 液体：HLSL 与 Rust 宿主的分工

| 部分 | 在哪 | 做什么 |
|---|---|---|
| 计算核 | `Liquid*.hlsl / .hlsli` | 全部 GPU 计算：粒子（PBF，基于位置的流体）、碰撞（对桥的 TLAS 做内联 `RayQuery`）、贴面液层、湿度图集、液面，以及 MPM / AMPM 求解器 |
| 宿主 | `rust/kks_liquid` | 建根签名和管线、分配缓冲、每帧把核按顺序录进桥的命令列表、读回统计；AMPM 在自己的计算队列和线程上运行 |
| 薄壳 | `Liquid.h` | 把桥的四个时机（`Create / Record / EndFrame / Destroy`）和 C# 的 `RTB_Liquid*` 转成 `lq_*` 调用；失败只关液体 |
| 桥的接入点 | `RTBridge.cpp` | 搜 `liquid::Record`、`recordOwners`、`HeapLiquid` |
| 光追读湿度 | `RtShaders.hlsl` | 搜 `HitWetness` |

液体的着色器不经过 `build.ps1` 的 `dxc` 步骤，而是由 `build.rs` 编译并嵌进 Rust 库。细节见 `rust/README.md` 和 `docs/open/液体.md`。

## 如果要拆 RTBridge.cpp

以下是根据上面的结构给出的建议，**尚未实施**。

### 建议的文件划分

| 新文件 | 装哪些块 | 说明 |
|---|---|---|
| `BridgeTypes.h` | 1、3、4、5 | 常量、场景结构、`GeometryRecord`、`FrameConstants`、`Bridge` |
| `BridgeState.h / .cpp` | 2 以及散落各处的 `g_*` | 见下面"先收拢的全局状态" |
| `D3dUtil.h` | 6 | 无状态或只依赖 `Bridge` 的小函数 |
| `Diagnostics.cpp` | 7、17 的转储部分、18 | 连同 `HangProbe.h`、`HangDump.h` |
| `Init.cpp` | 8 | `CreatePipeline` 里的入口名表可顺便改成从一张表生成 |
| `TextureCopies.cpp` | 10 | |
| `Meshes.cpp` | 11、13 的微图部分、16 | |
| `ScreenTargets.cpp` | 12 | |
| `Frame.cpp` | 14、15 | `RunFrame` 先在文件内拆成"准备 / 构建 / 派发 / 提交"几个函数 |
| `Events.cpp` | 17 的 `Shutdown / Stop`、19 | |
| `Exports.cpp` | 20 | 可再按主题分：场景、灯光与开关、统计 |

### 先收拢的全局状态

目前命名空间级的 `std::atomic` 声明就有约 105 行，另有一批靠注释 `// g_sceneMutex` 说明由哪把锁保护的普通变量。拆文件之前建议先在原文件里把它们收成结构，这一步不改变行为，也最容易审查：

| 结构 | 收哪些 | 保护方式 |
|---|---|---|
| `SceneState` | `g_scene`、`g_palettes`、`g_materials`、`g_lightmaps`、`g_camera`、`g_snapshots`，以及注释标着 `g_sceneMutex` 的开关（`g_unified`、`g_probesOn`、`g_water*`、`g_reflection` …） | 一把互斥量，成为结构成员 |
| `Settings` | 各 `RTB_Set*` 写的原子开关（`g_aoEnabled`、`g_rayClamp`、`g_rtScale`、`g_foliageLod` …） | 原子量 |
| `Stats` | `g_stat*`、`g_passMs`、`g_stepMs`、`g_part*`、账本、各 `*Srv` 和尺寸 | 原子量或各自的小互斥量 |
| `Lifecycle` | `g_state`、`g_failureKind`、`g_init*`、`g_keptDevice`、`g_lossDumped` | 原子量；部分只在渲染线程 |
| `FrameContext`（新增） | `RunFrame` 里跨阶段共用的局部量：帧槽、`constants`、`dispatch`、`shadows / occlusion` 标志、时间戳基址 | 栈上对象，按引用传给拆出的阶段函数 |

### 建议的先后顺序

1. 只加分节注释（`// ==== 11. meshes and BLAS` 这类），不移动代码。成本最低，合并冲突也最小。
2. 全局量收成上表的结构（仍在原文件）。
3. 把无状态的块（6、10、16）移成"被包含的片段"，做法与现有的 `Upscale.h` 相同：仍是一个翻译单元，`build.ps1` 不用改。
4. 拆 `RunFrame`：先引入 `FrameContext`，再按阶段切函数。
5. 最后才把片段变成独立的 `.cpp`：这一步要改 `build.ps1` 的 `cl` 命令行、增量判断（`Sources` 目前只跟随一个文件的包含链）和 `/analyze` 那一遍。

### 风险

| 风险 | 说明 |
|---|---|
| 并行开发的合并冲突 | 多条开发线同时改这个文件；移动大段代码会让未合并的分支全部冲突。第 1、2 步可以随时做，第 3 步以后应选在各线都已合并的时点 |
| 匿名命名空间的隐含依赖 | `HangProbe.h / Upscale.h / TexCompress.h / HangDump.h` 靠"包含位置之前已定义"取得 `Bridge`、`Log`、`CHECK` 等；改成独立翻译单元时这些依赖要显式化 |
| 跨语言的手工同步 | `GeometryRecord`、`FrameConstants`、`Heap*`、`MaxMeshSlots` 同时出现在 C++、HLSL 和 Rust 里；`static_assert` 只查大小，不查字段顺序 |
| SEH 的约束 | `HandleEventGuarded`、`InitGuarded` 这类函数里不能有需要析构的 C++ 对象；移动时保持它们的形状 |
| 线程归属只写在注释里 | 很多变量靠注释 "render thread only" 约定；收拢成结构时要把归属保留下来 |
| 时间戳和计时槽的编号 | `TimestampsPerSlot`、`RunFrame` 里的 `from / to` 表、`g_stepMs` 的含义互相耦合；拆派发序列时要一起移动 |
