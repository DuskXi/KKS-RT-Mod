# mod 接管边界：哪些是 mod 画的，哪些仍是游戏 / Unity / 别的插件画的

2026-11-14 14:35 UTC，standalone-renderer 分支（工作树 `<仓库旁>\kks_bridge_standalone`，插件版本 0.10.84）。
只读调研：没有运行游戏、没有构建、没有改动任何别的文件。

- 代码引用写成 `文件:行号`，路径相对工作树根目录（`RBP` = `managed/RtBridgePlugin.cs`，`US` = `managed/UnifiedShading.cs`，
  `SR` = `managed/SuperResolution.cs`，`CPP` = `native/RTBridge.cpp`）。
- 运行证据来自 `<仓库根>\renders`（只读）。
- **推断** = 从代码 / 文档 / Unity 的已知行为推出来、没有在日志里直接看到的结论。**没查到** 汇总在文末。
- 证据局全部是渲染机器人（bot）起的游戏，配置是测试副本 `<测试副本>` 当时的配置，不等于代码里的默认值。两者不同的地方会分别写出。

---

## 0. 先看结论

1. **mod 不拥有渲染循环。** 一帧仍由 Unity 2019.4 的内置前向管线驱动：深度预通道、阴影贴图、屏幕空间阴影收集、前向不透明、天空盒、
   透明、MSAA 解析、图像效果链、UI，全部是 Unity 自己排的。mod 做的是四件事：
   换材质的着色器；在 7 个相机事件 + 1 个灯光事件上挂命令缓冲；每帧设约 200 个 `_KKSU_*` 全局量；关掉 / 顶替一部分游戏和别的插件的后期。
2. **色调映射在图像效果之前。** 曝光、空气光、眩光、胶片曲线在 `CameraEvent.AfterForwardAlpha` 一次画回相机目标（RBP:11583–11700）。
   之后的整条图像效果链（游戏剩下的效果、PPv2、别的插件）拿到的已经是显示参考的画面。
3. **超分是效果链最后一环**（`UpscalePass.OnRenderImage`，SR:572–624），开着时 MSAA 关、相机 rect 缩小、投影抖动，
   从深度到整条效果链都在内部分辨率上跑。
4. **没接管的东西不是原样留着**：留在原着色器上的材质会被改色调（`Leftovers`：表面 × 主光比例，叠加层 ÷ 相机曝光）。
   所以"没接管"的部分渲染器也不能简单照搬游戏原来的材质值——它们的 `_Color` 等每帧可能在变。
5. **没接管类别的量级**（详见第 3 节）：1924 张卡普查里留在原着色器的角色材质着色器 35 种、脸部叠层着色器 24 种；
   自由 H 单局留下 11 种（6 + 5）；主游戏四张地图一局里"留在 Unity 着色上的材质"在 33 – 277 个之间；Studio 33 人场景里最多 1723 个。

---

## 1. 一帧的顺序

### 1.1 主线程（脚本阶段）

| 顺序 | 谁 | 做什么 | 来源 |
|---|---|---|---|
| Update | `RtBridgePlugin.Update` | 依次：网页控制、垂直同步、`SuperResolution.Update`、`QualityOverrides.Apply`、转储、卡片贴图压缩 / 解码的收尾、面板、`UpdateFrame` | RBP:1695–1725 |
| Update | `UpdateFrame` → `UpdateUnifiedShading` | 风格的有效值写进 `UnifiedShading.Values`；`ApplyGlobals`（人物着色的全局量）；`_unified.Update()`：每秒一轮扫描全部 `ChaControl`，每帧最多约 3 ms，换材质着色器 | RBP:2064–2107；US:281–315、411–600 |
| Update | `UpdateFrame` 其余 | 原生桥的全部参数（`RTB_Set*`）、风格全局量和关键字、`UpdateScreenSpaceAO`（关 Graphics Port 的屏幕空间 AO）、`UpdateGameCameraEffects`（每 0.5 s：关 / 顶替相机上的图像效果）、把光追结果纹理绑成全局贴图（遮蔽、间接光、反射、多灯、灯光遮罩） | RBP:1785–1914 |
| Update | `SuperResolution.Update`（每 0.5 s） | 选后端、`RTB_UpscaleConfigure(Screen.width, Screen.height)`；保证 `UpscalePass` 是主相机**最后一个组件**（不是就销毁重加） | SR:149–239 |
| LateUpdate | `RtBridgePlugin.LateUpdate` | `WatchOthers`（别的插件这一帧给我们接管过的材质换了着色器：把我们着色器带进来的默认值改回新着色器的默认值）；`UpdateHeads`（脸朝向，脸和眼睛按头部朝向受光） | RBP:1686–1693；US:656–717、2263 |
| 每台相机 onPreCull | `OnCameraPreCull`（挂在静态事件 `Camera.onPreCull` 上） | ① `SuperResolution.PreCull`：缩 `camera.rect`、`allowMSAA = false`、选这一帧的 Halton 抖动、设 `_KKSU_MipBias`；② `OnMainCameraPreCull`（只认 `Camera.main`，每帧一次）；③ `MaterialHooks.ApplyShaderGlobals`（规则包 / 插件的全局量盖在桥自己的上面） | RBP:2184–2198；SR:336–382 |
| 主相机 onPreCull | `OnMainCameraPreCull` | 载入中就清空三个命令缓冲并返回；大批网格被销毁时重启桥；`UpdateStill`；每秒找一次 `ChaControl` 和主光；`UpdateScene`（人物和房间网格送进光追、把人物移出 Unity 阴影贴图、藏替身投影体、灯光列表、天空、房间材质接管）；`RTB_CommitFrame`（相机、逆矩阵、主光方向）；液体 `Commit`；`HookCamera`；`RecordCameraBuffer`；皮肤预通道 `Frame`；`HookLight` | RBP:2214–2412 |
| 主相机 onPreCull | `Perf.CopyOnlyEffects.OnPreCull` | 这一帧"只会原样拷贝"的图像效果（`GlobalFog` 没开距离雾和高度雾时、`SSS_buffers_viewer` 没有输入时）在渲染前关掉，帧末（`WaitForEndOfFrame`）再打开 | `managed/Perf/CopyOnlyEffects.cs`:1–11、54–93 |
| 每台相机 onPreRender | `SuperResolution.OnPreRender` | 在所有 OnPreCull 之后（PPv2 在自己的 OnPreCull 里重置投影）：`nonJitteredProjectionMatrix` = 原投影，`projectionMatrix` = 抖动 × 原投影，`useJitteredProjectionMatrixForTransparentRendering = true` | SR:418–440 |
| OnPostRender | `UpscalePass.OnPostRender` | rect 还原成全屏；抖动过就 `ResetProjectionMatrix` | SR:543–553 |
| OnGUI | `RtBridgePlugin.OnGUI` | 徽章、面板、提示条（IMGUI，画在一切之后） | RBP:10123 起 |

### 1.2 渲染线程：主相机这一帧（Photoreal 风格，统一光照开）

下表里"Unity"表示这一步完全是引擎自己的行为，mod 只改了它的输入。

| # | 阶段 | 谁画 | 内容 | 来源 |
|---|---|---|---|---|
| 1 | 深度预通道 → `_CameraDepthTexture` | Unity | mod 每帧 `camera.depthTextureMode \|= Depth`（游戏的 AO 本来也要它）。超分开着且运动矢量取 Unity 的时再加 `MotionVectors`；默认"运动矢量来自光追"，这时主动**去掉** `MotionVectors` | RBP:2469–2473；SR:359–362 |
| 2 | `CameraEvent.AfterDepthTexture` | mod：`_cameraBuffer`"depth copy + trace" | `Blit(BuiltinRenderTextureType.Depth → _depthCopy)`（RFloat、相机像素大小、点采样；`Auto` 判定不可用时改拷上一帧全局 `_CameraDepthTexture`）；然后 `IssuePluginEventAndData(EventTrace = 10, 帧号)`：原生端按这一帧提交的快照建场景、发全部 `DispatchRays`（阴影遮罩、灯光可见性、遮蔽、间接光、反射、探针、空气光…），结果是 D3D11 / D3D12 共享纹理 | RBP:2510–2535；CPP:12–24、6994–7009 |
| 3 | 阴影贴图 | Unity | **Unity 仍然画级联阴影贴图**。日志里的画质：`shadows All VeryHigh, 4 cascades, 200 m, pixel lights 4`（三局都是）。mod 对它的两处改动：人物渲染器 `shadowCastingMode = Off`（`CastersHeld`：配置开 + 追踪阴影 + 统一光照）；人物的"只投影"替身（`ShadowsOnly`，如 `o_shadowcaster`）`forceRenderingOff = true`（`StandInsHidden`）。房间仍在 Unity 的阴影贴图里 | RBP:3805–3836、4243–4246；`…\20261114_112329_dual_light_a\game.log`:894 |
| 4 | 屏幕空间阴影收集 → `LightEvent.AfterScreenspaceMask`（主光） | Unity 收集；mod：`_lightBuffer`"shadow composite" | `EventComposite = 11`：原生端把光追阴影遮罩画进**当前绑定的目标**（Unity 的屏幕空间阴影遮罩）。`Mixed`（代码默认）用 MIN 混合 = 游戏阴影和光追阴影取更暗；`RayTracedOnly` 直接替换；`None` 整张清成 1；`GameOnly` 不挂这个缓冲。日志：遮罩目标 `format 27`（R8G8B8A8）、1 采样、和深度同尺寸。主光 `shadows None` 时 Unity 不做屏幕空间遮罩，这个事件不触发（**推断**；日志里 HotelLobby 的主光是 `shadows None`） | RBP:154–160、202–215、483、2405–2411、2537–2553；CPP:6209–6262；`…\dual_light_a\game.log` 的 `composite target` 行 |
| 5 | `CameraEvent.BeforeForwardOpaque` | mod：皮肤预通道（`SkinScattering`） | 把皮肤子网格用着色器的 `KKSUSKINIRRADIANCE` 通道画进 ARGBHalf 多目标（带 24 位深度）；`SkinDiffusion` 做 x、y 两遍扩散；结果设成全局 `_KKSU_SkinIrradiance` 等，供 Forward 通道读。只在 `UnifiedActive && PhysicalChara` 且统一着色开着时运行 | `managed/SkinScattering.cs`:1–13、995、1009–1122；RBP:2402 |
| 6 | 前向不透明（ForwardBase） | Unity 排序和提交；着色器是 KKSUnified 或原着色器 | 接管过的材质只有 ForwardBase（`RoomStandard` 注释：没有 ForwardAdd，Unity 不再给它们打光）；光照来自 `_KKSU_Light*[8]`、`_KKSU_LightMask`、`_KKSU_RTAO`、`_KKSU_RTIndirect`、`_KKSU_RTReflection`。**没接管的材质照旧走 Unity 的 ForwardBase + ForwardAdd、Unity 的灯和环境光** | `unity/…/Room/RoomStandard.shader`:5、55；`docs/ARCHITECTURE.md`:46–48 |
| 7 | 天空盒 | Unity | 物理天空开着时 `RenderSettings.skybox` 被换成 `KKSUnified/PhysicalSky` 的材质，原来的存起来 | RBP:5969–6018 |
| 8 | `CameraEvent.BeforeForwardAlpha` | mod，按添加顺序：`_roomBuffer`、（有条件的）整帧测光缓冲、液体表面缓冲 | ① `EventRoomAO = 12`：把房间遮蔽和人物在房间上的光追阴影**乘进相机目标**。统一光照接管了房间材质后强度被设成 0（房间着色器自己读遮蔽），所以只在"房间材质还没换完的头几帧"和"统一光照关"时真的画。② 整帧测光（`_opaqueMeterBuffer`）：只在有叠加层要按份额测光、或回退到整帧测光时挂上；**Photoreal 不走叠加层份额**。③ 液体表面：把相机目标拷到 DefaultHDR 临时图，再用 `LiquidSurface` 画一个全屏三角形 | RBP:1790、1896、2529–2534、12156–12210、11774–11777；CPP:6264 起；`managed/Liquid/LiquidSystem.cs`:1536–1555 |
| 9 | 透明队列 | Unity | 接管成 `MainItemAlphaPlus` 等的在这里；`RoomWater` 带 `GrabPass { "_KKSU_WaterGrab" }` | `unity/…/Room/RoomWater.shader`:29 |
| 10 | `CameraEvent.AfterForwardAlpha` | mod：`_exposureBuffer`"camera exposure" | 一个缓冲里依次：相机目标拷到 `TonemapTemp`（DefaultHDR）；在相机目标 alpha 里做测光标记（`CameraTonemap` 通道 2、3，叠加层通道 4）；**场景测光**（未曝光的场景光）960×540 → 240×135 → 64×36 ARGBFloat `_sceneMeterTarget`；眩光遮罩（半尺寸）；[收敛静帧：通道 6 求和、通道 7 取平均]；眩光金字塔 7 级（RGB111110Float，`CameraBloom`）；最后 `Blit(TonemapTemp → CameraTarget, CameraTonemap, 通道 0)`：曝光、白平衡、空气光、眩光、胶片曲线、8 位抖色 | RBP:11548–11700、11804–11834 |
| 10b | 同一事件，之后 | mod 的诊断（默认关） | "没接管高亮"、创作者工具的高亮 / 描边 | `managed/Diagnostics/TakeoverHighlight.cs`:88；`managed/Creator/Highlights.cs`:140、325 |
| 11 | MSAA 解析 | Unity | 原生分辨率时相机颜色目标是 8× MSAA 的半浮点图（日志：`room occlusion target … format 9, 8 samples`），mod 的 8、10 两步都直接画在这张 MSAA 目标上；`OnRenderImage` 的 source 已解析。超分开着时 1 采样 | `…\20261113_042049_scene_keep_studio_kept\game.log`；`docs/release/超分接入设计.md`:184–186 |
| 12 | 图像效果 | Unity 按组件顺序调 `OnRenderImage`；PPv2 在命令缓冲里 | 见 1.4 | |
| 13 | `CameraEvent.AfterImageEffects` | mod：液体调试点（默认关）；bot 取图 | bot 的截图在这里把当前目标拷走 —— 即**在整条效果链和超分之后、UI 之前** | `managed/Liquid/LiquidSystem.cs`:1425；`tools/rtbot/RtBot.cs`:3923、4249 |
| 14 | `CameraEvent.AfterEverything` | mod：`_meterBuffer`"exposure meter" | 成品画面整张拷出 → 256×144（带 `CameraTonemap` 通道 5 把人物份额写进 alpha）→ 64×36 ARGBFloat `_meterTarget`，异步读回（"成品画面测光"，高光保护和旧的自动曝光读它） | RBP:2440–2462 |
| 15 | 其它相机、UI | 游戏 / 别的插件 | 见 1.5 | |

