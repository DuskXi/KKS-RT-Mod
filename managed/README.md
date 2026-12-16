# managed：BepInEx 插件（C#）

这个目录是 KKS RT Bridge 的托管一侧：一个 BepInEx 插件（BepInEx 是 Unity 游戏常用的 mod 加载框架），随游戏进程运行。
它每帧把场景（房间网格、人物、灯光、相机、深度）交给原生 DLL 做光线追踪，把游戏的材质换成统一着色器，
并提供设置、面板、网页控制器和各种诊断工具。原生一侧在 `native\`，着色器在 `unity\`，整体结构见 `docs\ARCHITECTURE.md`。

## 一眼看懂

| 问题 | 回答 |
|---|---|
| 产出什么 | `bin\KKS_RTBridge\KKS_RTBridge.dll`（发布构建在 `bin\release\KKS_RTBridge\`） |
| 谁用它 | BepInEx 在游戏（`KoikatsuSunshine`）和工作室（`CharaStudio`）启动时加载；渲染机器人（`tools\rtbot`）通过反射读它的 `BotStats`、`ShaderCensus` |
| 入口类 | `RtBridgePlugin.cs` 里的 `RtBridgePlugin : BaseUnityPlugin`，GUID `kks.rtbridge` |
| 工程文件 | 没有 `.csproj`。`build.ps1` 用 Roslyn 的 `csc.exe` 把 `managed\` 下所有 `.cs` 一次编译 |
| 命名空间 | 顶层是 `KKSRTBridge`；子目录各自有子命名空间（如 `KKSRTBridge.Web`、`KKSRTBridge.Liquid`） |
| 软依赖 | KKSAPI（`marco.kkapi`）：没装时插件照常加载，只是少了角色编辑器 / 工作室里的入口 |

规模：32 个顶层 `.cs` 加 10 个子目录，共约 6.4 万行；其中 `RtBridgePlugin.cs` 一个文件约 1.6 万行。

## 入口与每帧主流程

都在 `RtBridgePlugin.cs`。文件很大，不写行号，按函数名搜索。

| 时机 | 函数 | 做什么 |
|---|---|---|
| 插件加载 | `Awake` | 声明绝大多数配置项（`Config.Bind`），安装场景加载的跟踪（`SceneLoads.Install`） |
| 第一帧前 | `Start` | 创建各子系统对象，订阅 `Camera.onPreCull` |
| 每帧 | `Update` → `UpdateFrame` | 各子系统的每帧更新；原生桥的启动、失败后重启（`IssueInit`、`ShutDownBridge`）；把光照、反射等设置推给原生一侧（一串 `Native.RTB_Set*`）和着色器全局量；`UpdateUnifiedShading` 换材质 |
| 动画之后 | `LateUpdate` | `UnifiedShading.WatchOthers`（别的插件改过的材质）和 `UpdateHeads`（脸按头的朝向受光） |
| 相机剔除前 | `OnCameraPreCull` → `OnMainCameraPreCull` → `UpdateScene` | 这是每帧的主干：收集并发送人物（`SendRenderer`）和房间（`UpdateRoom`、`UpdateRoomMaterials`）、灯光列表（`SendRoomLights`）、天空（`SendRoomAmbient`），最后 `Native.RTB_CommitFrame` 按帧号提交。H 场景的骨骼要在这个时机读才是动画后的姿势 |
| 渲染线程 | `HookCamera`、`HookLight` 挂的 `CommandBuffer` | 深度复制和追踪挂在相机的 `AfterDepthTexture`；阴影合成挂在主光的 `AfterScreenspaceMask`；另有房间遮蔽、测光、曝光几个缓冲 |
| 界面 | `OnGUI` | 预览窗口、角标、提示文字 |
| 退出 | `OnApplicationQuit` → `ShutDownBridge` | 还原材质、卸下命令缓冲、关闭原生桥 |

`RtBridgePlugin` 是 `partial` 类，分在五个文件里：`RtBridgePlugin.cs`、`RtBridgePlugin.Water.cs`、
`RtBridgePlugin.Overlays.cs`、`Photoreal\RtBridgePlugin.Photoreal.cs`，以及 `ShaderCensus.cs` 末尾的一小段。

## 与原生 DLL 的接口（P/Invoke）

P/Invoke 是 C# 调用原生 DLL 导出函数的机制。原生 DLL 是 `KKS_RTBridgeNative.dll`（源码在 `native\`），导出函数都以 `RTB_` 开头。

| 位置 | 内容 |
|---|---|
| `RtBridgePlugin.cs` 末尾的 `internal static class Native` | 主体：光追桥的全部 `RTB_*` 声明（约 170 条 `DllImport`）。结构体数组参数用固定指针传递，原因写在声明旁的注释里 |
| `Liquid\LiquidNative.cs` | 液体模拟的导出（对应 `native\Liquid.h`） |
| `Hdr\HdrOutput.cs`、`Geometry\UnreadableMeshes.cs` | 各自用到的几条 `RTB_*`，就地声明 |
| `Materials\NativePlugins.cs`、`Perf\MappedCacheTrim.cs`、`Perf\RenderTextureLedger.cs`、`ProbeV3.cs`、`Ui\MouseRelease.cs` | 调的是 Windows 自己的 `kernel32` / `user32`，不是原生桥 |

改了 `native\` 里某个导出函数的签名，要同时改这里对应的声明；两边不匹配不会编译报错，只会在运行时出错。

## 配置项

配置项用 BepInEx 的 `Config.Bind("分区", "键名", 默认值, 说明)` 声明，保存在 `<游戏目录>\BepInEx\config\kks.rtbridge.cfg`。

| 在哪声明 | 分区 |
|---|---|
| `RtBridgePlugin.cs` 的 `Awake`（约 295 项） | `General`、`Shadows`、`Unified lighting`、`Unified shading`、`Eye adaptation`、`Indirect light`、`Ambient occlusion`、`Reflections`、`Sun`、`Room lighting`、`Clouds`、`Air`、`Glare`、`Look`、`Style`、`Photoreal`、`Characters`、`Debug`，以及一部分 `Performance` |
| `SkinScattering.cs` | `Skin` 的大部分（每种风格各一组皮肤参数） |
| `Liquid\LiquidSystem.cs` | `Liquid` |
| `Perf\*.cs`、`PerformanceProbe.cs`、`SuperResolution.cs` | `Performance` 的其余部分（每个文件声明自己的开关） |
| `Hdr\HdrOutput.cs`、`Materials\MaterialEngine.cs`、`Creator\CreatorTool.cs`、`Web\WebControl.cs` | `HDR`、`Materials`、`Creator`、`Web control` |

要点：

- 风格开关是 `[Style] Rendering style`，取值 `Anime` / `Realistic` / `Photoreal`。
- 分区名和键名里不能有 `=`、`\`、引号、撇号、方括号：`Bind` 会抛异常，整个插件静默不工作。`build.ps1` 在编译前会检查一遍。
- 改了 `Bind` 的默认值不会进到已有的 cfg 文件。验证默认值要用干净的 cfg；需要让老配置也换过去时做版本迁移，
  先例见 `docs\open\插件系统.md` 第 5 节。

### 设置分层怎么读

几百个配置项不可能平铺给玩家，所以另有一份清单给每一项定「层」。

| 文件 | 作用 |
|---|---|
| `docs\release\settings_layers.json` | 清单本体，手工维护。每项有 `section`、`key`、`layer`、`category`、`feature_id`、`label_zh`（中文名）、`styles`（在哪些风格下起作用）等 |
| `SettingLayers.cs` | 读清单（构建时作为资源 `KKSRT.SettingLayers.json` 编进 DLL），提供 `SettingLayers.Of(section, key)` |
| `Ui\ControlPanel.cs`、`Web\WebControl.cs` | 两个读者：游戏内面板和网页控制器按清单分门类显示 |
| `docs\release\设置分层.md` | 设计说明 |

层的取值：`feature`（功能开关）、`quality`（质量滑块）、`debug`（调试项）；清单里另有少量 `advanced`，
代码里没有对应的常量，它怎样被处理未核实。清单只决定怎么显示，不改任何值；没有「每个 `Bind` 都有一行」的自动检查。

## 顶层文件

主体与着色：

| 文件 | 负责什么 |
|---|---|
| `RtBridgePlugin.cs` | 插件本体：配置、场景收集、灯光列表、曝光与白平衡、天空、房间材质接管、风格开关、预览与日志、`Native` 声明 |
| `RtBridgePlugin.Water.cs` | 水面：识别水面材质，换成 `KKSUnified/RoomWater`，把最近的几块交给光追 |
| `RtBridgePlugin.Overlays.cs` | 不受光的效果（光晕、光柱、烟、粒子、画出来的阴影）换成 `KKSUnified/RoomOverlay` |
| `UnifiedShading.cs` | 统一着色：把着色器包读进内存（`EnsureLoaded`），人物材质换成 `KKSUnified/*` 并能原样换回，与 Material Editor 共处（`RegisterWithMaterialEditor`），着色器之间互换（`ChangeShader`） |
| `UnifiedPresets.cs` | 二次元风格的预设：每个材质类别一行参数，存成文本文件 |
| `ShaderCensus.cs` | 给渲染机器人的只读查询：桥会怎样处理某个着色器（不真的换） |
| `SettingLayers.cs` | 设置分层清单的读取，见上一节 |
| `SceneLoads.cs` | 跟踪 Unity 的场景加载；加载途中光追暂停 |

皮肤与身体（成人向内容的渲染，设计文档在 `docs\skin\`）：

| 文件 | 负责什么 |
|---|---|
| `SkinScattering.cs` | 皮肤次表面散射：每帧先画皮肤的辐照度预通道，再做屏幕空间扩散；`[Skin]` 配置的主体 |
| `SkinBodyMask.cs` | 皮肤部位图：按骨骼把身体和脸分区，生成毛孔、绒毛、皮脂膜的贴图，以及皮下静脉 |
| `SkinColour.cs` | 把卡片画出来的肤色收进真实皮肤的色域（保留明度和色相） |
| `TissueFlush.cs` | 黏膜和嘴唇随兴奋度充血的颜色变化 |
| `TanSoftening.cs` | 晒痕边缘的过渡：把游戏的硬边晒痕图案换成柔化的副本 |
| `FaceRelief.cs` | 脸部起伏：按比例把脸部网格抹平的法线换回几何法线 |
| `NippleContrast.cs` | 按每种乳头贴图的对比度定它的起伏深度 |
| `NippleReliefBake.cs` | 在 CPU 上把乳头贴图画出的褶皱烘焙成起伏，每种贴图一次 |
| `PubicHair.cs` | 把画在皮肤上的阴毛贴图长成有体积的发丝网格，并给光追一份 |
| `HairFibres.cs` | 头发：按贴图上每个 UV 岛的笔触求发丝走向，供程序化发丝使用 |
| `ClothWet.cs` | 衣服和头发被液体浸湿后的外观参数，交给着色器（`_KKSU_WetLook`） |

体液与液体（模拟本体在 `Liquid\`）：

| 文件 | 负责什么 |
|---|---|
| `BodyFluids.cs` | H 场景的精液改由桥自己的液体模拟发射，替代游戏原来的 Obi Fluid。发布构建不含 |
| `HLiquids.cs` | H 场景里其余液体的发现与记录，以及测试用的按需播放。发布构建不含 |
| `ObiFluidProbe.cs` | 游戏原有 Obi 流体的渲染器：记录其材质，可改用 `KKSUnified/ObiFluid` 着色 |
| `SkinEffectsLiquids.cs` | 读出 SkinEffects 模组画在皮肤上的液体贴图，合成一张，让皮肤着色器当液体画 |

超分、录制与导出：

| 文件 | 负责什么 |
|---|---|
| `SuperResolution.cs` | 超分（DLSS / FSR）：主相机按内部分辨率渲染，渲染链最后一步交给原生一侧放大 |
| `UpscaleDiagnosis.cs` | 超分启动自检：缺哪个 DLL、为什么不能运行、怎么补救 |
| `StillRecording.cs` | 逐帧录制时让每一帧都是收敛的静帧（配合 VideoExport 模组） |
| `SceneExport.cs` | 把当前场景的网格和材质参数导出给液体的离线模拟。发布构建不含 |
| `SceneRecord.cs` | 面板上的「记录当前画面」：写出相机、人物、场景状态和一份可复现的机器人任务 |

性能测量：

| 文件 | 负责什么 |
|---|---|
| `PerformanceProbe.cs` | 性能探针：每秒一行写入 `BepInEx\KKS_RTBridge_perf\perf_<时间>.csv`（帧时间、光追各步 GPU 时间、显存）；另含 `MemoryLedger` 类 |
| `ProbeAttribution.cs` | 探针第二部分：大贴图是谁创建的、桥自己的主线程时间、Unity 的性能标记 |
| `ProbeV3.cs` | 探针第三部分：从 Unity 的 player loop 内部给主线程各阶段计时，每台相机的渲染时间 |
| `BotStats.cs` | 渲染机器人放在每张图旁边的统计数字；其他模块通过 `BotStats.Providers` 加自己的 |

## 子目录

**`Creator\`（8 个文件）**：创作者工具。按住 Alt 点选人物或场景的部件，面板显示它是什么、桥怎样画它，并当场改颜色、光滑度、
类别等；修改存成规则，可以导出成规则包。入口 `CreatorTool.cs`；点选 `PartPick.cs`，事实 `PartFacts.cs`，修改 `CreatorEdits.cs`，
高亮视图 `Highlights.cs`，工作室和角色编辑器的联动 `CreatorKkapi.cs`。说明在 `docs\创作者工具.md`。

**`Diagnostics\`（5 个文件）**：诊断。`Dumps.cs` 写性能转储和画面调试转储（`BepInEx\KKS_RTBridge_dumps`）；`VramCensus.cs` 把显存按来源拆开；
`TakeoverHighlight.cs` 把还没被接管的部件涂色；`PartPicker.cs` 按屏幕坐标把那一点下面的部件写进日志；
`GameShaderInputs.cs` 记录游戏自己的着色器读到的灯光和环境光。

**`Geometry\`（3 个文件）**：进光追的几何的特殊情况。`LargeMeshes.cs` 判断超过 100 米的大网格（海、天幕、远山）哪些进光追，
只按形状和用途，不按名字；`LargeShapeProbe.cs` 是其中的形状判断，不依赖 Unity 类型，另有离线测试 `test\LargeShapeProbeTest.cs`；
`UnreadableMeshes.cs` 处理没有 CPU 副本的网格（直接读这类网格的顶点会让游戏崩溃）。

**`Hdr\`（2 个文件）**：HDR10 输出。`HdrOutput.cs` 在游戏窗口之上开一个桥自己的窗口显示 HDR 画面；`HdrCalibration.cs` 是按肉眼找显示器峰值亮度的
校准界面。设计在 `docs\hdr\方案.md`。

**`Liquid\`（4 个文件）**：液体模拟在插件一侧的部分。`LiquidSystem.cs` 每帧把时钟、发射器位置、人物包围盒和 `[Liquid]` 设置交给原生一侧；
`LiquidApi.cs` 是给其他模块和插件的公开接口；`LiquidNative.cs` 是原生导出声明；`LiquidTraces.cs` 让液体留下的干痕跨场景跟着人物。
发布构建（`build.ps1 -Release`）不编这个目录。接口说明在 `docs\liquid\接口.md`。

**`Materials\`（14 个文件）**：材质系统的宿主一侧（规则引擎本身在 `sdk\csharp`）。`MaterialEngine.cs` 汇集规则包、建规则集、缓存每个材质的解析结果；
`MaterialHooks*.cs` 是插件其余部分调用材质系统的几个入口（`.Core` 不依赖 Unity、`.Safety` 出错时退回旧表、`.Lights` 规则加的灯、
`.Globals` 规则设的着色器全局量、`.Cards` 卡内规则包的范围）；`BuiltinStages.cs` 是读材质自身属性的内置代码阶段；
`NativePlugins.cs` 加载第三方的 `*.kksrt.dll`；`MaterialInspector.cs` 是游戏内的材质检查器；`Leftovers.cs` 处理没被接管、
留在原着色器上的材质的亮度；`WaterLook.cs` 按着色器声明的属性识别水面；`UnityFacts.cs` 把 Unity 材质变成规则能读的「事实」；
`LegacyMaterialTables.cs` 是旧版写死在代码里的材质表，冻结保留，只作对照基准。

**`Perf\`（24 个文件）**：性能与显存。每个文件是一项独立的措施或测量，各带自己的 `[Performance]` 开关，文件头注释写了动机和实测数字。大致三类：
减少开销（`ParallelDynamicBones.cs`、`OutlineLod.cs`、`SmallParts.cs`、`IdleCameras.cs`、`CopyOnlyEffects.cs`、`EmptyCameraMsaa.cs`、`GraphicsJobs.cs`）；
人物卡贴图（`CardTextureCompression.cs`、`CardTextureDecode.cs`、`CardTextureRelease.cs`、`DroppedComposites.cs`、`GoneCharacterCards.cs`）；
只测量不改动的账本（`RenderTextureLedger.cs`、`MemoryAccount.cs`、`HeapHolders.cs`、`TextureHolders.cs`、`CharacterHolders.cs`、
`MaterialHolds.cs`、`CompositeOrphans.cs`）。另有 `CaptureMode.cs`（录制时全质量）、`QualityOverrides.cs`（测量用开关）、
`MappedCacheTrim.cs`、`UnityIds.cs`，以及与性能无关的 `SaveGuard.cs`（保存场景或人物卡前把材质换回原着色器，存档里不留我们的着色器）。

**`Photoreal\`（1 个文件）**：`RtBridgePlugin.Photoreal.cs`，拟真风格的相机：入射测光和白平衡。这部分是冻结的基线，改之前读 `docs\open\着色器与风格.md` 的约束。

**`Ui\`（6 个文件）**：游戏内界面。`ControlPanel.cs` 是设置面板（默认 F7）；`KkapiEntries.cs` 是角色编辑器侧栏和工作室工具栏里的入口（需要 KKSAPI）；
`CardData.cs` 把卡自己的规则包存进人物卡的扩展数据；`RtQuality.cs` 是光追质量的档位；`VSync.cs` 是垂直同步；`MouseRelease.cs` 让按住按键时鼠标脱离游戏的 3D 视角。

**`Web\`（2 个文件）**：网页控制器的服务端。`WebControl.cs` 是只听 `127.0.0.1` 的 HTTP 服务，文件头列出全部 `/api` 接口，
页面文件从插件目录下的 `webui\` 读；`Json.cs` 是一个小的 JSON 读写器。页面源码在仓库的 `webui\`。

## 构建与验证

在仓库根目录（先按 `docs\open\本机路径配置.md` 配好 `local.paths.json`）：

```
.\build.ps1             # DXR 着色器 + 原生 DLL + SDK + 本插件 + 网页，产物在 bin\KKS_RTBridge
.\build.ps1 -Install    # 另外复制进 <测试副本>\BepInEx\plugins（游戏必须关着，DLL 会被锁）
.\build.ps1 -Release    # 发布构建：定义 KKSRT_NO_LIQUID 和 KKSRT_RELEASE，不编 Liquid\、HLiquids.cs、BodyFluids.cs、SceneExport.cs
```

- 编译引用游戏的程序集（`<测试副本>\KoikatsuSunshine_Data\Managed`）、BepInEx、HarmonyX、KKSAPI、ExtensibleSaveFormat，
  以及同一次构建先编出来的 `KKSRT.Sdk.dll`。所以必须有一份装好这些的游戏。
- 编进 DLL 的资源：`docs\release\settings_layers.json`，以及 `rules\` 下每个规则包的 YAML / JSON 文件。
- 验证：启动游戏看日志（`<游戏目录>\output_log.txt`）。`Unified shading: N shaders loaded from kks_unified.unity3d` 表示着色器包装上了；
  `Character material '…'` 一行行列出每个材质换成了什么。日志里最有用的行见 `docs\ARCHITECTURE.md` 第 7 节。
- 新加配置项后用干净的 cfg 启动一次：键名非法时没有报错界面，只能从日志看出插件没起来。
- 无人值守出图和前后对比用渲染机器人，见 `docs\open\bot与测试工具.md`。

## 阅读顺序

1. `docs\ARCHITECTURE.md` 第 1–3 节：三层结构和每帧数据流。
2. `RtBridgePlugin.cs` 开头的类声明和字段，然后 `Update`、`UpdateFrame`、`OnCameraPreCull`：知道每帧发生什么。
3. 同一文件末尾的 `Native` 类：原生一侧提供了哪些能力，对照 `native\RTBridge.cpp`。
4. `UnifiedShading.cs` 的文件头注释和 `EnsureLoaded`、`ChangeShader`：材质怎样被换、怎样换回。
5. `Materials\MaterialHooks.cs` 和 `MaterialEngine.cs`：材质的类别、光滑度等值从规则包来，而不是写死在代码里。
6. `SettingLayers.cs` 和 `Ui\ControlPanel.cs`：配置项怎样变成面板。
7. 按你要接的领域读对应的文件和 `docs\open\` 里那一页：皮肤从 `SkinScattering.cs` 起，液体从 `Liquid\LiquidSystem.cs` 起，性能从 `PerformanceProbe.cs` 起。

读任何文件都先看文件头注释：这里的惯例是在文件头写清动机、做法和实测数字。

## 目录里的其他文件

工作目录里可能有 `*.bak_*` 文件，是改动前的手动备份，被 `.gitignore` 忽略，不进仓库，可以无视。