同一事件上的多个缓冲按 `AddCommandBuffer` 的先后执行（RBP:2465 注释、`超分接入设计.md`:198）。第 8 步三个缓冲的先后取决于它们各自第一次挂上的时刻
（液体的 `Commit` 在 `HookCamera` 之前被调用，RBP:2389、2397）——**推断**：通常是房间 → 整帧测光 → 液体，但换相机后的第一帧可能不同。

### 1.3 全部 `AddCommandBuffer`

| 事件 | 缓冲名 | 谁加 | 条件 | 用途 | 来源 |
|---|---|---|---|---|---|
| `CameraEvent.AfterDepthTexture` | KKS RT Bridge: depth copy + trace | `HookCamera` | 桥就绪、`Camera.main` | 深度拷贝 + 光追 | RBP:2426 |
| `CameraEvent.BeforeForwardOpaque` | 皮肤预通道 | `SkinScattering.Frame` | 物理人物 + 皮肤散射开 | 皮肤辐照度和扩散 | `managed/SkinScattering.cs`:995 |
| `CameraEvent.BeforeForwardAlpha` | KKS RT Bridge: room occlusion | `HookCamera` | 同上 | 房间遮蔽乘进画面 | RBP:2427 |
| `CameraEvent.BeforeForwardAlpha` | KKS RT Bridge: eye meter, whole frame | `UpdateOpaqueMeter` | 有需要时 | 透明物之前的画面（测光用） | RBP:12164 |
| `CameraEvent.BeforeForwardAlpha` | KKS RT Bridge: liquid surface | `LiquidSystem` | 有液体表面 | 液体合成 | `managed/Liquid/LiquidSystem.cs`:1555 |
| `CameraEvent.AfterForwardAlpha` | KKS RT Bridge: camera exposure | `HookCamera` / `UpdateGlare` | 着色器包里有 `CameraExposure` | 测光、眩光、曝光、胶片曲线 | RBP:2464、11847 |
| `CameraEvent.AfterForwardAlpha` | 高亮（3 个） | 诊断 / 创作者工具 | 开关开 | 调试视图 | `TakeoverHighlight.cs`:88；`Highlights.cs`:140、325 |
| `CameraEvent.AfterImageEffects` | KKS RT Bridge: liquid debug points | `LiquidSystem` | 调试开关 | 调试点 | `LiquidSystem.cs`:1425 |
| `CameraEvent.AfterImageEffects` | bot 取图 | bot | 拍图那一帧 | 截图 | `tools/rtbot/RtBot.cs`:3923、4249；`BotServer.cs`:715、777 |
| `CameraEvent.AfterEverything` | KKS RT Bridge: exposure meter | `HookCamera` | 同上 | 成品画面测光 | RBP:2462 |
| `LightEvent.AfterScreenspaceMask`（主光） | KKS RT Bridge: shadow composite | `HookLight` | 阴影模式不是 `GameOnly` | 光追阴影并进 Unity 的屏幕空间遮罩 | RBP:2549 |
| 相机 7 个事件 + 灯 3 个事件 | GPU 计时对 | `UnityGpuTimers` | 性能探针在记录（bot 局总在记录） | 只有 D3D11 时间戳，不画东西 | `managed/ProbeAttribution.cs`:242–252 |

主光怎么选：所有启用的平行光里，照到第 10 层（人物层）+2 分、投影 +1 分，同分取强度大的（RBP:9662–9678）。
日志里：自由 H 是 `Directional Light`（shadows Soft），主游戏地图是 `Directional Light_sun`，Studio 是 `Directional Chara`。

### 1.4 图像效果链：留下的、关掉的、顶替的

**规则**（每 0.5 s 查一次，只在统一光照运行且有挂钩相机时生效；停用后原样恢复）：

| 对象 | 判定规则（精确） | 条件 | 做法 | 来源 |
|---|---|---|---|---|
| 相机上任何启用的 `Behaviour`，类型全名小写后含 `bloom` / `glare` / `lensflare` | `ReplacedEffect` | 桥的眩光在缓冲里（`_glareInBuffer`） | `enabled = false` | RBP:13265 |
| 含 `occlusion` / `ssao` / `hbao` | 同上 | `Turn off screen-space AO` 且光追 AO 开 | 同上 | RBP:13267 |
| 含 `depthoffield` / `bokeh` / `tiltshift` | 同上 | `[Look] Game depth of field` ≠ `Game`（默认 `Off`） | 同上 | RBP:13273 |
| 含 `sunshafts` / `godray` / `lightshafts` | 同上 | 空气光开 | 同上 | RBP:13275 |
| 全名以 `kksrtbridge` 开头 | — | — | 永不动 | RBP:13254 |
| `[Performance] Debug image effects off` 里列的名字片段 | 同上 | 调试 | 关 | RBP:13257–13264 |
| 类型全名正好是 `AmplifyColorEffect` | `Turn off the game colour grading`（默认开） | 桥自己有胶片曲线（着色器包里有 `CameraTonemap`）时 | 整个关掉；没有自己的曲线时改成"相机胶片曲线"（恒等 LUT + `FilmicACES`，字段 `LutTexture / LutBlendTexture / BlendAmount / Tonemapper / Exposure / LinearWhitePoint / UseVolumes`） | RBP:13194–13204、13696–13738 |
| 类型名是 `CameraEffectorConfig` 的组件 | 游戏每帧把玩家的画质设置写回 `CameraEffector`，上面关掉的效果下一帧又回来 | 同各自条件 | 把它的 `useSunShafts`、`useAmplifyOcclus`、`useBloom`、`useDOF` 属性按住为 false（原值记着） | RBP:13309–13338 |
| PPv2（`PostProcessLayer`） | 桥自己加一个全局体积 `KKS RT Bridge post-processing overrides`：`isGlobal`、`priority 1000`、`weight 1`，放在 PPv2 读的层上（优先名为 `PostProcessing` 的层） | 分别按：眩光、空气光、人眼适应、光追 AO、光追反射、景深 | 用 `enabled.Override(false)` 压掉 `Bloom`、`Graphics.SunShaftsHDR`（Graphics Port 的）、`AutoExposure`、`AmbientOcclusion`、`ScreenSpaceReflections`、`DepthOfField` | RBP:13448–13531、13570–13584 |
| PPv2 的抗锯齿 | 相机有 ≥4× MSAA 或超分在跑 | `No post antialiasing over MSAA`（默认开） | `antialiasingMode = None`（FXAA / SMAA；超分时连 TAA 也关），原模式记着 | RBP:13543–13568 |
| Graphics Port 的屏幕空间 AO | 反射调 `Graphics.KKSPort.AmbientOcclusionModeName / SetAmbientOcclusion(0)` | 同屏幕空间 AO 条件 | 关，原模式（1 深度法线 / 2 相机法线）记着 | RBP:13760–13816 |
| "只拷贝"的效果 | `GlobalFog`（既无距离雾又无高度雾）、`SSS_buffers_viewer`（无输入） | `Skip image effects that only copy`（默认开） | 只在这一帧渲染期间关 | `managed/Perf/CopyOnlyEffects.cs` |

**证据（主相机上有 `OnRenderImage` 的组件，bot 局实际状态）**：

- 自由 H（`Camera`，17 个）：
  `CameraFrameMask.Koikatu.MaskComponent`、`CrossFade`、`FidelityFX.Fsr3UpscalerImageEffect [off]`、`Graphics.FilmGrain [off]`、
  `Graphics.VAO.VAOEffect [off]`、`KKSRTBridge.UpscalePass`、`LuxWater.LuxWater_UnderWaterBlur [off]`、`LuxWater.LuxWater_UnderWaterRendering [off]`、
  `SSS_buffers_viewer`、`UnityEngine.Rendering.PostProcessing.PostProcessLayer`、`UnityStandardAssets.ImageEffects.BloomAndFlares [taken over]`、
  `…Blur [off]`、`…DepthOfField [taken over]`、`…GlobalFog`、`…SepiaTone [off]`、`…SunShafts [taken over]`、`…VignetteAndChromaticAberration [off]`
  （`…\20261114_112329_dual_light_a\game.log`:2222）。另外被关的没有 `OnRenderImage` 的：`AmplifyOcclusionEffect`、`AmplifyColorEffect`（同文件 2224–2226）。
- 主游戏地图（`ActionCamera`，13 个）：比上面少 `CameraFrameMask`、Graphics Port 的 FSR3 / FilmGrain、LuxWater 两项，多 `StrayTech.CrossfadePostProcess [off]`
  （`…\20261114_111729_sr_restart_route_fsr\game.log`:3746）。
- Studio（`Main Camera`，16 个）：`GlobalFog [off]`，`VignetteAndChromaticAberration` **开着**，其余同自由 H；没有 `UpscalePass`（那局是原生 + 8× MSAA）
  （`…\20261113_042049_scene_keep_studio_kept\game.log`:5008）。
- 所以在这三局里，**真正还在画的游戏 / 插件图像效果**是：`GlobalFog`（有雾参数时）、`CrossFade`、`CameraFrameMask` 的 `MaskComponent`、
  `SSS_buffers_viewer`（有输入时）、`PostProcessLayer`（被压掉 6 种效果和抗锯齿之后剩下的，例如 Graphics Port 的调色）、
  Studio 里的 `VignetteAndChromaticAberration`，以及没有 `OnRenderImage` 但挂在相机上的 `Obi.ObiFluidRenderer`、`CameraEffector`、`alphaShot.AlphaShot2`、
  `Graphics.TemporalScreenshotTool`（bot 日志列的组件清单，`…\dual_light_a\game.log`:2329）。
- 一个需要留意的观察：路线局里 `AmplifyColorEffect on 'ActionCamera' off` 记了 11 次、`AmplifyOcclusionEffect` 6 次，bot 在 Beach 和一次 HotelOutside 拍图时列出的
  `AmplifyColorEffect` 没有 `(off)`。说明游戏在换地图时会把它重新打开，mod 最多 0.5 s 后再关一次（**推断**：这半秒内的帧画面不同）。

**PPv2 在哪一步**：文档记录"游戏自带的 PPv2 把整套效果放在 BeforeImageEffects 的命令缓冲里（`InitLegacy` 挂在相机事件 21、6、12、18），
`OnRenderImage` 只做一次 Blit"（`docs/release/超分接入设计.md`:131，读 IL 得出）。mod 的曝光缓冲在 `AfterForwardAlpha`，早于它。

**曝光和胶片曲线为什么放在 AfterForwardAlpha**：0.9.8–0.9.16 放在 BeforeImageEffects，PPv2 先跑、把正午的房间在 1 处截断（RBP:11587–11593）。

### 1.5 别的相机和 UI（mod 不碰，或只是关掉空转的）

`Picture makers` 日志行列出每一局的相机（RBP:7148 `LogPictureMakers`）：

| 场景 | 相机（`*` = 被挂钩的主相机） | 来源 |
|---|---|---|
| 自由 H | `BackCamera` d-100 mask 0 SolidColor；`*Camera` d0 mask 0x07000D11 Skybox；`Camera` d0 mask 0x200 → 110×110；`MoveAxisCamera` d0.5 mask 0x00800000 Depth；`Camera` d1 mask 0x20 Depth（UI） | `…\dual_light_a\game.log`:2141 |
| 主游戏地图 | `BackCamera`；`*ActionCamera` d0 mask 0x03004C10 Skybox；`Camera` → 110×110；`MinimapCamera` d0 mask 0x00400000 → 1024×1024；每个角色一台 `ANAL_UI_Camera`（mask 0，→ 3840×2160） | `…\sr_restart_route_fsr\game.log`:3678、12766 |
| Studio | `BackCamera`；`*Main Camera` d-1 mask 0x20000C10 Skybox；`Camera` d0 mask 0x40000000 Depth | `…\scene_keep_studio_kept\game.log`:5783 |

- `Perf.IdleCameras`（默认开）把 AmazingNewAccessoryLogic 的 `ANAL_UI_Camera` 和 DynamicBoneDistributionEditor 的 `DBDE_UI_Camera` 在各自编辑器关着时 `enabled = false`
  （`managed/Perf/IdleCameras.cs`:1–20、118–153；日志 `Plugin cameras: 19 of AmazingNewAccessoryLogic's cameras off`）。
- Screen Space - Overlay 画布和各 UI 相机不受主相机 rect 影响；`worldCamera` 是主相机的 Screen Space - Camera 画布会跟着被超分（`超分接入设计.md`:250–251）。

### 1.6 MSAA 和 HDR 目标

| 项 | 值 | 来源 |
|---|---|---|
| 色彩空间 | Linear；`lightsUseLinearIntensity = False` | 日志 `Room lighting: … colour space Linear, linear intensity False` |
| 渲染路径 | Forward；主相机 `HDR True` | 日志 `main camera Camera: HDR True, MSAA allowed True, path Forward`（`…\dual_light_a\game.log`:1306） |
| 相机颜色目标 | `format 9`（DXGI R16G16B16A16 无类型，即 ARGBHalf）；原生 8 采样，超分下 1 采样 | 原生端日志 `room occlusion target (the camera's image)` |
| Unity 屏幕空间阴影遮罩 | `format 27`（R8G8B8A8 无类型），1 采样 | 原生端日志 `composite target (Unity's shadow mask)` |
| MSAA | 游戏设置 8×（`QualitySettings.antiAliasing = 8`，mod 只读不写）；超分开着时 `camera.allowMSAA = false`，关掉超分时还原 | RBP:13546；SR:324–327、353–358 |
| mod 自己的临时图 | `TonemapTemp` / 液体抓图：`DefaultHDR`、相机像素大小；测光：ARGBHalf / ARGBFloat；眩光：RGB111110Float（不支持时 ARGBHalf）；深度拷贝：RFloat | RBP:11602、11618、11821–11824、2484 |
| 超分输出 | 原生端给一张屏幕大小的 RGBAHalf 外部纹理，`Graphics.Blit(_output, destination)` | SR:614–623 |

超分下的内部分辨率：质量 1.5×、平衡 1.7×、性能 2×、极致性能 3×（SR:116–125）；4K 质量档实测 2560×1440（图片 json 的 `superResolution`）。

### 1.7 三种风格的差别

| 项 | Anime（二次元） | Realistic（写实） | Photoreal（拟真） | 来源 |
|---|---|---|---|---|
| 全局关键字 | `KKSU_CHARA_PHYSICAL`（"人物按房间着色"默认开；关了则无关键字） | `KKSU_CHARA_REALISTIC` | `KKSU_CHARA_REALISTIC` | RBP:276–287、13826–13841 |
| `_KKSU_Realistic` / `_KKSU_Photoreal` / `_KKSU_RoomRealistic` | 0 / 0 / 0 | 1 / 0 / 1 | 1 / 1 / 1 | RBP:1805–1809 |
| `_KKSU_FilmCurve` | 配置（ACES 0 / AgX 1 / Neutral 2；默认 Neutral） | 3 | 4 | RBP:10850、1364 |
| 人物着色的有效值 | 用户设置 | 脸法线压平 0、脸投影保留 0、三种投影强度 1、法线贴图 1、高光 1、描边光 0、眼睛假高光 0 | 同写实 | RBP:2086–2104 |
| 反射门槛 `ReflLeast` | 配置 | 0（所有表面都取光追反射） | 0 | RBP:286、1862 |
| 光追里的房间反照率 | 普通 | 跟风格走（切换时全部房间材质重发） | 同写实 | RBP:1810–1818 |
| 眩光份额 | `Glare / Share scattered`（证据局 0.06） | 同左 | `Photoreal / Lens glare share`（证据局 0.02） | RBP:11855–11857 |
| 测光 | 人眼适应（矩阵测光） | 同左 | 入射光测光（最近角色胸口朝相机的面）+ 高光保护 + 自己的白平衡；叠加层"按份额"退出测光**不启用** | `managed/Photoreal/RtBridgePlugin.Photoreal.cs`:1–20；RBP:11774–11777 |
| 皮肤预通道 | 物理人物开着时运行 | 运行 | 运行 | RBP:2402 |

风格是配置项 `[Style] Rendering style`，代码默认 `Anime`（RBP:1299）；证据局的测试副本里是 `Photoreal`。

---

## 2. 材质接管的覆盖范围

### 2.1 决定流程

**人物**（`UnifiedShading.Update`，每秒一轮；KKAPI 的重载事件触发立即扫描，之后 3 s 内每 0.25 s 一次）：

1. 遍历每个 `ChaControl` 的全部子 `Renderer`（含未激活的）。`ParticleSystemRenderer` **直接跳过**（US:455）。
2. 部位按游戏自己的列表认，不按名字（US:329–385）：虹膜 `rendEye`、眼白 `rendEyeW`、脸部叠层 `rendEyelineUp / rendEyelineDown / rendEyebrow / rendNose` 和
   参照物 `S_TEARS_01–03`、`N_Gag00–02`；头发 = `cusHairCmp[].rendHair` + `objHair[]` 下的全部渲染器 + 饰品的 `rendHair`；
   饰品 = `rendAccessory / rendNormal / rendAlpha`；皮肤 = `rendFace / rendBody / rendSimpleBody`。
   头部下面、不在任何列表里的渲染器：不遮住背后的算脸部叠层，遮住的算实体（嘴）（US:467–471）。
3. 脸部部件：叠层试 `SwitchOverlay`（→ `FaceOverlayPlus`），虹膜 / 眼白试 `SwitchEye`（→ `EyePlus` / `EyeWPlus`）；没接上的进 `Leftovers` 并记一行
   `Face overlay on the card's shader`（US:472–514）。
4. 其余材质：序号 ≥ 子网格数的是"叠加层"（Material Editor 复制出来叠在最后一个子网格上的）。头发上的光泽层（有 MatCap 贴图或 `KKUTShair`）
   **隐藏**（`SetShaderPassEnabled(pass, false)`，US:544–547、1153–1167）；否则 `SwitchToUnified` → `Decide`（US:1570–1684）。
5. `Decide` 的顺序：调试跳过名单 → KKUTS / KKUSS（只有皮肤本体接成 `SkinPlus`；脸上的 KKUTS 层在开关打开时接成 `FaceOverlayPlus`，默认关；
   其余 KKUTS 层留下）→ 名字规则 `shader-families.yaml` → PBR 规则 → Unity Standard 协议（`_MainTex + _Glossiness + _Metallic / _MetallicGlossMap / 高光工作流`，队列 < 4000）
   → 属性协议（`ProtocolTarget`，覆盖率 ≥ 0.6）→ UTS2 协议（`_1st_ShadeColor` + `_BaseColor` 或 `_utsVersion`）→ 按角色部位兜底（头发 → `HairPlus`、皮肤 → `SkinPlus`，
   要求有 `_MainTex`、受光、不是加色发光、皮肤要实心）。任何"混合"目标（名字带 `Alpha` / `Overlay`）还要过覆盖率检查：
   换过去不能比原着色器遮住更多背后的东西（`Leftovers.KeepsCoverage`）。
6. 没接上的：`Leftovers.AddAndFirst`，每种着色器记一行 `Character material left on its own shader`（US:565–568）。

**房间 / Studio 物件**（`UpdateRoomMaterials`，对象 = 被挂钩相机 `cullingMask` 画得到的、不属于任何 `ChaControl` 的 `MeshRenderer` 和 `SkinnedMeshRenderer`；RBP:6354–6533、6276–6350、ScanRoom 6936 起）：

| 判定 | 去向 | 来源 |
|---|---|---|
| 着色器名正好是 `Nature/SpeedTree` | `KKSUnified/RoomFoliage` | RBP:6285–6289 |
| `Koikano/main_item*` 或 `Shader Forge/main_item*`、队列 < 2450、有 `_MainTex` | `RoomStandard`（带颜色遮罩） | RBP:6292–6297 |
| `Standard` / `Standard (Specular setup)`，不透明或镂空 | `RoomStandard` | RBP:6300–6349、6476–6501 |
| `Standard` 的透明模式（队列 ≥ 2450 / 2501，或 `_ALPHABLEND_ON` / `_ALPHAPREMULTIPLY_ON`） | **留下**（玻璃），进 `Leftovers` | RBP:6342–6347、6471–6475 |
| 其它着色器，是"受光的不透明或镂空表面"（有 ForwardBase / Deferred 通道、有 `_MainTex` 或 `_Color`、RenderType / 队列合格），且它用到的贴图 `RoomStandard` 都放得下 | `RoomStandard`（按属性） | RBP:6096–6142、6213–6252、6319–6325 |
| 其它着色器，`RenderType = Transparent`、受光、属性协议命中某个 `*Alpha*` 统一着色器 | 那个混合统一着色器（如 `MainItemAlphaPlus`） | RBP:6329–6337 |
| 按属性协议是眼睛（道具上的角色脸） | **留下**（眼白和虹膜成对留着） | RBP:6307–6314 |
| 其余 | **留下**，进 `Leftovers`，不透明队列的记一行 `Room lighting: shader '…' left to Unity` | RBP:6465–6470、6255–6269 |
| `BillboardRenderer` 的 `Nature/SpeedTree Billboard` 材质 | `RoomFoliageBillboard` | RBP:6504–6527 |
| 名字（着色器名或材质名）含 `water` 的水平面（高 ≤ 2 m、长宽 ≥ 1 m），离相机最近的最多 4 个 | `RoomWater`（要求反射和"光追水面"都开） | RBP:6586–6667 |
| 夜里模组地图的天空穹顶（大的不受光网格） | `SkyDome` | RBP:5754–5777 |
| `RenderSettings.skybox` | 换成 `PhysicalSky` 材质（物理天空或夜空生效时） | RBP:5969–5999 |

### 2.2 名字规则表（`rules/kksrt-default/shader-families.yaml`）

| 原着色器 | 目标 | 用途 |
|---|---|---|
| `Shader Forge/main_skin`、`Koikano/main_skin`、`xukmi/SkinPlus` | `SkinPlus` | 人物 |
| `xukmi/SkinPlusReflect` / `SkinPlusTess` / `SkinPlusTessReflect` | 同名 KKSUnified | 人物 |
| `Shader Forge/main_hair`、`Koikano/hair_main_sun`、`xukmi/HairPlus(Reflect)`、`KKUTShair` | `HairPlus` | 人物 |
| `…main_hair_front`、`…hair_main_sun_front`、`xukmi/HairFrontPlus(Reflect)` | `HairFrontPlus` | 人物 |
| `Shader Forge/main_opaque(2)`、`Koikano/main_clothes_opaque`、`xukmi/MainOpaquePlus` | `MainOpaquePlus` | 人物 |
| `xukmi/MainOpaquePlusTess`、`xukmi/MainAlphaPlusTess` | 同名 KKSUnified | 人物 |
| `Shader Forge/main_alpha`、`Koikano/main_clothes_alpha`、`xukmi/MainAlphaPlus` | `MainAlphaPlus` | 人物 |
| `Shader Forge/main_item`、`Koikano/main_clothes_item`、`xukmi/MainItemPlus`、`Shader Forge/main_item_studio`、`KKUTS` | `MainItemPlus` | 人物 |
| `xukmi/MainItemAlphaPlus`、`Shader Forge/main_item_studio_alpha`、`KKUTSalpha` | `MainItemAlphaPlus` | 人物 |
| `Az/Standard`、`StandardCutoff`、`StandardItem`、`StandardItemCutout`、`StandardCloth`、`StandardClothCutout`、`StandardHair`、`IBL_Shader`、`IBL_Shader_cutoff` | `MainItemPlus` | PBR（搬 `_Color` / `_BaseColor`、`_Metallic`、`_Glossiness`、金属贴图） |
| `Az/StandardAlpha`、`StandardItemAlpha`、`StandardClothAlpha`、`IBL_Shader_alpha`、`Custom/MatCapStockingsFresnel_DoubleNormal_Safe`（`copy: _Color ← _StockingColor, _Alpha ← _MinAlpha`） | `MainItemAlphaPlus` | PBR |
| `Az/StandardEye`、`Koikano/main_eye`、`xukmi/EyePlus`、`Shader Forge/toon_eye_lod0` | `EyePlus` | 虹膜 |
| `Koikano/main_eyew`、`Az/StandardEyeW`、`xukmi/EyeWPlus`、`Shader Forge/toon_eyew_lod0` | `EyeWPlus`（在眼白渲染器上）；`FaceOverlayPlus`（在脸部叠层上） | 眼白 / 脸部叠层 |
| `xukmi/MainAlphaPlus(Tess)`、`Shader Forge/main_alpha`、`Koikano/main_clothes_alpha`（在脸部叠层上） | `FaceOverlayPlus` | 脸部叠层 |

着色器包里共 32 个着色器（日志 `Unified shading: 32 shaders loaded`），包括非材质用的 `CameraExposure / CameraTonemap / CameraBloom / PhysicalSky / SkyDome /
SkinDiffusion / SkinLiquidOverlay / ObiFluid / PubicStrands / PubicHairRT / LiquidSurface / LiquidDebug / Hidden/AlphaStats / Hidden/…/MotionVectors`
（`unity/KKSUnified/Assets/KKSUnified/Shaders` 目录）。

### 2.3 接管时从原材质带过来什么

- `material.shader = unified` 之后材质上**同名属性原样保留**——统一着色器沿用原着色器的属性布局，所以恋活那一套贴图和颜色
  （`_MainTex _ColorMask _Color _Color2 _Color3 _DetailMask _LineMask _NormalMap _NormalMapDetail _AlphaMask _ShadowColor _SpecularPower _rimpower …`、
  `_overtex1–3 / _overcolor1–3`、眼睛的 `_expression` 等）都不用搬（`docs/materials/着色器协议.md` 第 2 节）。
- `renderQueue` 保持原值，除非规则给了队列（US:1726–1729）。
- 按协议接管时名字不同的同一属性搬值：`_BumpMap → _NormalMap`、`_BaseMap / _Albedo / _AlbedoMap → _MainTex`、`_BaseColor / _MainColor → _Color`、
  `_1st_ShadeColor → _ShadowColor`，以及着色器自己声明的 `[MainTexture] / [MainColor] / [Normal]`（US:1236–1247、1310–1318、1325–1333）。
- 规则的 `copy:` 映射和 `values:`（US:1707–1725、1760–1788）。
- PBR：`_KKSU_Pbr = 1`、`_KKSU_Tint`（`_Color` × `_BaseColor`，仅在没有真的颜色遮罩时）、`_KKSU_PbrMetal`、`_KKSU_PbrSmooth`、`_KKSU_GlossScale`、`_KKSU_MetalMap`；
  **自发光不搬**（US:761–860）。
- mod 新写进材质的：`_KKSU_Class`（规则包 `character-classes.yaml`）、`_KKSU_IsFace`、皮肤的 `_Cutoff` 高于 0.5 时压到 0.5、
  脸的 `_NormalMask` 不是 `cf_face*` 时换成游戏默认脸部遮罩（`cf_face_00_md2`）、透明度实测（`asset.seeThrough`）、材质光学 `ApplyOptics`（US:1730–1754、1866–1884）。
- 房间：`_Glossiness`、`_Metallic`、`_BumpMap`、`_KKSU_RoomCutout`、`_KKSU_RoomColorMask` / `_KKSU_MaskColor1`、`_KKSU_RoomFlags`（Standard 的关键字翻成标志位）、
  高光工作流的 `_SpecGlossMap → _MetallicGlossMap`（RBP:6161–6195、6477–6500）。

### 2.4 各类别的归宿（"从不接管"的清单）

| 类别 | 归宿 | 依据 |
|---|---|---|
| 粒子（`ParticleSystemRenderer`） | **原样**。人物扫描跳过；房间扫描只看 `MeshRenderer` / `SkinnedMeshRenderer`；不进光追；不进 `Leftovers`（色调不缩放） | US:455；RBP:3830、6936 起只遍历两种渲染器 |
| UI（Canvas、IMGUI、UI 相机） | **原样** | 房间扫描按主相机 `cullingMask` 过滤；UI 在别的相机 |
| 投影器（`Projector`） | **原样**（代码里只在"谁还持有材质"的账里出现） | US:2498；`Perf/DroppedComposites.cs`:189 |
| `LineRenderer` / `TrailRenderer` / `SpriteRenderer` | **原样**（`managed/` 里没有任何处理）。**推断**：不在两种被扫描的渲染器里。证据：Studio 局里角色身上的 `Sprites/Default` 被记为留下并当叠加层 | 全文搜索无命中；`…\scene_keep_studio_kept\game.log` |
| `TextMesh`（它用 `MeshRenderer`） | **推断**：会进房间判定，文字着色器没有受光通道 → 留下，按"叠加层"把 `_Color` 除以相机曝光 | RBP:6096–6142、`Leftovers.cs`:845–847 |
| 镜头光晕（`LensFlare` / `FlareLayer`） | **原样**（代码里没有处理；只有类型名含 `lensflare` 的**图像效果**会被关） | 全文搜索无命中；RBP:13265 |
| 天空盒 | **替换**：物理天空生效时换成 `PhysicalSky`；否则是地图自己的 | RBP:5969–6018 |
| 天空穹顶网格 | 夜里的模组地图穹顶 → `SkyDome`；其余留下。`Skybox/Cubemap`（Studio 天空道具）留下，按"天空 = 场景尺度的表面"缩放 `_Exposure` | RBP:5754–5777；`Leftovers.cs`:820–847 |
| 水 | 名字含 `water` 的平面 → `RoomWater`（最多 4 个）。证据：`Lux Water/WaterSurface`、`Lux Water/WaterSurface Tessellation`、`NatureManufacture Shaders/Water/Water River Mobile` 都被换过；同时这几种也出现在"留下"名单里（第 5 个以后的水面、或反射 / 光追水面关着时） | RBP:6586–6667；日志 `Water by the rays: …` |
| 玻璃（透明 `Standard`） | **留下**，色调 × 主光比例；光追里按实测透光率当透光面 | RBP:6342–6347、6471–6475 |
| 眼镜、眼泪（`toon_glasses_lod0`、`main_clothes_item_glasses`） | 人物脸上的：**留下**（脸部叠层，无协议）。作为饰品 / 道具时按属性协议接成 `MainItemPlus` 或 `MainItemAlphaPlus` | 普查 `census.md`:22、143、164 |
| 鼻线（`toon_nose_lod0`、`Koikano/main_nose`） | **留下**（它是"乘背后的东西"的层，任何统一着色器都不合适） | US:1432–1440 |
| 漫画眼（`Koikano/sub_texture_animation`、`toon_textureanimation`） | **留下**（贴图动画，无色调属性，`Leftovers` 也管不到） | 普查；`docs/release/泛化审计.md`:127 |
| 眉毛、眼线 | 游戏用眼白着色器画的 → `FaceOverlayPlus`；用别的着色器画的（`main_eyeb`、`main_hair`、`main_skin`、`KKUSS*`、`IBL_Shader_alpha`…）留下 | `shader-families.yaml`；普查 `census.md`:157–182 |
| 剪影（`Custom/Silhouette`） | **留下**，叠加层 | 三局日志 |
| 阴影替身（`Shader Forge/shadowcast`，`o_shadowcaster`） | **隐藏**（`forceRenderingOff`），材质留在原着色器 | RBP:3805–3812 |
| `Shader Forge/mnpb`（`o_mnpa` / `cf_m_mnpb`） | **留下** | 三局日志 |
| `Shader Forge/AlphaMaskMultiply`（`o_Mask`） | **留下** | 三局日志 |
| Graphics Port 的阴影代理（`Standard`，材质名 `KKS Graphics Port shadow proxy`，挂在脸和身体上） | **留下**（源 × 0 + 目标 × 1，画了等于没画）。普查里 1100 个角色都有 | 普查 `census.md`:186；`通用性审查_20261112.md` R37 |
| 人群 / 路人（`sub_mob`） | **接管**：按属性 → `RoomStandard` | 路线局、Studio 局日志 `Room lighting: shader 'sub_mob' … -> RoomStandard` |
| SpeedTree 及其远景广告牌 | **接管**：`RoomFoliage` / `RoomFoliageBillboard` | RBP:6285、6504 |
| 地形（`Terrain`） | **原样**，只记日志，不进光追 | RBP:3132、6860；`泛化审计.md` N6 |
| Studio 道具，恋活道具着色器 | 不透明的 → `RoomStandard`；透明受光的 → `MainItemAlphaPlus`；带花纹遮罩（`_PatternMask1–3` 已赋值）的**留下**；加色的（`main_item_studio_add`）**留下** | RBP:6197–6224；Studio 局日志 |
| Material Editor 导入的着色器 | xukmi / KKUTS / KKUSS / Az / IBL 见 2.2；UTS2 原版、Toony Colors Pro 2 走签名；其它特效（`Goo`、`BetterMatcap`、`Fur/*`、`HOTATE/PrismGeom/*`、`HarvexARC/XRay`、`DA/*`、`Unlit/Glitch3DProjection`、`Xffect/*`、`Space`、`MatCap_Bumped_Plain`…）**留下** | 普查 `census.md`:119–156 |
| Unity 错误着色器（`Hidden/InternalErrorShader`） | **留下**，不进光追 | RBP:9119–9156 |
| 射精 / 体液（Obi） | `Obi.ObiFluidRenderer` 的 `fluidMaterial` 换成 `KKSUnified/ObiFluid`（开关开时）；液体模拟接管后由 mod 自己的液体表面画 | `managed/ObiFluidProbe.cs`:1–9；`managed/BodyFluids.cs`:1–14 |
| H 的粒子液体（`HParticleCtrl`） | 默认粒子原样；"H liquids by the liquid simulation"开着时改由液体模拟发射、粒子渲染器关掉 | `managed/HLiquids.cs`:1–11、340–344 |
| 阴毛 | 皮肤上画的那层关掉（`_KKSU_UnderhairStrands`），mod 自己生成蒙皮发丝网格（新增 `SkinnedMeshRenderer`） | `managed/PubicHair.cs`:1–9、954–986 |
| 人物描边 | 是每个人物材质的 `Outline` 通道；距离超过 8 m 的角色关掉这个通道（`Perf.OutlineLod`） | `managed/Perf/OutlineLod.cs`:1–7 |

### 2.5 留下的材质会被怎么改（`Leftovers`）

- 记下并缩放的属性：`_Color`、`_TintColor`、`_Tint`、`_EmissionColor`；有 `_Exposure` 时只缩放 `_Exposure`；有 `_ColorMask` 时再加 `_Color2 / _Color3 / _Color1_2 / _Color2_2 / _Color3_2`
  （`managed/Materials/Leftovers.cs`:20–27、815–839）。
- 两类：**表面**（受光）× `_keyRatio`（主光在我们这边画出的亮度 ÷ Unity 里的亮度：白天室外 1，房间 / Studio 约 90，夜里很小）；
  **叠加层**（没有受光通道、或实测是加色发光、或它所在的层主光照不到）÷ 相机曝光。天空（`RenderType = Background` 或队列 ≤ 1000）算表面
  （`Leftovers.cs`:840–849、945–962；RBP:4364–4379）。
- 颜色按"着色器把颜色画成几次幂"修正（线性空间下受光表面约 2.2 次幂），实测一次存在着色器上（`Leftovers.cs`:870–923）。
- 比例变化超过 3 % 才重写；存档、统一着色关闭、被接管时写回原值。
- 叠加层的渲染器还会在测光标记里被画成 alpha 0（不参与人眼测光）（RBP:11717–11765）。
- 没有上述属性的材质（如 `sub_texture_animation`）不进 `Leftovers`，完全是游戏原样。

---

## 3. 现有运行里的证据

### 3.1 选的局

| 类型 | 目录（`<仓库根>\renders\` 下） | 内容 |
|---|---|---|
| 自由 H | `20261114_112329_dual_light_a` | `MinsyukuMyroom`，2 个角色，FSR 质量档 2560×1440 → 4K，Photoreal |
| 主游戏多人地图 | `20261114_111729_sr_restart_route_fsr` | 一局里先自由 H，再主游戏 MinsyukuOutside（17 人）→ HotelOutside → HotelLobby → … → Beach、LightHouse，多次进出；FSR 质量档；Photoreal |
| Studio | `20261113_042049_scene_keep_studio_kept` | 原生 4K + 8× MSAA；MinsyukuOutside_studio、AquariumInside_studio 和 33 人的官方场景 |
| 卡片普查 | `20261112_032424_census`（`census.md` / `census.json`） | 1924 张卡，11 段 |
| zipmod 着色器普查 | `20261113_043458_shadercensus`（完整，小样本）、`20261113_050420_shadercensus`（15 段，没有汇总文件） | 见 3.5 |
| 观感基准集 | `look_bench\20261113_105618`（`report.md`、`metrics.json`、`ours_main`、`ours_studio`）等 7 次 | 没有接管统计，只有画面指标 |

**读数的限制**：`Character material left …`、`Face overlay …`、`Room lighting: shader … left to Unity`、`Leftovers: … on …` 这些行都是**每种着色器（或每个渲染器名 + 着色器）只记一次**，
所以它们给的是"种类"，不是材质个数。个数只有三个来源：`Unified shading: switched N materials (M in all)`、`Room lighting: N room materials … (M in all)`、
`Left on Unity's shading: N materials`（只在主光比例变化超过 25 % 时记一行）。另有 `Room lighting: … shaders: A xN B xM`，按**房间网格的第一个材质**统计接管前后。

### 3.2 自由 H（`20261114_112329_dual_light_a\game.log`）

| 项 | 数值 |
|---|---|
| 人物材质接管（`_swaps` 最大值） | **191**（6 次扫描共切换 246 次，含换装重来） |
| 房间材质接管 | **26**（房间网格 27 个：`Standard x27` → `KKSUnified/RoomStandard x27`） |
| 留在原着色器的人物着色器 | 6 种 |
| 留在原着色器的脸部叠层着色器 | 5 种（11 行） |
| 房间留下 | 0 |
| `Left on Unity's shading` 行 | 没有出现（这局主光比例没有触发记录） |

留下的着色器（全部，共 11 种）：

| 着色器 | 部位 | `Leftovers` 分类 |
|---|---|---|
| `Standard`（`KKS Graphics Port shadow proxy`） | 脸 / 身体上的代理 | 表面 |
| `Shader Forge/mnpb` | `o_mnpa` | 不在 `Leftovers`（没有色调属性） |
| `Shader Forge/shadowcast` | `o_shadowcaster` | 同上；渲染器被隐藏 |
| `Custom/Silhouette` | 剪影 | 叠加层 |
| `Goo` | 某张卡的脸材质 | — |
| `Shader Forge/AlphaMaskMultiply` | `o_Mask(Clone)` | — |
| `Shader Forge/toon_glasses_lod0` ×3、`Koikano/main_clothes_item_glasses` ×3 | 眼泪 `cf_O_namida_L/M/S` | 表面 |
| `Koikano/sub_texture_animation` ×3 | 漫画眼 `cf_O_gag_eye_00–02` | — |
| `Shader Forge/toon_nose_lod0`、`Koikano/main_nose` | 鼻线 | 表面 |

接管的人物着色器 20 种（按 `census:` 行）：`Shader Forge/main_opaque / main_hair / main_hair_front / main_item / main_skin / main_alpha`、
`Koikano/main_skin / main_clothes_item / main_clothes_opaque / hair_main_sun / hair_main_sun_front`、`xukmi/HairFrontPlusReflect / MainOpaquePlus / MainAlphaPlus / MainItemPlus`
走名字规则；`Koikano/main_clothes_item_glasses`、`Koikano/main_clothes_emblem` 走属性协议；`KKUSS`、`Standard` 走 Unity Standard 协议。

### 3.3 主游戏多人地图（`20261114_111729_sr_restart_route_fsr\game.log`，一局多张地图累计）

| 项 | 数值 |
|---|---|
| 人物材质接管（`_swaps` 最大值） | **2259**（68 次扫描共切换 8117 次，含多次进出地图） |
| 房间材质接管（一张地图内最大值） | **205**（HotelOutside）；MinsyukuOutside 113；H 房间 26 |
| `Left on Unity's shading` | **33 个**（比例 ×1，MinsyukuOutside 白天）、**229 个**（×90，室内）、**277 个**（×1） |
| 留在原着色器的人物着色器 | 12 种 |
| 留在原着色器的脸部叠层着色器 | 7 种（14 行） |
| 房间"留给 Unity"（不透明队列） | 3 种（4 行）；另有 2 种因贴图放不下而留下 |

按地图的房间网格着色器（`Room lighting: … shaders:` 行，接管前 → 接管后）：

| 地图 | 接管前 | 接管后 | 留下 |
|---|---|---|---|
| MinsyukuMyroom（H） | `Standard` 27 | `RoomStandard` 27 | 0 |
| MinsyukuOutside | `Nature/SpeedTree` 732、`Standard` 84、`Koikano/main_item_map` 16、`sub_mob` 2、`Koikano/sub_texture_subblendcutout` 1（共 835） | `RoomFoliage` 732、`RoomStandard` 104 | `Koikano/sub_texture_subblendcutout` 1 |
| HotelOutside（按日志先后和物件名推断是它；进图时有一批带人物着色器的网格被算进房间） | `Nature/SpeedTree` 543、`Standard` 289、`Shader Forge/mnpb` 42、`Koikano/main_skin` 34、`Koikano/main_item_map` 23、`Koikano/main_clothes_item_glasses` 22、`Shader Forge/main_item` 15、`Shader Forge/shadowcast` 14、`Shader Forge/toon_glasses_lod0` 9、`Koikano/main_clothes_item` 5、`sub_texture_subblendcutout` 1、`NatureManufacture Shaders/Water/Water River Mobile` 1（共 998） | `RoomFoliage` 543、`RoomStandard` 283、`RoomWater` 1（共 828） | `sub_texture_subblendcutout` 1 |
| HotelLobby（同上，推断） | `Standard` 202、`Nature/SpeedTree` 67、其余同上（共 408） | `RoomStandard` 171、`RoomFoliage` 67（共 243） | `Standard` 3（**推断**是透明玻璃）、`sub_texture_subblendcutout` 2 |

HotelOutside / HotelLobby 那两行里，接管前的房间名单带着一批人物着色器的网格（`mnpb` 42、`main_skin` 34 / 29、`shadowcast` 14、`main_clothes_item_glasses` 22、
`toon_glasses_lod0` 9…，房间层掩码是 `0xC00`，即第 10、11 层），接管后的名单里没有了（998 → 828、408 → 243）。
同一局的日志里也有这些着色器被房间那条路处理的记录：`Shader Forge/main_item`、`Koikano/main_clothes_item` → `RoomStandard`，
`Shader Forge/toon_glasses_lod0` → `MainItemAlphaPlus`，`Koikano/main_skin`、`main_clothes_item_glasses` 因贴图放不下而留下。
**推断**：进图时有一批不在任何 `ChaControl` 下、却用人物着色器的网格（是什么没查，见"没查到"）被当成房间物件，其中一部分材质被换成了房间着色器；
它们随后从房间名单里消失。这是一个瞬态（见第 7 节 #16）。

留下的着色器（这一局出现过的全部，按日志行数）：

| 次数 | 着色器 | 来自 |
|---|---|---|
| 3 | `Shader Forge/toon_glasses_lod0` | 脸部叠层（眼泪） |
| 3 | `Koikano/sub_texture_animation` | 脸部叠层（漫画眼） |
| 3 | `Koikano/main_clothes_item_glasses` | 脸部叠层（眼泪） |
| 2 | `KKUTSeyew` | 脸部叠层 |
| 2 | `Koikano/sub_texture_subblendcutout`（RenderType Transparent） | 房间 |
| 1 | `Standard`（Graphics Port 阴影代理） | 人物 |
| 1 | `Shader Forge/mnpb` | 人物；房间扫描里也出现一次 |
| 1 | `Shader Forge/shadowcast` | 人物 |
| 1 | `Custom/Silhouette` | 人物（叠加层） |
| 1 | `Goo` | 人物 |
| 1 | `Shader Forge/AlphaMaskMultiply` | 人物 |
| 1 | `Hidden/InternalErrorShader` | 人物（叠加层） |
| 1 | `Shader Forge/main_item_studio_alpha` | 人物（表面） |
| 1 | `Shader Forge/main_emblem` | 人物 |
| 1 | `Shader Forge/toon_eyew_lod0` | 人物（表面） |
| 1 | `Shader Forge/toon_eye_lod0` | 人物（表面） |
| 1 | `KKUSSitem` | 人物（表面） |
| 1 | `Shader Forge/toon_nose_lod0`、`Koikano/main_nose` | 脸部叠层（鼻线） |
| 1 | `xukmi/EyePlus` | 脸部叠层（用虹膜着色器画的眼线） |
| 1 | `Koikano/main_skin`（RenderType Custom） | 房间扫描（瞬态；另因贴图放不下留下一次） |
| 1 | `Koikano/sub_texture_cutout` | `Leftovers`（叠加层） |
| 1 | `Lux Water/WaterSurface`、`Lux Water/WaterSurface Tessellation` | `Leftovers`（叠加层）；随后被换成 `RoomWater` |
| 1 | `NatureManufacture Shaders/Water/Water River Mobile` | 无协议；随后被换成 `RoomWater` |

同一局接管的人物着色器 46 种（`census:` 行），房间按属性接管的有 `sub_mob`（6 次）、`Shader Forge/main_item`、`Koikano/main_clothes_item` → `RoomStandard`，
`Shader Forge/toon_glasses_lod0` → `MainItemAlphaPlus`。

### 3.4 Studio（`20261113_042049_scene_keep_studio_kept\game.log`）

| 项 | 数值 |
|---|---|
| 人物材质接管（`_swaps` 最大值） | **1681** |
| 房间 / 物件材质接管（最大值） | **3308** |
| `Left on Unity's shading` | 0、0、**7**、**844**（×90）、**1723**（×1） |
| 留在原着色器的人物着色器 | 7 种 |
| 留在原着色器的脸部叠层着色器 | 3 种（7 行） |
| 房间"留给 Unity" | 5 种；另有 3 种因贴图放不下而留下（4 行） |

留下的着色器（全部）：

| 次数 | 着色器 | 来自 |
|---|---|---|
| 3 | `Koikano/main_clothes_item_glasses` | 脸部叠层；房间也有一次因贴图放不下 |
| 3 | `Koikano/sub_texture_animation` | 脸部叠层 |
| 2 | `Koikano/main_skin` | 房间：因贴图放不下 / RenderType Custom |
| 1 | `Koikano/main_nose` | 脸部叠层 |
| 1 | `Shader Forge/mnpb` | 人物、房间 |
| 1 | `Shader Forge/shadowcast` | 人物 |
| 1 | `Shader Forge/AlphaMaskMultiply` | 人物 |
| 1 | `Custom/Silhouette` | 人物（叠加层） |
| 1 | `Sprites/Default` | 人物（叠加层） |
| 1 | `Standard` | 人物；`Leftovers` 里表面和叠加层各一类 |
| 1 | `Shader Forge/main_item_studio_add` | 人物；表面和叠加层各一类 |
| 1 | `Skybox/Cubemap`（RenderType Background） | 房间（Studio 天空道具），表面 |
| 1 | `MatCap/Vertex/Textured Multiply` | 房间 |
| 1 | `Unlit/Texture` | 房间 |
| 1 | `Shader Forge/main_item_studio` | 房间：花纹贴图放不下 |
| 1 | `Shader Forge/main_item_studio_alpha` | `Leftovers`（表面） |
| 1 | `Lux Water/WaterSurface` | `Leftovers`（叠加层）；水族馆泳池随后换成 `RoomWater` |
| 1 | `KKSUnified/MainItemAlphaPlus` | `Leftovers` 里出现一次（表面）——接管过的材质又被登记进留下名单，原因没查 |

按地图的房间网格：MinsyukuOutside_studio 853 个（`Nature/SpeedTree` 741、`Standard` 88、`main_item_map` 16、`main_clothes_item` 3、`sub_mob` 2、
`main_StandardMDK_studio` 2、`main_item_studio` 1）→ `RoomFoliage` 741 + `RoomStandard` 114，留下 0；
AquariumInside_studio 223 个 → `RoomStandard` 182、`RoomFoliage` 41，留下 `Standard` 5（玻璃）、`Lux Water/WaterSurface` 1。

这一局还有两条和一致性有关的记录：`Depth copy from BuiltinDepth holds no usable depth … trying LastFrameGlobal`，随后
`Neither depth source gives usable depth (0 of 31692 samples agree): ray-traced shadows will be missing or wrong in this scene`。
同样的两行在另一局 Studio（`20261113_200948_session`）也有。原生 8× MSAA 的 Studio 里深度拷贝判定失败过，原因没查（见"没查到"）。

### 3.5 文档和普查里已有的数字

| 数字 | 出处 |
|---|---|
| 人物卡协议普查：**1924 张全部载入，0 失败**；补跑的 194 张里只剩 42 个角色有部件留在原着色器，"大多是本该保持原样的特效（毛皮、故障投影、油画、加色发光）" | `docs/release/通用性审查_20261112.md`:37–40；`renders\20261112_032424_census\census.md`:3 |
| 同一次普查：留在原着色器的**人物材质着色器 35 种**（`census.md`:121–155），**脸部叠层着色器 24 种**（159–182） | `census.md` |
| "没接管高亮"里按着色器涉及的角色数（前几名）：`Standard q2000`（Graphics Port 阴影代理）**1100**；`Shader Forge/toon_nose_lod0 q3000` **306**；`Shader Forge/toon_glasses_lod0 q4010` **62 + 39**；`Shader Forge/main_hair q2900`（眉毛）**22**；`BetterMatcap q2450` **8 + 2**；`UnityChanToonShader/Toon_DoubleShadeWithFeather` **4 + 2**；`Koikano/main_color` **3**；`Fur/FurRimColorShader` **3 + 1**；`Toony Colors Pro 2/… (specular)` **3 + 2 + 1 + 1** | `census.md`:186–200 |
| 旧探针下有遗留的 **411 个角色（497 张卡）**待用新版复查；UTS（R40）、高光工作流（R39）在补跑之后才编进去——所以上面 UTS 和 Toony Colors 的数字是修之前的 | `通用性审查_20261112.md`:40、102–103 |
| zipmod 着色器普查（小样本）：30 个 zipmod、85 个包、2 种着色器（`DualScroll`、`Unlit/SpecialFX/Liquid`），各部位全部"留下" | `renders\20261113_043458_shadercensus\census.md` |
| Studio 广域：11 个官方场景 0 次丢设备；另 16 个官方场景 1 次丢设备，t5 / t10 / t15（cs0002750 / cs0005040 / cs0007330）整张发白 | `通用性审查_20261112.md`:19–28 |
| 高亮最终状态："魔法阵、泳池夜景的表面全部接管；车站剩角色外套上的一层 Standard 材质、眼泪、玻璃桌；水族馆剩 Standard 玻璃和水面（玻璃协议待做）" | `docs/release/泛化审计.md`:150–151 |
| `COMPAT.md` 的派系表：恋活原版、Vanilla Plus、KKUTS / KKUSS、Az 系映射；IBL "未接管"（**已过时**：0.10.36 起 `IBL_Shader*` 在规则表里）；`Standard`、粒子、`MeshWaterFX`、`Goo`、`Custom/*` "不碰" | `COMPAT.md`:8–15；`shader-families.yaml`:49–55 |
| `COMPAT.md` 第 100 行："牙齿、舌头、泪光、鼻线、搞笑眼还在卡的着色器上"（**部分过时**：嘴已按实体部件接管，US:461–471） | `COMPAT.md`:100 |

`docs/materials/`、`docs/bot/` 里没有现成的接管数量表（`docs/materials/验证记录.md` 是规则引擎的验证，`docs/bot/` 只有命令说明）。

---

## 4. mod 改了哪些 Unity / 游戏的全局状态

"渲染器不要自己设"= 这些由 mod 在运行时写，渲染器只要提供 mod 改之前的那个值（游戏原值）。

### 4.1 QualitySettings

| 项 | 读 / 写 | 说明 | 来源 |
|---|---|---|---|
| `activeColorSpace` | 读 | 多处按 Linear / Gamma 分支 | RBP:4383、5483、8664 等 |
| `antiAliasing` | 读 | 只用于判断"相机有 ≥4× MSAA"和日志 | RBP:13546 |
| `skinWeights` | 读 | GPU 蒙皮的每顶点骨骼数（`Auto` 时） | RBP:2790 |
| `shadows / shadowResolution / shadowCascades / shadowDistance / realtimeReflectionProbes / pixelLightCount / masterTextureLimit` | 读（日志） | 性能探针每个场景记一行 | `managed/PerformanceProbe.cs`:539–543 |
| `shadowDistance`、`pixelLightCount`、`realtimeReflectionProbes`、`shadows` | **写（仅调试开关，默认不动）** | `[Performance] Debug …` 四个测量开关，关掉时还原游戏的值 | `managed/Perf/QualityOverrides.cs`:44–91 |
| `vSyncCount` | **写（仅当 `[Performance] Vertical sync` ≠ `Game`）** | 默认 `Game` = 不动 | `managed/Ui/VSync.cs`:24–63 |
| `lodBias`、`maximumLODLevel`、`Shader.globalMaximumLOD` | 不读不写 | 全文搜索无命中 | — |
| `*_Data\boot.config` 的 `gfx-enable-gfx-jobs` | **写文件**（开关切换时，默认关） | 下次启动生效 | `managed/Perf/GraphicsJobs.cs`:1–6 |

### 4.2 RenderSettings

| 项 | 读 / 写 | 说明 | 来源 |
|---|---|---|---|
| `skybox` | **写** | 物理天空 / 夜空生效时换成 `KKS RT physical sky`，停用时还原；测天空亮度时临时换再换回 | RBP:5866–5893、5990–6013 |
| `ambientProbe`、`ambientMode`、`ambientIntensity`、`ambientSkyColor / EquatorColor / GroundColor`、`ambientLight` | 读 | 光追的天空光（探针为空时退回三色 / 单色） | RBP:5481–5506 |
| `sun` | 读 | Studio 里判断谁是太阳 | RBP:4591 |
| `fog`、`fogMode`、`fogColor`、`fogDensity`、`fogStartDistance`、`fogEndDistance` | 读（只记日志） | mod 的空气光是自己算的，不用这些值 | RBP:13431–13433、8905 |
| `defaultReflectionMode` | 读（日志） | | RBP:8906 |

### 4.3 灯

- mod **不改写场景里任何 `Light` 的属性**（`intensity / color / shadows / cullingMask / renderMode` 都没有赋值；全文搜索只有 `Leftovers` 自己那盏探针灯）。
- 它读灯、自己重建一份灯光列表（`MaxLights = 16`，RBP:3544；前 4 盏有逐像素的光追可见性，第 5–16 盏走"多灯直射"，RBP:13857）交给着色器和光追：`_KKSU_LightPos / LightColor / LightSpot` 数组和原生端。
  读的字段：`type、transform、color、intensity、range、spotAngle、shadowNearPlane、shadows、cullingMask、enabled、name`（RBP:4337–4359）。
- 重建时做的事（几何规则 + 物理灯）：主游戏里灯"按第一次亮起时的样子锁住"（Studio 不锁）；跟着相机动的灯钉在第一次见到的位置；
  只留一盏平行光当太阳，其余平行光当"补光"丢掉（日志 `Directional light '…' left out: a fill`）；太阳方向按时段移动（`MovedSun`）；
  按灯名查流明表（见 5.2）；名字含 `gaitou / gaito / street / lamp` 的平行光改成最近路灯灯头处的聚光；室内吊在天花板上方的灯挪到天花板下；
  屋里的灯穿过发光窗格改成向外的聚光；规则包可以加灯（RBP:4364–4932；`managed/Materials/MaterialHooks.Lights.cs`）。
- 对 Unity 灯的唯一动作：在主光上 `AddCommandBuffer(LightEvent.AfterScreenspaceMask)`。
- 结果：**Unity 自己的灯只照到没接管的材质**；接管过的材质不读 Unity 的灯（除了没有人物主光时退回 `_LightColor0 / _WorldSpaceLightPos0`，
  `KKSUnified.cginc`:1412–1430）。

### 4.4 光照贴图、光照探针、反射探针

| 项 | 做法 | 来源 |
|---|---|---|
| 光照贴图 | 读 `LightmapSettings.lightmaps`、每个房间渲染器的 `lightmapIndex / lightmapScaleOffset` 送进光追；不改。三局日志都是 `0 lightmaps` | RBP:8827–8854 |
| Unity 光照探针（SH） | 不读（统一着色器里没有 `ShadeSH9 / unity_SHAr`）；`RTB_SetLightProbes` 是 mod 自己的探针点（最近 4 个角色的头部） | RBP:5140–5171；着色器目录搜索 |
| 反射探针 | 不改。`unity_SpecCube0` 仍被 `SkinPlusReflect / KKPReflect`（V+ 的反射变体）和 `RoomWater` 读 | `unity/…/KKPReflect.cginc`:15；`Room/RoomWater.shader`:134 |

### 4.5 相机

| 属性 | 做法 | 条件 | 来源 |
|---|---|---|---|
| `depthTextureMode` | `\|= Depth` 每帧；超分时加或去掉 `MotionVectors` | 总是 | RBP:2470；SR:359–362 |
| `rect` | 缩成 内部 / 屏幕；`OnPostRender` 还原 | 超分开 | SR:352、550 |
| `allowMSAA` | false，停用时还原 | 超分开 | SR:353–358、324–327 |
| `projectionMatrix`、`nonJitteredProjectionMatrix`、`useJitteredProjectionMatrixForTransparentRendering` | 抖动；`ResetProjectionMatrix` 还原 | 超分（时域）开 | SR:434–439、551–552 |
| `projectionMatrix`、`worldToCameraMatrix` | 每帧 `Reset…` 再写入亚像素偏移和镜头采样（景深） | 收敛静帧 / 收敛录像 | RBP:11326 起、`UpdateStill` |
| `allowHDR` | 不写（游戏是 True） | — | 只在探针日志里读 |
| 组件 | 加 `KKSRTBridge.UpscalePass`（最后一个）；关 / 改上面 1.4 的效果 | — | SR:223–230 |
| 相机上的命令缓冲 | 见 1.3 | — | — |

### 4.6 着色器全局量和关键字

- 全局关键字只有两个：`KKSU_CHARA_PHYSICAL`、`KKSU_CHARA_REALISTIC`，一次只开一个（RBP:13826–13841）。
- 全局量全部是 `_KKSU_*` 前缀（设计文档记约 200 个），由 mod 每帧设；规则包和 SDK 插件的值在每台相机裁剪前盖上去（`MaterialHooks.Globals.cs`）。
- mod **不设** Unity 的内置全局量；`_CameraDepthTexture` 只读（`LastFrameGlobal` 模式）。它另设自己的 `_KKSU_SceneDepth`（深度拷贝）给着色器读。

### 4.7 时间

| 项 | 做法 | 条件 | 来源 |
|---|---|---|---|
| `Time.timeScale` | 设成极小值停住时间，结束时还原 | 收敛静帧 `[Look] Converged still`（默认关）；收敛录像时由 `StillRecording` 设 1e-6 | RBP:11371–11373、11494–11518；`managed/StillRecording.cs`:204–213 |
| `Time.captureFramerate` / `captureDeltaTime` | 只读（判断有没有录像在进行） | — | RBP:11280；`Perf/CaptureMode.cs`:58 |
| 录像时 | "全画质录制"（默认开）：原生分辨率、光追 Ultra、间接光每帧新光线、关植被 / 描边 / 小部件 LOD；停录后还原 | VideoExport 之类设了捕获帧率 | `Perf/CaptureMode.cs`:1–8 |

### 4.8 渲染器、网格、贴图上的改动

| 改动 | 说明 | 来源 |
|---|---|---|
| 人物渲染器 `shadowCastingMode = Off` | 见 1.2 第 3 步；还原条件：开关关、不追踪阴影、桥停 | RBP:3832–3836、4248–4254 |
| 替身投影体 `forceRenderingOff = true` | 同上 | RBP:3805–3812 |
| 小部件 `forceRenderingOff`（默认 0 px = 关） | `Perf.SmallParts` | `Perf/SmallParts.cs`:41 |
| 远处角色的 `Outline` 通道关（默认 8 m） | `Perf.OutlineLod` | `Perf/OutlineLod.cs`:47 |
| 蒙皮物件的"皮肤代理"`MeshRenderer`（`forceRenderingOff = true`，只进光追） | `MakeSkinProxies` | RBP:3009–3104 |
| `SkinnedMeshRenderer.motionVectorGenerationMode / skinnedMotionVectors` | 只在"运动矢量取 Unity 的"时改（默认取光追的，不改） | SR:231–232、299–305 |
| Material Editor 的卡片贴图压成 BC7（默认开；PSNR 50.5 dB） | Harmony 补丁 | `Perf/CardTextureCompression.cs`:1–8 |
| 晒痕贴图换成模糊过的（`[Skin] Tan line transition`，证据局 1.5） | 补 `CustomTextureCreate.SetTexture` / `ChaControl.CreateBodyTexture` | `managed/TanSoftening.cs`:1–13 |
| 皮肤线的其它改动：真实肤色增益、乳头起伏烘焙、阴毛发丝、黏膜充血、SkinEffects 的液体层、身体遮罩 | 都是在接管后的 `SkinPlus` 材质上加 `_KKSU_*` 属性或新增渲染器 | `managed/SkinColour.cs`、`NippleReliefBake.cs`、`PubicHair.cs`、`TissueFlush.cs`、`SkinEffectsLiquids.cs`、`SkinBodyMask.cs` 文件头 |
| 存档时 | `Studio.SaveScene`、`ChaFile.SaveFile` 前把材质换回游戏的着色器、`Leftovers` 写回原值，下一帧再接管 | `Perf/SaveGuard.cs`:1–6 |
| 角色编辑（`CustomScene`） | 统一着色**不启用** | RBP:2085、2110–2116 |

---

## 5. mod 从游戏的画面状态里读什么当输入（渲染器必须复现的前提）

### 5.1 场景识别

| 输入 | 怎么读 | 来源 |
|---|---|---|
| 主相机 | 只认 `Camera.main`（MainCamera 标签）；`camera.cullingMask` 决定哪些渲染器算房间、哪些灯有效 | RBP:2216；ScanRoom |
| 人物 | 每秒 `FindObjectsOfType<ChaControl>()`；`visibleAll`、`gameObject.activeInHierarchy`、`rendBody / rendFace / rendSimpleBody / rendEye / rendEyeW / rendEyeline* / rendEyebrow / rendNose`、`cusHairCmp`、`objHair`、`cusAcsCmp`、`objHeadBone`、`customMatFace`、`fileParam`、`GetReferenceInfo` | RBP:2296、3775；US:329–385 |
| 人物层 | 常量 `CharacterLayer = 10`：主光打分、水面扫描排除、`Leftovers` 判断"主光照不照得到这一层" | RBP:40、9672、6609 |
| 房间 | 相机 `cullingMask` 画得到、不在任何 `ChaControl` 下的 `MeshRenderer` / `SkinnedMeshRenderer`；进光追的还要求在扫描半径内 | RBP:6936 起 |
| 渲染队列和 RenderType | 2450 / 2500 / 3000 / 4000 / 5000 这些边界决定走哪条协议（见 2.1） | US:1354–1381；RBP:6106–6124 |
| 时段 | 主游戏 `ActionScene.Cycle.nowType`；自由 H `FreeH.FreeHBackData.timeZone`（3 夜、2 傍晚、1 白天、其它早晨）；都没有时看天空天顶亮度（< 0.17 为夜） | RBP:5918–5954；`ARCHITECTURE.md`:59 |
| 地图 | `BaseMap.no`、`infoDic[no].isOutdoors`、`MapName` | RBP:5655–5700 |
| 模式 | 场景名 `CustomScene`（造人，不接管）；`FindObjectOfType<ActionScene / HSceneProc>`；`Application.productName` 含 `Studio` | RBP:2110–2116、5049 |
| 载入中 | `Manager.Scene.IsNowLoading / IsNowLoadingFade`、`SceneLoads.Busy`：光追暂停、三个缓冲清空、皮肤预通道摘掉 | RBP:2225–2241 |
| H 的兴奋度 | `HFlag.gaugeFemale`（黏膜充血） | `managed/TissueFlush.cs`:5 |

### 5.2 灯和天空

- 流明表（`[Unified lighting] Lamp flux by name (lm)`，按灯名里的词，先匹配先用）：
  `candle=12, rosoku=12, bbq=600, fire=1500, takibi=1500, window=1000, mado=1000, gate=4000, bonbori=600, chouchin=300, gaitou=8000, gaito=8000, street=8000, *=1500`（RBP:1225–1226）。
- 名字规则：含 `sun`、或聚光且含 `window` = 站在屋里的日光（不是灯）；平行光含 `gaitou / gaito / street / lamp` = 路灯（RBP:3388–3400）。
- 单位：1 = 晴天正午 100 000 lx（`Daylight (lux per unit)`）；月光 0.3 lx（RBP:1236–1240）。
- Studio 的灯不查流明表：按作者设的 `intensity × color`、`range` 换算（在 range 的 1/5 处和 Unity 的衰减对齐）（RBP:4622–4641）。
- 天空：地图的环境色（探针 / 三色 / 单色）→ 光追的天空光和物理天空；`RenderSettings.skybox` 的亮度实测一次（渲染进小立方体贴图）决定昼夜（RBP:5795–5905）。
- **灯名、层号、灯所在的层级（"跟着相机的灯"靠父子关系和运动判断）都是输入**：渲染器里灯的名字和层不能变。

### 5.3 着色器从 Unity 读的内置量（KKSUnified 着色器目录搜索）

| 内置量 | 谁读 | 说明 |
|---|---|---|
| `_ShadowMapTexture`（屏幕空间阴影遮罩，`SHADOWS_SCREEN` 变体） | 皮肤、头发、道具的 Forward 通道 | 取 `castShadow` 和屏幕坐标；有人物主光时 `castShadow` 改用 `_KKSU_LightMask` 的可见性（`KKSUnified.cginc`:1416–1430）。没有阴影坐标的绘制由世界坐标算屏幕位置（`COMPAT.md` 四之二） |
| `_LightColor0`、`_WorldSpaceLightPos0` | 20 个 / 8 个文件 | Unity 的主光；统一光照下只在没有人物主光时用 |
| `unity_4LightPosX0…`（顶点光，`VERTEXLIGHT_ON`） | `KKPVertexLights.cginc` | 二次元路径的顶点光 |
| `unity_SpecCube0` | V+ 反射变体、`RoomWater` | Unity 的反射探针 |
| `_Time.y` | `MainItemPlus` / `MainItemAlphaPlus`（恋活的贴图动画）、`KKSULights.cginc`（水下焦散）、`RoomWater`（波纹） | 画面随 Unity 的着色器时间变 |
| `_ScreenParams`、`_ProjectionParams` | 多处 | 屏幕坐标、翻转 |
| `_CameraDepthTexture` | 只在注释里（`CameraTonemap` 说明"读它读不到深度"）；着色器实际读 `_KKSU_SceneDepth` | |
| `unity_Lightmap`、`ShadeSH9`、`unity_FogColor`、`UNITY_APPLY_FOG`、`_CameraMotionVectorsTexture` | **不读** | 统一着色器不吃 Unity 的光照贴图、SH 环境光、雾 |

`_CameraMotionVectorsTexture` 只在托管侧读（超分、且运动矢量取 Unity 的时；SR:541、586）。

### 5.4 没接管部分依赖的游戏状态（渲染器要自己保证）

留在原着色器上的材质仍然吃：Unity 的灯（ForwardBase + ForwardAdd，`pixelLightCount = 4`）、`RenderSettings` 的环境光、Unity 的阴影贴图、反射探针、
`RenderSettings.fog*`（如果它的着色器用雾）、游戏自己设的 ramp / 线条 / 阴影全局量（恋活着色器的 `_RampG`、`_LineColorG`、`_ambientshadowG` 等——
**推断**：这些由游戏的脚本设，mod 的 `managed/` 里没有设它们的代码）。再叠上 2.5 的色调缩放。

---

## 6. mod 知道的其它插件的渲染功能

| 插件 / 功能 | mod 怎么认 | mod 做什么 | 来源 |
|---|---|---|---|
| **Graphics Port**（`Graphics.KKSPort`，同一作者的插件） | 反射找类型 `Graphics.KKSPort` 的 `SetAmbientOcclusion / AmbientOcclusionModeName` | 光追 AO 开着时把它的屏幕空间 AO 设 0，关掉时还原（模式名是中文：`关` / `相机法线` / 其它） | RBP:13760–13816 |
| Graphics Port 的 `Graphics.SunShaftsHDR`（PPv2 效果） | 反射找类型 | 空气光开着时用桥的体积压掉 | RBP:13492–13505 |
| Graphics Port 的阴影代理（`Standard`，`KKS Graphics Port shadow proxy`） | 按"画了等于没画"认出 | 留在原着色器；高亮视图里跳过 | `Leftovers.cs`:505 附近；`通用性审查_20261112.md` R37 |
| Graphics Port 的 FSR3（`FidelityFX.Fsr3UpscalerImageEffect`）、`Graphics.CTAA_PC`、PPv2 的 TAA | 文档约束 | "我们的超分开着时都必须关，否则抖动和 rect 会叠加"；代码里只主动关了 PPv2 的 AA（证据局里 FSR3 和 CTAA 本来就是关的） | `超分接入设计.md`:145；RBP:13543–13568 |
| Graphics Port 的"半透明衣服改为不透明"、`ReorderScripts`、`CreatePng` 钩子 | 文档 | 先于统一着色换材质（阈值问题已在 Graphics Port 里修）；`ReorderScripts` 会重加 `PostProcessLayer` 打乱组件顺序，所以 `UpscalePass` 每 0.5 s 查一次是不是最后一个 | `COMPAT.md`:38–40；`超分接入设计.md`:152、170 |
| Graphics Port 的 `Graphics.SSS`、`SSS_buffers_viewer`、`SEGI`、`GTAO`、`VAO`、`AmplifyOcclusion`、`DitheredShadows`、`FocusPuller`、`FilmGrain`、`TemporalScreenshotTool` | 只按类型名的通用规则（含 `occlusion` / `ssao` / `hbao` 的会被关） | `SSS_buffers_viewer` 无输入时按"只拷贝"跳过；其余在证据局里本来就是 off | `Perf/CopyOnlyEffects.cs`；bot 组件清单 |
| **PPv2**（游戏和 Graphics Port 共用） | `PostProcessLayer` / `PostProcessVolume` 类型 | 见 1.4 | RBP:13448–13584 |
| **AmplifyColor**（游戏的调色 LUT） | 类型全名 `AmplifyColorEffect` | 关掉，或改成恒等 LUT 的胶片曲线 | RBP:13194–13204、13696–13758 |
| 游戏的 `CameraEffectorConfig` | 类型名 | 按住 4 个开关 | RBP:13309–13338 |
| **Material Editor** | 反射 | 把 KKSUnified 着色器登记进它的着色器列表和属性表；它复制出来的我们的材质会被收进来；卡片贴图 BC7 压缩、并行解码、角色销毁时释放 | US:2308–2430；`Perf/CardTexture*.cs` |
| **KKAPI** | 软依赖 `marco.kkapi` | 重载事件触发立即扫描；造人 / Studio 界面入口；卡片里的每卡设置 | RBP:31；US:719–760 |
| **Obi Fluid**（游戏的射精液体，`Obi.ObiFluidRenderer` 在相机上） | 反射 | `fluidMaterial` 换成 `KKSUnified/ObiFluid`；或整个由液体模拟接管（补 `ObiEmitterCtrl`、`HParticleCtrl`） | `managed/ObiFluidProbe.cs`、`BodyFluids.cs`、`HLiquids.cs` |
| **SkinEffects** + **KoiSkinOverlay** | 反射 | 把 SkinEffects 的汗 / 泪 / 唾液 / 爱液 / 精液叠层合成一张液体图给皮肤着色器当液体画 | `managed/SkinEffectsLiquids.cs`:1–9 |
| **VideoExport** | Harmony 补它的录制协程 | 收敛录像：每张图先求和再让它截；设了捕获帧率时进"全画质录制" | `managed/StillRecording.cs`:1–14；`Perf/CaptureMode.cs` |
| **Screencap**（`Screencap.ScreenshotManager`、`alphaShot.AlphaShot2`） | bot 反射调它；文档 | 它把相机按 7680×4320 再渲一次：收敛静帧期间不往求和里加；深度按相机像素读（R57） | `tools/rtbot/BotUpscale.cs`:149–201；`无噪点渲染模式.md`:63–64；`通用性审查_20261112.md` R57 |
| **GraphicsSettings**（keelhauled，`Optimize in background`） | 文档 / bot | 失焦时它把 `QualitySettings.antiAliasing` 设成 0；bot 让它恢复并在每张图的日志里记 MSAA；超分用 `allowMSAA = false` 就是为了不受它影响 | `tools/rtbot/RtBot.cs`:854；`超分接入设计.md`:158；`TODO.md`:536 |
| **AmazingNewAccessoryLogic**、**DynamicBoneDistributionEditor** | 按类型和字段 | 它们每人一台的空相机在编辑器关着时关掉 | `Perf/IdleCameras.cs` |
| **Cosplay Academy** | 文档 | 主游戏里会丢掉全部 ME 修改，要求保持关闭 | `COMPAT.md`:41 |
| **UncensorSelector**、**ClothesToAccessories** | 显存账里提到 | 只是"谁还持有合成贴图"的归因 | `Perf/MaterialHolds.cs`、`CompositeOrphans.cs` |
| **IllusionFixes**、**ABMX** | 并行动态骨骼的注释里提到 | 不涉及画面 | `Perf/ParallelDynamicBones.cs` |
| LuxWater（地图的水）、StrayTech CrossfadePostProcess、Cinemachine、`CrossFade`、`CameraFrameMask` | 只出现在组件清单和 `CopyOnlyEffects` 的注释里 | 不动（`CrossFade` 和 `MaskComponent` 明确"留着"，因为它们要保存那一帧） | `Perf/CopyOnlyEffects.cs`:9–10 |
| NightDarkener、KKS_PostProcessingEffect | `managed/` 和 `tools/rtbot/` 里**没有任何引用** | 无 | 只在 `docs/standalone/设计.md`:309 的插件清单里出现 |

### 6.1 `COMPAT.md` 第十节：屏幕空间的 pass 和超分共存（原文要点）

适用于"任何往相机画面里画东西的代码"，包括桥自己的、皮肤线的、液体线的和第三方的（`COMPAT.md`:102–153）：

1. **尺寸从相机拿**：`camera.pixelWidth / pixelHeight`、`_ScreenParams`，不要 `Screen.width / height`。
2. **矩阵在 pass 发生的那一刻拿**，不要在 `OnPreCull / Update / LateUpdate` 缓存：抖动在 `OnPreRender` 才进投影，`OnPostRender` 之后又还原。
   桥自己在 `OnPreCull` 里要带抖动的矩阵时用 `SuperResolution.RayProjection`——必须传没抖动的投影，且在这一帧 `PreCull` 之后、`OnPreRender` 之前调。
3. **超分之后不要再往画面上画东西。**
4. **跨缓冲用同一个 uv 之前先确认两张图尺寸一致。**
5. 运动矢量：写深度但不写运动矢量的 pass 会被按背后那层的运动重投影；桥默认用光追自己的 `ScreenMotionRayGen`，这类数据要进桥的输入。

"超分永远是最后一步"是定下来的做法；"给效果假装没有超分的矩阵和分辨率"被否掉。

---

## 7. 已知的、会让同一场景两次渲染不一样的细节

| # | 细节 | 说明 | 来源 |
|---|---|---|---|
| 1 | 线性 / Gamma | 着色器工程强制 Linear；Gamma 工程会让非金属 F0 变成 0.22、整体发灰。`lightsUseLinearIntensity = False`，灯色取 `color.linear × intensity` | `ARCHITECTURE.md`:54；RBP:4343–4345 |
| 2 | 深度行序（上下翻转） | 原生端每个场景用稀疏主光线对比深度拷贝，自己判定行序；场景载入时 `RTB_ResetShadowOrientation`；判定期间样本被丢弃直到最后一次建场景工作后 1.5 s。调试覆盖 `[Debug] Depth rows (override)`。bot 每张图记 `rows vs screen: straight …, flipped … -> flipped`；每局第一张图同步读回并顺便判断读回要不要翻 | RBP:1621–1625、2122–2172、1841；`docs/bot/使用手册.md`:121；bot 日志 |
| 3 | 深度拷贝来源 | `Auto`：先 `BuiltinDepth`，一致样本 < 5 % 时换 `LastFrameGlobal`（每场景只换一次），都不行就记"这个场景的光追阴影会缺失或错"。两局 Studio（原生 8× MSAA）都落到了"都不行" | RBP:171–176、2149–2171；3.4 |
| 4 | 原生 8× MSAA 对超分 | 原生：相机目标 8 采样半浮点；超分：1 采样、内部分辨率、投影抖动（Halton 2 / 3，相位数 `ceil(8 × 比例²)`）、贴图 mip 偏移 `log2(1 / 比例) − 1`（质量档 −1.58）。画面必然不同 | SR:127–146、374–381；1.6 |
| 5 | bot 的"快速模式" | 观感基准集默认 1920×1080、无 MSAA；`--full` 才是 4K + MSAA；基准集显式用原生不用超分 | `docs/bot/观感基准集.md`:2 节 |
| 6 | 换机位后的第一张 | 人眼测光和光追的时间累积按帧、按读数推进；按秒等待时帧数不够，"换机位后最先拍的图曝光能差 1.5 档"。现在拍前要求：相机静止的帧数 ≥ 桥最长的时间累积（找不到就 24 帧），且显示曝光最近 0.5 s 变化 < 0.02 档；上限 20 s / 10 s | `docs/bot/使用手册.md`:52–61；`tools/rtbot/BotSettle.cs`:1–12 |
| 7 | `steady=` 几乎每次等到超时 | 每个机位白等约 10 s | `docs/standalone/设计.md`:109 |
| 8 | 人眼适应的状态 | 曝光是有状态的：`_eyeEv` 朝 `_eyeTargetEv` 走，带死区（施密特触发）、慢段和快段，**按真实时间 `Time.unscaledDeltaTime`**（上限 0.5 s）推进；测光是 `AsyncGPUReadback`，读数晚几帧。单场景载入时重置（`_autoEv = 1`、`_eyeReady = false`、白平衡归 1、场景灯光倍率重测）；相机跳变（位移 > 1.5 m 或转角 > 45°）、换地图后有"立即对准"。bot 的 `holdeye=1`（`_KKSU_EyeHold`）可以把曝光钉住 | RBP:13101–13172、12311–12330、1626–1642、5683 起 |
| 9 | 场景灯光倍率的校准 | 白天室内按画面校准（每轮 ×16 以内，最多 6 轮），在场景载入后 4 s 开始；校准没走完时拍的图亮度不同 | `ARCHITECTURE.md`:57–58；RBP:1641 |
| 10 | 光追的时间累积 | 灯光可见性约 9 帧；代码默认：ReSTIR GI 保留 8 帧、ReSTIR DI 20 帧、粗糙反射 24 帧（镜面最多 2 帧）；换地图 / 时段时 `RTB_ResetLightHistory`；桥重启（单场景载入、大批网格销毁、设备丢失）后全部从头 | `ARCHITECTURE.md`:33；RBP:582、601、1190、2251–2286、5684 |
| 11 | 采样的种子 | 光线的旋转 / 抖动用原生端的 `aoFrame`（**桥启动以来追踪过的帧数**，不是 `Time.frameCount`），每追踪一帧 +1；所以同一机位在"桥第 N 帧"拍和"第 N+k 帧"拍的噪点相位不同，只有累积够了才一致 | CPP:1085、5447、6152；`native/RtShaders.hlsl`:139、963、1059 |
| 12 | `Time.frameCount` 的依赖 | 远处角色隔帧重摆姿势（`(frameCount + 实例号) % every`）；每帧轮换第一个烘焙的角色（`frameCount % 人数`）；间接光"隔帧发新光线"（默认开）；超分的抖动相位是自己的计数器 | RBP:3761、3778–3779、1832；SR:377 |
| 13 | 着色器时间 `_Time.y` | 水波纹、水下焦散、恋活道具的贴图动画；云的漂移用 `Time.unscaledDeltaTime` 累加 | 5.3；RBP:13389 |
| 14 | 每秒 / 每 0.5 s 的轮询 | 人物材质扫描每秒一轮（每帧 3 ms 切片，多人时一轮跨很多帧）；图像效果接管每 0.5 s；Graphics Port AO 每 0.5 s；叠加层名单每秒；房间其余部分"房间变了或每 10 s"。场景刚出现的头一两秒画面是混合状态 | US:398–436；RBP:13176–13178、13762、11730；ScanRoom 注释 |
| 15 | 接管落定 | `_KKSU_LastTakeover` 记最后一次有材质被换的时间，bot 等它静下来再拍 | US:594–595；RBP:6530 |
| 16 | 房间扫描里出现人物着色器的网格（瞬态，**推断**） | 刚进图时一批带人物着色器的网格出现在房间名单里，部分材质被换成房间着色器，之后从名单消失（3.3 的 HotelOutside / HotelLobby 行）。它们是什么没查 | 3.3 |
| 17 | 游戏把关掉的效果重新打开 | 换地图后 `AmplifyColorEffect` 等回来，mod 最多 0.5 s 后再关；`CameraEffectorConfig` 的四个开关已按住，其它的没有 | 1.4 |
| 18 | Material Editor 的时序 | ME 在角色加载后才应用卡里的修改，第一次加载更慢；mod 先接管再被 ME 换着色器时要清理带进来的默认值（`_EmissionIntensity = 1` 那类） | `COMPAT.md`:32–37；US:602–610 |
| 19 | 灯的锁存 | 主游戏里灯"按第一次亮起时的样子"锁住、跟随相机的灯钉在第一次见到的位置——**结果依赖第一次看到这盏灯时的相机和状态** | RBP:4399–4409、5380–5416 |
| 20 | 主光选择和太阳移动 | 主光每秒重选一次；太阳方向按时段的最高仰角移动（证据局：早 25°、昼 90°、晚 10°） | RBP:2319、343–372 |
| 21 | 第 8 步命令缓冲的先后 | 同一事件的缓冲按添加顺序跑，液体表面缓冲的添加时机不固定 | 1.2 末 |
| 22 | 第一次测量的缓存 | `Leftovers` 的加色 / 受光 / 颜色幂次按**着色器**缓存第一次的测量结果；透明度实测按贴图缓存；"材质千差万别时第一个材质定案"被记为已知问题 | `Leftovers.cs`:58–124、870–923；`通用性审查_20261112.md`:58 |
| 23 | 垂直同步和 CPU 负载 | 影响同样秒数里的帧数（见 #6）；旁边有着色器构建时结果不同 | `BotSettle.cs`:1–4 |
| 24 | 收敛静帧 | 开着时时间停住、曝光锁住、超分让开、每帧亚像素偏移和镜头采样（Halton 2 / 3 / 5 / 7），默认 256 帧（RBP:907）；这是 mod 自己提供的"可重复"出图方式 | RBP:11276–11330、`UpdateStill`；`docs/release/无噪点渲染模式.md` |
| 25 | 胶片曲线里的抖色 | 8 位三角抖色是固定图案（不随时间变），不构成差异 | `Room/CameraTonemap.shader`:77 |
| 26 | 卡片贴图 BC7 | 有损（PSNR 50.5 dB）；开关一变画面就不同 | `Perf/CardTextureCompression.cs` |
| 27 | Studio 的换场景残留 | "星空单独载入画不出、前面载过别的场景时才出现（换场景状态残留）" | `通用性审查_20261112.md`:53；`测光_矩阵与曲线.md`:283 |
| 28 | 失焦 | GraphicsSettings 插件在失焦时改 MSAA（见第 6 节） | `TODO.md`:536 |

---

## 没查到

1. **任务里提到的"接管普查表（场景号 t12 / t13）"**：在这个工作树的 `docs/`、`COMPAT.md`、`TODO.md` 里没有找到带 t12 / t13 的接管表。
   找到的只有 `docs/release/通用性审查_20261112.md` 里按场景号（t2、t4、t5、t7、t9、t10、t15）写的 Studio 观感记录。可能在别的检出里（按要求没有去读）。
2. **每个场景"留下的材质个数"的完整分布**：日志对留下的着色器每种只记一次，个数只有 `Left on Unity's shading: N materials` 这一行（且只在比例变化时记）。
   要得到"每种着色器留下多少个材质"，需要开 `[Debug] Highlight what is not taken over`（它会按着色器记数量）或加一条 bot 导出命令，现有局里没有。
3. **PPv2 里实际还在跑哪些效果**（Graphics Port 的调色、色差、颗粒等）：日志只记 mod 压掉的 6 种，没有记剩下的体积内容。
4. **游戏剩下的图像效果在 `OnRenderImage` 链里的确切先后**：`Camera effects on …` 那一行是按名字排序的，不是组件顺序；bot 的 `scripts:` 清单看起来是组件顺序，但没有核对。
5. **`Obi.ObiFluidRenderer`、Graphics Port 的 SSS / SEGI 等各自挂在哪个相机事件上**：没有读它们的 IL（属于另一位读游戏 IL 的调研）。
6. **Studio 原生 8× MSAA 下深度拷贝为什么两种来源都判不可用**（`Neither depth source gives usable depth`）：只看到了日志，没有查原因；
   也没有核对这之后那一局的光追阴影是否真的缺失。
7. **`LightEvent.AfterScreenspaceMask` 在主光 `shadows None` 时是否触发**：按 Unity 的行为推断不触发，没有在日志里找到直接证据。
8. **MSAA 解析相对 `AfterForwardAlpha` 的确切位置**：从"房间遮蔽目标 8 采样"和"`OnRenderImage` 的 source 已解析"两条推出解析在两者之间，没有引擎侧的直接证据。
9. **恋活自己的着色器全局量（ramp、线条、环境阴影等）由游戏的哪段代码设**：`managed/` 里没有设它们的代码，属于游戏 IL 那一半。
10. **`KKSUnified/MainItemAlphaPlus` 出现在 Studio 局 `Leftovers` 登记行里的原因**（接管过的材质又被登记为留下）：没有查。
11. **`Koikano/sub_texture_subblendcutout` 是什么物件**（每张室外地图都留下 1–2 个）：没有查它挂在哪个渲染器上。
12. **20261113_050420_shadercensus（15 段的完整 zipmod 着色器普查）的汇总**：目录里只有 `progress.json` 和各段文件，没有 `census.md`，没有自己去汇总。
13. **代码默认配置下（`Shadow mode = Mixed`、`Rendering style = Anime`）的运行证据**：选的三局都是测试副本的配置（`RayTracedOnly`、`Photoreal`），没有找默认配置的局。
14. **主游戏进图时那批"带人物着色器、却不在任何 `ChaControl` 下"的网格是什么**（3.3、第 7 节 #16）：只从房间名单的前后差看到，没有查它们的来源，
    也没有核对被换成房间着色器的那部分材质后来有没有换回去。
15. **路线局各张地图的名字和日志行的对应**：`Room lighting: … shaders:` 行本身不带地图名，表里的地图名是按日志先后和物件名对上的。
