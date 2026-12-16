# KKS 自身的渲染管线（IL 与数据文件调研）

调研对象：`<测试副本>`（Koikatsu Sunshine，Unity 2019.4.9f1，Mono，D3D11，内置管线）。
只读调研，没有运行游戏、没有构建。本文只写 KKS 自己做了什么；光追 mod 接管的部分由另一份调研负责。

## 0. 方法与可信度

| 来源 | 工具 | 本文中的标记 |
|---|---|---|
| `KoikatsuSunshine_Data\Managed\Assembly-CSharp.dll`（主程序）、`CharaStudio_Data\Managed\Assembly-CSharp.dll`（Studio）、`Assembly-CSharp-firstpass.dll` 等 | `tools\standalone\ildump.ps1` 的临时扩展副本（多打印 `ldc.*` 常数、`ldfld/stfld` 字段、完整指令） | 不加标记＝直接读到的 IL（调用目标、字符串、常数、字段名） |
| `KoikatsuSunshine_Data\globalgamemanagers`、`globalgamemanagers.assets`、`level0..16`；`CharaStudio_Data` 同名文件 | 自写的只读解析脚本：读 SerializedFile v21 的对象表，再按 Unity 2019.4 的序列化布局手工解出 Camera / Light / GameObject / MonoBehaviour / MonoScript / QualitySettings / RenderSettings / TagManager | **解码**。类型树被剥离，布局是手工对上的；校验依据：Camera 对象 148 字节且解出 `sensor=(36,24)`、`focal=50`；QualitySettings 每级 132 字节恰好对齐；Light 264 字节恰好对齐。字段含义如有偏差只可能出在个别字段，不会整体错位 |
| `boot.config`、`UserData\setup.xml`、`UserData\config\system.xml` | 直接读 | 不加标记 |
| 从上面两类事实推出、但没有直接读到的结论 | — | **推断** |

没有读的东西：`abdata` 下的资源包（地图场景、`camera/action.unity3d`、角色预制体等）。所以"地图里摆了哪些灯、SunLightInfo 每个时段的具体数值、相机预制体上各效果的参数值"都不在本文内，见第 10 节。

枚举值对照（Unity）：`CameraClearFlags` 1=Skybox 2=SolidColor 3=Depth 4=Nothing；`RenderingPath` −1=UsePlayerSettings 1=Forward；`LightShadows` 0=None 1=Hard 2=Soft；`FogMode` 1=Linear 2=Exponential 3=ExponentialSquared；`DepthTextureMode` 1=Depth 2=DepthNormals。

---

## 1. 相机

### 1.0 层表（解码自两个 `globalgamemanagers` 的 TagManager，主程序与 Studio 完全相同）

| 层号 | 名字 | 层号 | 名字 |
|---|---|---|---|
| 0 | Default | 17 | Action/Area |
| 1 | TransparentFX | 18 | Action/Notice |
| 2 | Ignore Raycast | 19 | Action/EventArea |
| 4 | Water | 20 | Action/ActionPoint |
| 5 | UI | 21 | Action/EventCamera |
| 8 | PostProcessing | 22 | Action/MiniMap |
| 9 | Config | 23 | HScene/MoveAxis |
| 10 | **Chara** | 24 | HScene/MetaballA |
| 11 | **Map** | 25 | HScene/MetaballB |
| 12 | CameraCollision | 26 | HScene/ScreenCamera |
| 13 | Action/Chara | 27 | Studio/Col |
| 14 | Action/Gate | 28 | Studio/Select |
| 16 | SEMesh | 29 | Studio/Camera |
| 3、6、7、15、31 | 空 | 30 | Studio/Route |

注意：代码里引用的层名 `"MapNoShadow"`、`"CameraMap"`、`"H"`、`"EstheticScene"`、`"Spline"`、`"Line"`、`"Persp"/"Top"/"Front"/"Side"`、`"SpriteTop"`、`"SaveFrame"` **不在层表里**（`grep -a` 在 `globalgamemanagers` 中计数为 0）。`LayerMask.NameToLayer` 对它们返回 −1，`LayerMask.GetMask` 忽略它们。所以 `GetMask("Map","MapNoShadow")` 实际只等于 Map 层（推断：`MapNoShadow` 是前作留下的名字）。其中一部分字符串其实是物体名而不是层名（如 `"CameraMap"` 是 H 相机下的子相机物体名，见 1.3）。

### 1.1 代码里出现的全部层名字符串（`LayerMask::NameToLayer / GetMask / LayerToName` 的调用者）

| 方法 | 字符串 | 用途 |
|---|---|---|
| `Studio.CameraControl::get_mapLayer` | "Map","MapNoShadow" | 缓存到 `m_MapLayer`（初值 −1） |
| `Studio.CameraControl::ReflectOption` | "Studio/Col","Studio/Select","Studio/Route" | **设置 `m_SubCamera.cullingMask`**：`workInfo.visibleAxis` 为真时加 Select（`optionSystem.selectedState==0` 时再加 Col），Route 恒加 |
| `Studio.AddObjectLight::Load` | "Map","MapNoShadow","Chara" | Studio 灯光的 `Light.cullingMask`：按 `Info/LightLoadInfo/Target`（All=0, Chara=1, Map=2）做异或：一支去掉 Map 位，另一支去掉 Chara 位 |
| `Studio.GameScreenShot::CreatePngScreen` | "Studio/Camera" | 截图时改相机 `cullingMask`（去掉 Studio/Camera 层，推断） |
| `Studio.GuideObject::SetMode`、`Studio.OCIItem/OCIChar/OCIRoutePoint::OnSelect` | "Studio/Select","Studio/Col" | 改操作轴物体的层 |
| `Studio.OCIRoute::UpdateLine`、`Studio.OCIRoutePoint::UpdateLine` | "Studio/Route","Studio/Camera"（另有 "Spline","Line" 是物体名） | 路线线条的层 |
| `HScene/<ResultTalk>d__27::MoveNext` | "Chara"（"CameraMap"、"H" 分别是物体名和场景名） | H 结束对话：`Camera.main.clearFlags = 3(Depth)`，`cullingMask` 只留 Chara 位（`1 << NameToLayer("Chara")`，IL 中有常数 31 做移位掩码），启用子物体 `"CameraMap"` 上的 Camera，`CameraEffectorConfig::SetFog(false)` |
| `EstheticScene/<ResultTalk>d__9::MoveNext` | 同上（场景名 "EstheticScene"） | 同上 |
| `TalkScene/<Setup>d__243::MoveNext` | "Chara" | 对话场景：见 1.5 |
| `TalkScene::SetCharaTagLayer` | "Chara" | 给胸部碰撞体设 tag/层 |
| `HSceneProc::LoadCharaTagLayer`、`HTest::LoadCharaTagLayer` | 层名来自资源 `ChangeTagLayerData`（列表 "h_bone_tag_layer"） | 给角色骨骼子物体改 tag 和 layer，并启用其 Collider |
| `LuxWater.LuxWater_PlanarReflection::*`、`UnityStandardAssets.Water.PlanarReflection::*` | "Water" | 反射相机剔除 Water 层 |
| `Funly.SkyStudio.BaseSpriteInstancedRenderer::RenderAllSprites` | "TransparentFX" | 天空粒子画在该层 |
| `DebugCharaWindow.DebugChaControl::CreateCamera` | "Chara","Map"（其余是物体名） | 调试相机 |
| `SaveFrameAssist::CreateSaveFrameToHierarchy` | "UI"（其余是物体名） | 存档画框相机 |
| `PlayerHitIconChange::Start`、`PlayerActionPoint/<Start>d__20` | "Action/ActionPoint" | 射线检测 |
| `Obi.ObiCharacter::Start` | "Default","Ignore Raycast" | 第三方 |
| `MirrorReflection::OnWillRenderObject` | 无字符串，常数 −17 | `cullingMask = ~(1<<4) & m_ReflectLayers`（去掉 Water 层） |

### 1.2 主游戏地图模式（`ActionScene`，场景 `Action.unity` = `level6`）

**主相机由场景文件摆好，不是代码创建的**。解码 `level6`：

| 物体路径 | tag | 层 | enabled | clear | fov | near/far | depth | 路径 | HDR | MSAA | cullingMask | 组件（按物体上的顺序） |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| `ActionScene/ActionCamera` | MainCamera(5) | PostProcessing | 1 | 1 Skybox | 45 | 0.01 / 1000 | 0 | 1 Forward | 1 | 1 | `0x03004C10` = Water, Chara, Map, Action/Gate, HScene/MetaballA, HScene/MetaballB | Transform, Camera, **PostProcessLayer**, **PostProcessVolume**, FlareLayer, **GlobalFog**, **AmplifyOcclusionEffect**, **BloomAndFlares**, **AmplifyColorEffect**, **SunShafts**, **VignetteAndChromaticAberration**, **DepthOfField**, Blur(禁用), **CrossFade**, SepiaTone(禁用), CameraEffector, CameraEffectorConfig, CorrectLightAngle, CinemachineBrain |
| `ActionScene/ActionCamera/ColorEffectMaskCamera` | — | PostProcessing | 0 | 2 纯色黑 | 23 | 0.01 / 10000 | 0 | −1 | 1 | 1 | 同主相机 | Camera(禁用), MonoTone, CameraEffectorColorMask(禁用) |
| `ActionScene/ActionCamera/Directional Light` | — | PostProcessing | 1 | — | — | — | — | — | — | — | Light.cullingMask = `0x400` = **只照 Chara 层** | Light：平行光，白，强度 1，软阴影，strength 1，bias 0.01，normalBias 0.5，nearPlane 0.1，分辨率取质量设置 |
| `ActionScene/ActionCamera/DofTarget` | — | — | — | — | — | — | — | — | — | — | — | 只有 Transform（`CameraEffector._dofTarget`） |
| `ActionScene/TwoShot/TwoShotCamera`（物体未激活） | MainCamera | PostProcessing | 1 | 1 | 45 | 0.01/1000 | 0 | 1 | 1 | 1 | 同主相机 | 与 ActionCamera 同一条效果链，少 CinemachineBrain；自带同样的子灯和 ColorEffectMaskCamera |
| `ActionScene/UI/Minimap/MinimapCamera` | — | Default | 1 | 2 | 正交 size 18 | 0.01/200 | 0 | 1 | 0 | 0 | Action/MiniMap | Camera（渲染到贴图）, MiniMapDepthTexture |
| `ActionScene/UI/InformationCanvas/EffectCamera` | — | Default | 1 | 3 Depth | 正交 | 0.3/1000 | 5 | −1 | 1 | 1 | PostProcessing | 画 UI 特效层 |
| `ActionScene/UI/Communication/Camera Map` | — | Default | 0 | 2 | 23 | 0.3/10000 | −1 | −1 | 1 | 1 | Water, Map, MetaballA/B | 推断：对话时把地图画成背景贴图用（见 1.5） |
| `ActionScene/UI/Communication/Canvas_BackGround/Camera_BackGround` | — | Default | 1 | 2 | 正交 | −10/500 | −0.5 | 1 | 0 | 0 | UI | 背景图画布相机 |
| `ActionScene/ADVScene/BasePosition/Cameras/BackCamera`（ADVScene 未激活） | — | Default | 0 | 2 | 23 | 0.3/1000 | −1 | 1 | 0 | 0 | Nothing | ADV 备用机位 |
| `ActionScene/ADVScene/Canvas_BackGround/Camera_BackGround` | — | Default | 0 | 4 Nothing | 正交 | −10/20 | −0.1 | 1 | 0 | 0 | UI | ADV 背景图 |

同场景根物体 `ActionScene` 上的脚本：`GameScreenShot, ActionScene, ActionGame.ActionMap, ActionGame.Cycle, ActionGame.ActionControl, ShortcutKey, FootStepSEDefault, Manager.PlayerAction`；`ActionScene/CameraSystem` 上是 `StrayTech.CameraSystem, StrayTech.CameraCollision, ActionGame.CameraStateDefinitionChange`；`ActionScene/CameraTarget` 上是 `StrayTech.SmoothDampFollowTargetPublices`。

场景自带的 RenderSettings（地图加载前的底值，解码）：fog=0，fogMode=3，density 0.01，start 0，end 300；环境光 Flat 模式 (0.2,0.2,0.2)。

谁在驱动这台相机（IL）：

| 事项 | 证据 |
|---|---|
| `ActionScene.nowCamera`（Camera 字段，序列化引用）；`ActionScene::get_cameraTransform` 取 `nowCamera.transform` 并缓存 | 字段表、`get_cameraTransform` IL |
| `Manager.Game::get_nowCamera`：每次取 `Camera.main`，变了就置 `isCameraChanged`；`Manager.Game::get_cameraEffector`：对当前主相机 `GetComponent<CameraEffector>` | 两个 getter 的 IL |
| 相机位姿由 `StrayTech.CameraSystem` 管：`Awake` 用 `GameObject.FindGameObjectWithTag("MainCamera")` 取相机，给它 `AddOrGetComponent<CrossfadePostProcess>` 并禁用，建一张 `Screen.width × Screen.height` 的 RenderTexture 供机位切换的交叉淡化用（`HandleCrossfadeTransition` 里 `Camera.set_targetTexture` + `Camera.Render`） | `StrayTech.CameraSystem::Awake / HandleCrossfadeTransition` |
| 第一/第三人称切换：`ActionGame.CameraStateDefinitionChange`（字段 `TPS`、`FPS` 两个 `CameraStateDefinition`；`CameraMode` TPS=0, FPS=1, Other=2）；`ModeChange` 里 `RegisterCameraState`，并改玩家 `ChaInfo.visibleAll` 后立刻 `ChaControl::LateUpdateForce`；`UpdateVisible` 按相机到玩家的距离（`_visibleCharaDistance`）隐藏玩家和手持物 Renderer；`UpdateVisibleNPC` 同理（`_visibleNPCDistance`） | 该类各方法 |
| 换图后：`ActionMap::OnLoad → ChangeCameraMapState`（地图 28、30 以及 `Config.ActData.ToiletTPS` 参与机位选择） | `ActionMap::ChangeCameraMapState`（常数 28、30） |
| FOV：`ActionGame.Cycle/<MyHouse|WakeUp|EventADVStart>`、`ActionScene/ADVParam::Init`、`Manager.PlayerAction/ADVParam::Init`、`StrayTech.CameraSystem::ChangeCameraFOV`、`StrayTech.ThirdPersonActionCamera::set_fieldOfView`、`Photo::Update` 会写 `fieldOfView` | `Camera::set_fieldOfView` 调用者表（2.6） |
| 清屏方式：`ActionMap::SetCameraClearFlags(camera, isSky)` → `isSky ? 1(Skybox) : 3(Depth)`；`isSky` 来自地图表 `MapInfo/Param.isSky`；在 `ActionMap::Reserve`（换图后）对 `Camera.main` 调用 | `SetCameraClearFlags` IL、`ActionMap::Reserve` |
| ADV 背景图：`ADV.Commands.Base.BackGroundLoad/Release::Do` 调 `ActionMap::CameraColorMask` 与 `SetCameraClearFlags` | 调用者表 |
| 相机附带灯：`CorrectLightAngle`（见 1.6） | — |

### 1.3 H 场景（`HProc.unity` = `level8`；`H.unity` = `level7` 只有 8 个对象，是壳）

| 物体路径 | tag | 层 | enabled | clear | fov | near/far | depth | 路径 | HDR | MSAA | 其他 | cullingMask | 组件 |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| `CameraBase/Camera` | MainCamera | HScene/ScreenCamera | 1 | 1 Skybox | 23 | 0.01/1000 | 0 | −1 | 1 | 1 | **forceIntoRT=1** | `0x07000D11` = Default, Water, PostProcessing, Chara, Map, MetaballA, MetaballB, HScene/ScreenCamera | Transform, Camera, FlareLayer, **CameraControl_Ver2**, GlobalFog, AmplifyOcclusionEffect, BloomAndFlares, AmplifyColorEffect, SunShafts, VignetteAndChromaticAberration, DepthOfField, Blur(禁用), CrossFade, SepiaTone(禁用), CameraEffector, CameraEffectorConfig, PhysicsRaycaster(禁用), **Obi.ObiFluidRenderer** |
| `CameraBase/Camera/Directional Light` | — | HScene/ScreenCamera | 1 | | | | | | | | | Light.cullingMask = `0x400` 只照 Chara | Light：与 Action 相机下那盏完全相同的参数。就是 `HSceneProc.lightCamera` |
| `CameraBase/Camera/CameraMap` | — | HScene/ScreenCamera | 0 | 1 | 23 | 0.01/10000 | −1 | −1 | 1 | 1 | | Water, Map, MetaballA/B | Camera(禁用), FlareLayer(禁用)。H 结束对话时被启用 |
| `CameraBase/Camera/ColorEffectMaskCamera` | — | Default | 0 | 2 黑 | 23 | 0.01/10000 | 0 | −1 | 1 | 1 | | 同 Action 的遮罩相机 | Camera(禁用), MonoTone, CameraEffectorColorMask(禁用) |
| `CameraBase/Camera/MoveAxisCamera` | — | HScene/ScreenCamera | 1 | 3 Depth | 23 | 0.01/1000 | 0.5 | −1 | 1 | 1 | | HScene/MoveAxis | Camera, PhysicsRaycaster（位置调整轴） |
| `Canvas/Camera` | — | UI | 1 | 3 Depth | 正交 | −10/10 | 1 | −1 | 0 | 0 | | UI | UI 相机 |

根物体 `HSceneProc` 上：`HSceneProc, HFlag, GameScreenShot`。场景自带 RenderSettings：fog=0，环境光 Skybox 模式 (0.212,0.227,0.259)/(0.114,0.125,0.133)/(0.047,0.043,0.035)（Unity 默认值）。

与 Action 相机链的差别：H 相机**没有 PostProcessLayer / PostProcessVolume / CorrectLightAngle / CinemachineBrain**，多了 `CameraControl_Ver2` 和 `ObiFluidRenderer`，`renderingPath=-1`，`forceIntoRT=1`，剔除掩码多了 Default、PostProcessing、HScene/ScreenCamera 三层、少了 Action/Gate。

相机控制（IL）：

| 事项 | 证据 |
|---|---|
| `HFlag.ctrlCamera`（`CameraControl_Ver2`）；`HSceneProc.trsMainCam`、`HSceneProc.lightCamera`（Light）、`HSceneProc.dof`（DepthOfField，`Start` 里 `GetComponent<DepthOfField>`）、`dofFocalTrs`、`crossfade` | 字段表、`HSceneProc/<Start>d__152::MoveNext` |
| `BaseCameraControl_Ver2::.ctor` 默认：xRotSpeed/yRotSpeed/zoomSpeed=5，moveSpeed=0.05，noneTargetDir=5，rateSpeedMin=0.5，rateSpeedMax=2，limitPos=2，limitDir=10，limitFov=100，limitRotX/Y=360，`CamDat.Fov=23`、`CamReset.Fov=23` | 常数序列 |
| `BaseCameraControl_Ver2::Start`：`thisCmaera = GetComponent<Camera>()`，`fieldOfView = CamDat.Fov`；`LateUpdate`：输入处理后 `CameraUpdate`（由 `CamDat` 的 Pos/Rot/Dir 算相机位姿，并更新 `viewCollider` 胶囊的 height/center） | 两方法 |
| `CameraControl_Ver2::Start`：找子物体 `"CameraTarget"`（注视点标记，`targetRender`），给相机物体 `AddComponent<CapsuleCollider>`（trigger）+ `AddComponent<Rigidbody>`（kinematic、无重力）——用于"相机穿墙隐藏地图物件" | `CameraControl_Ver2::Start` |
| `CameraControl_Ver2::LateUpdate`：场景加载/叠加场景时不动；`targetTex` 贴到注视点并 `LookAt` 相机；`targetRender.enabled` 由是否在操作和 `isConfigTargetTex` 决定；最后 `VanishProc` | 同名方法 |
| 遮挡隐藏（Vanish）：`LoadVanishData` 读 `HCameraVanishData`（列表名形如 `"map_col_"+地图号`，路径 `"h/list/"`），`OnTriggerEnter/Stay` 记录碰到的碰撞体，`VanishProc/VisibleFroceVanish` 对 `VisibleObject.listObj` 做 `SetActive`，门单独处理（`VanishDoorVisible` 对门的 Renderer `set_enabled` 并播动画），另有 `"gate_close_col"/"gate_open_col"` | 这些方法 |
| 机位数据：`CameraDataLoad/CameraDataLoadBinary/CameraResetDataLoad` 读文本/二进制机位并写 `fieldOfView` | 同名方法 |
| `HSceneProc::SetConfig`（`Update` 每帧首先调用）：`thisCmaera.clearFlags`、`backgroundColor`（来自 `Config.HData`，对应 `Map`、`BackColor`），`ctrlCamera.ConfigVanish`（对应 `HData.Shield`，推断），`ctrlCamera.isConfigTargetTex = Config.EtcData.Look`（推断字段对应），地图根物体 `mapRoot.SetActive(HData.Map)`（`<SetConfig>b__0`：变化时还清 Vanish 状态并 `AllDoorOpenCloseWithMap`） | `HSceneProc::SetConfig`、`HSceneProc/<>c__DisplayClass183_0::<SetConfig>b__0` |
| 接吻机位：`HandCtrl::KissCameraDataLoad(Simple)` 读文本机位 | 同名方法 |
| H 结束：见 1.1 表 `HScene/<ResultTalk>`；`HScene.cameras`（List）字段 | — |

### 1.4 Studio（`Studio.unity` = Studio 的 `level2`）

| 物体路径 | tag | enabled | clear | fov | near/far | depth | 路径 | HDR | MSAA | cullingMask | 组件 |
|---|---|---|---|---|---|---|---|---|---|---|---|
| `StudioScene/Camera/Main Camera` | MainCamera | 1 | 2 纯色 | 23 | **0.06**/1000 | **−1** | 1 Forward | 1 | 1 | `0x20000C10` = Water, Chara, Map, Studio/Camera | Transform, Camera, FlareLayer, GlobalFog, AmplifyOcclusionEffect, BloomAndFlares, AmplifyColorEffect, SunShafts, VignetteAndChromaticAberration, DepthOfField(**禁用**), Blur(禁用), CrossFade, SepiaTone(禁用), CorrectLightAngle(**禁用**), **Studio.CameraControl** |
| `StudioScene/Camera/Main Camera/Camera`（`Studio.CameraControl.m_SubCamera`） | — | 1 | 3 Depth | 23 | 0.06/1000 | 0 | 1 | **0** | 1 | Studio/Col, Studio/Select, Studio/Route | Camera, PhysicsRaycaster, Studio.DrawLightLine, Studio.BoneLineCtrl, Studio.DrawTextBoxLine（三者都用 `OnPostRender` 画线） |
| `StudioScene/Camera/Camera UI` | — | 0 | 4 | 60 | 0.3/1000 | 1 | 1 | 0 | 0 | UI | Camera(禁用) |
| `StudioScene/SkySystemController/Weather/DepthCamera` | — | 0 | 2 | 正交 size 20 | 0.1/20 | 1 | 1 | 0 | 0 | 除 TransparentFX、Ignore Raycast、UI、PostProcessing、Config、Chara、Map 外全部 | Camera(禁用), Funly.SkyStudio.WeatherDepthCamera, FollowCamera |
| `StudioScene/Light Chara/Directional Chara` | | 1 | | | | | | | | Light.cullingMask = `0x400` 只照 Chara | Light：平行光，白，强度 1，软阴影，**strength 0.8**，bias 0.01，**normalBias 0.8**，nearPlane 0.1 |
| `StudioScene/SkySystemController/Sun/Light`、`.../Moon/Light` | | 0 | | | | | | | | | Sky Studio 的日/月灯，Light 组件禁用，无阴影 |

Studio 场景自带 RenderSettings：fog=0；环境光 Skybox 模式，三色 (0.318,0.340,0.389)/(0.171,0.188,0.199)/(0.071,0.065,0.053)，`ambientIntensity=1.5`。

与游戏相机的差别：Studio 主相机没有 `CameraEffector`/`CameraEffectorConfig`（效果开关由 `Studio.SystemButtonCtrl` 直接管），没有 PPv2，`depth=-1`，纯色清屏，near=0.06；操作轴由 depth 0 的子相机画在上面（不带 HDR）。

IL：

| 事项 | 证据 |
|---|---|
| `Studio.Studio.m_CameraCtrl`（`Studio.CameraControl`）、`m_SystemButtonCtrl`、`m_CameraLightCtrl`；`Studio.CameraControl` 字段 `mainCmaera`（`Awake` 里 `GetComponent<Camera>()`）、`m_SubCamera`、`m_MapLayer` | 字段表、`Studio.CameraControl::Awake` |
| `.ctor` 默认：xRotSpeed/yRotSpeed/zoomSpeed=5，moveSpeed=0.05，keyboardMoveSpeed=1，noneTargetDir=5，limitPos=2，limitDir=10，**limitFov=40**，rateAddSpeed=1，`m_ConfigVanish=true`，`cameraData.parse=23`（即 FOV） | 常数序列 |
| `set_fieldOfView`：同时写 `mainCmaera.fieldOfView` 和 `subCamera.fieldOfView` | 同名方法 |
| `ReflectOption`：从 `Studio.optionSystem` 取速度，并设置 `m_SubCamera.cullingMask`（见 1.1） | IL 全文 |
| `Studio.GuideViewCtrl::OnClick` 也写 `Camera.cullingMask`（操作轴显示开关） | 调用者表 |
| `LateUpdate`：与 `CameraControl_Ver2` 同构（注视点贴图、Vanish）；`LoadVanish/LoadVanishData/VanishProc` 同样存在 | 方法表 |
| 背景色：`StudioScene/<Start>d__39::MoveNext` 里 `Camera.main.backgroundColor = Config.EstData.…`（读到的是 `Manager.Config::get_EstData` 后接 `set_backgroundColor`；具体字段推断为 `BackColor`）；`Studio.ConfigCtrl::OnValueChangeColor` 也写 | 两处 |
| 清屏：`Studio.Map::Reserve`（地图场景激活时）：`地图没有 MapSkyInfo 且 sceneInfo.skyInfo.Enable 为假 → 2(SolidColor)，否则 1(Skybox)`；`Studio.SystemButtonCtrl/SkyInfo::Apply`（地图没有 MapSkyInfo 时才生效）：`Enable ? 1 : 2`，并 `SetPattern`（加载 `SkyProfile` 赋给 `TimeOfDayController.skyProfile`） | 两处 IL 全文 |
| 多机位：`Studio.Studio::AddCamera / ChangeCamera / DeleteCamera`、`OCICamera`、`CameraSelector`；`SceneInfo.cameraSaveData` 与 `cameraData[10]` | 方法表、`SceneInfo::Init`（常数 10） |
| 角色灯：`Studio.CameraLightCtrl/LightCalc::Reflect`：`light.color/intensity = sceneInfo.charaLight.*`，`transRoot.localRotation = Euler(rot[0], rot[1], 0)`，`light.shadows = shadow ? 2(Soft) : 0`。`transRoot` 只在 `Reflect` 被读，没有别的代码动它；场景里 `Light Chara` 挂在 `StudioScene` 根下而不是相机下 | `Reflect` IL 全文、`FieldUsers transRoot`、场景解码 |
| 角色灯默认值 `LightInfo::Init`：白色、intensity 1、rot=(0,0)、shadow=true；强度输入范围 0.1–2，角度 0–359 | 常数序列、`OnEndEditIntensity/OnEndEditAxis` |

> 关于"Studio 角色灯是否跟着相机转"：IL 和场景层级都没有显示它跟随相机（根物体无脚本、不是相机子物体、只有 `Reflect` 写它的局部旋转）。**推断：Studio 的角色灯方向固定在世界坐标**。这与游戏内 H/Action 的"灯是相机子物体"不同，建议用一次实拍核对。

### 1.5 对话 / ADV / 其他模式的相机

| 模式 | 相机来源与处理 | 证据 |
|---|---|---|
| ADV（`ADV.ADVScene::Init`） | `TextScenario.AdvCamera = Camera.main`；另从资源包 `"camera/action.unity3d"` 取 `"ActionCamera"`，再取其上的 Camera；物体名 `"FrontCamera"`；`cameraEffector = Manager.Game.cameraEffector`；备份并 `CameraEffectorConfig::SetDOF`；取相机上的 `CorrectLightAngle` 并设 `condition`；用到 `Blur.blurSpread/iterations` | `ADV.ADVScene::Init` |
| 对话（`TalkScene/<Setup>d__243`） | `nowCamera = Camera.main`；加载 `"camera/action.unity3d"`/`"ActionCamera"`；新建 RenderTexture（深度 24），`antiAliasing = 8`，作为 `renderTextureMap` 赋给某相机的 `targetTexture`（推断：场景里的 `Communication/Camera Map`，用来把地图画成对话背景）；备份并改 `clearFlags`；`cullingMask` 与 `1<<NameToLayer("Chara")` 做位运算；拷贝 `fieldOfView`；`CameraEffectorConfig::SetDOF/SetFog`；`GetComponent<CrossFade>` | 同名状态机（常数 24、8、31） |
| 双人照（`TwoShot`） | 加载 `"camera/twoshoot.unity3d"`；`TwoShot/<Proc>d__64` 调 `ActionMap::SetCameraClearFlags`、`SetCycleToSunLight`、`CameraEffectorConfig::SetDOF/SetFog` | 字符串、调用者表 |
| 角色编辑（`CustomScene.unity` = `level3`） | 未解码该关卡相机；IL：`ChaCustom.CustomControl/<Start>d__74` 用 tag `"MainCamera"`；`ChangeMainCameraRect/ChangeCapCameraRect` 写 `rect`；`ChaCustom.CvsDrawCtrl` 写 `backgroundColor`；`ChaCustom.CustomRender::OnRenderImage`；`ChaCustom.CustomCapture::CreatePng` 做 `allowHDR/rect/targetTexture` + `Camera.Render` | 调用者表 |
| 按摩（`EstheticProc.unity` = `level13`） | `CameraBase/Camera` 与 H 相机同配置，控制器换成 `Esthetic.EstheticCamera`；另有 `EffectCanvas/Camera`（PostProcessing 层，depth 0.5） | 场景解码 |
| 开场（`OpeningScene.unity` = `level14`） | 自带一台与 Action 相同的 `ActionCamera`（含 PPv2 与同一效果链） | 场景解码 |

### 1.6 相机附带的灯：`CorrectLightAngle`

字段：`dlight`（Light）、`correctRX=5`、`correctRY=190`（`.ctor`/`Reset` 常数）、`offset`（Vector2）、`condition`（`Func<ChaControl>`）、`initRot`。

- `Awake`：`lightTrans = dlight.transform`，记下 `initRot = lightTrans.localRotation`。
- `Start`（协程）：先 `enabled=false`，等 `Manager.Character` 单例存在后 `enabled=true`。
- `LateUpdate`（执行顺序 12400，全场最晚）：取目标角色——有 `condition` 就用它，否则在 `Manager.Character.ChaControls` 里找 `hiPoly` 的角色，**恰好只有一个**时取它；取其 `GetReferenceInfo(RefObjKey.HeadParent=0)` 的 Transform。取不到 → `lightTrans.localRotation = initRot`；取到 → `lightTrans.rotation = 头部父骨骼.rotation`，再 `Rotate(correctRX + offset.x, correctRY + offset.y, 0)`。
- 也就是说：**画面里只有一个高模角色时，Action 相机下那盏"只照 Chara 层"的平行光会跟着角色头部朝向转**（绕头部坐标系再转 5°/190°；推断：效果是从脸的正前方略偏上打向脸）；多人或没人时回到相对相机的初始朝向。
- 写入方：`ADV.Commands.Game.CameraCorrectLightAngle/CameraCorrectLightOffset/CameraCorrectLightActive`、`ADV.ADVScene::Init/Release`。
- 存在位置：Action/TwoShot/Opening 的 ActionCamera 上启用；Studio 主相机上有但**禁用**；H 相机上**没有**。

H 里的相机灯由 `HSprite` 的滑条直接改：`OnValueR/G/BChanged → Light.color`，`OnValuePowerChanged → Light.intensity`，`OnValueVertical/HorizonChanged` 用 `LightData.initRot/calcRot` 旋转；初值在 `HSceneProc/<Start>` 里记入 `LightData{light, initColor, initIntensity, initRot}`。

### 1.7 由代码创建的相机 / 渲染到贴图的相机

| 类::方法 | 做什么 |
|---|---|
| `MirrorReflection::OnWillRenderObject / CreateMirrorObjects / UpdateCameraModes` | 镜子。每个观察相机建一台 `"Mirror Refl Camera id…"`（`AddComponent<FlareLayer>`，`enabled=false`，hideFlags 61），反射贴图名 `"__MirrorReflection…"`，默认 `m_TextureSize=256`、`m_ClipPlaneOffset=0.07`、`m_DisablePixelLights=true`（渲染期间把 `QualitySettings.pixelLightCount` 置 0 再恢复）；拷贝源相机的 clearFlags/背景色/远近平面/正交/FOV/aspect；斜裁剪投影；`cullingMask = ~(1<<4) & m_ReflectLayers`；`GL.SetRevertBackfacing(true)` → `Camera.Render()` → 恢复；把贴图写入材质的 `"_ReflectionTex"`。执行顺序 10500 |
| `MirrorCamera::OnPreRender/OnPostRender` | `GL.invertCulling = true/false` |
| `UnityStandardAssets.Water.Water::OnWillRenderObject`、`…Water.PlanarReflection`、`LuxWater.LuxWater_PlanarReflection` | 水面反射/折射相机（同样临时改 `pixelLightCount`；LuxWater 还改 `shadowCascades/shadowDistance`） |
| `LuxWater.LuxWater_UnderWaterRendering`、`LuxWater_CameraDepthMode`、`LuxWater_ProjectorRenderer` | 水下渲染；改 `depthTextureMode`、加 CommandBuffer、设一批 `_Lux_*` 全局量和关键字（见 3.4） |
| `Funly.SkyStudio.WeatherDepthCamera::RenderOverheadCamera` | 头顶正交深度相机，`RenderWithShader`，写全局 `_OverheadDepthTex/_OverheadDepthPosition/_OverheadDepthNearClip/_OverheadDepthFarClip` |
| `SCPE.RenderScreenSpaceSkybox::CreateSkyboxCamera` | `AddComponent<Camera>`（PPv2 第三方效果用，游戏未见启用） |
| `CameraEffectorColorMask::Awake/Update/set_Enabled` | 遮罩相机：`CopyFrom(父相机)`，`clearFlags=2`，背景黑，`targetTexture = new RenderTexture(Screen.width, Screen.height, 24)`；每帧同步 FOV 和 rect；启用时把自己的 RT 赋给父相机 `AmplifyColorBase.MaskTexture`，停用时置 null。由 `ActionMap::CameraColorMask` 开关（ADV 背景图命令） |
| `MiniMapDepthTexture::Initialize` | 小地图相机：`depthTextureMode |= Depth`，加 CommandBuffer 做描边（`_OutlineColor/_OutlineThick/_OutlineThreshold`、`_PostEffectTempTexture`） |
| `bl_MiniMap::*` | 第三方小地图（`cullingMask`、`nearClipPlane`、`orthographicSize`） |
| `CrossFade::Start/OnRenderImage`（执行顺序 5000） | 相机上的交叉淡化：`Start` 建 `Screen` 大小、深度 24 的 RT；`FadeStart` 抓当前画面，`OnRenderImage` 用 `_FadeTex/_Alpha` 混合 |
| `BaseRenderCrossFade::Capture / CreateRenderTexture`、`RenderCrossFade`、`RenderCrossADVFadeIn/Out`、`CrossFadeCreater::Capture` | 另一套淡化：把相机 `targetTexture` 换成 RT 后 `Camera.Render()`；RT 的 AA 取 `QualitySettings.antiAliasing` |
| 截图：`GameScreenShot/<CaptureFunc>d__14`、`GameScreenShotAssist::OnRenderImage`、`Illusion.Game.Utils/ScreenShot::Capture/CaptureCameras/CaptureGSS`、`ScreenShotEx/<CaptureProc>`、`ScreenShotCamera::OnRenderImage`、`FaceScreenShot/<CaptureFunc>`、`TwoShotCapture::Save/<CaptureFunc>`、`PngAssist::CreatePng/CreatePngScreen`、`ChaCustom.CustomCapture::CreatePng`、`Studio.GameScreenShot::CreatePngScreen` | 统一做法：`RenderTexture.GetTemporary(w,h,24,…, antiAliasing = QualitySettings.antiAliasing)` → 换 `targetTexture`/`rect` → `Camera.Render()` → `ReadPixels`。`CustomCapture` 还临时改 `allowHDR`；Studio 的还改 `cullingMask` |
| `SaveFrameAssist::CreateSaveFrameToHierarchy` | 存档画框：`AddComponent<Camera>`（正交、UI 层），物体名 `"BackSpCam"/"FrontSpCam"` 等 |
| `DebugCharaWindow.DebugChaControl::CreateCamera` | 调试用多视图相机 |
| `Studio.DrawLightLine / BoneLineCtrl / DrawTextBoxLine::OnPostRender`、`WireFrameRender::OnPreRender/OnPostRender`、`LightSwitch::OnPreCull/OnPostRender` | GL 画线；`LightSwitch` 在本相机渲染前把 `objMainLight` 关、`objSubLight` 开，渲染后反过来（给某台副相机换灯用） |

`depthTextureMode` 的全部写入者：`AmplifyColorBase::CheckCamera`（`|= 1`）、`AmplifyOcclusionBase::Update`（`|= 1`，按法线来源可能再 `|= 2`）、firstpass 的 `PostEffectsBase::CheckSupport`、`DepthOfField::OnEnable`、`SunShafts::OnRenderImage`、`SSAOPro::SetShaderStates`、`MiniMapDepthTexture::Initialize`、LuxWater 三处、`UnityStandardAssets.Water.WaterBase` 两处。游戏自己的类（`CameraEffector` 等）不直接写。

---

## 2. 图像效果 / 后处理链

### 2.1 链的顺序（= 相机物体上组件的顺序，解码）

三种模式的主相机用同一串内置管线的 `OnRenderImage` 效果，顺序相同：

```
[PostProcessLayer]（仅 Action/Opening；见 2.5）
FlareLayer
GlobalFog                       UnityStandardAssets.ImageEffects   firstpass
AmplifyOcclusionEffect          Assembly-CSharp（OnPreRender/OnPostRender + CommandBuffer，不是 OnRenderImage）
BloomAndFlares                  UnityStandardAssets.ImageEffects   firstpass
AmplifyColorEffect              Assembly-CSharp（[ImageEffectTransformsToLDR]）
SunShafts                       firstpass
VignetteAndChromaticAberration  firstpass
DepthOfField                    firstpass（Studio 场景里默认禁用）
Blur                            firstpass（默认禁用；ADV 命令用）
CrossFade                       Assembly-CSharp
SepiaTone                       firstpass（默认禁用；ADV 命令用）
```

Unity 内置管线按组件顺序依次调用 `OnRenderImage`，所以上表就是执行顺序（推断：没有任何 `[ImageEffectOpaque]` 之类属性改变它；主程序里带 ImageEffect 属性的只有 `AmplifyColorEffect [ImageEffectTransformsToLDR]`）。`AmplifyColorEffect` 排在 Bloom 之后、SunShafts/Vignette/DOF 之前，且声明"把 HDR 转成 LDR"。

### 2.2 `CameraEffector`（主程序与 Studio 程序集相同）

字段：`_fog(GlobalFog) _amplifyColor(AmplifyColorEffect) _amplifyOcclus(AmplifyOcclusionEffect) _bloom(BloomAndFlares) _sunShafts(SunShafts) _vignette(VignetteAndChromaticAberration) _dof(DepthOfField) _blur(Blur) _crossFade(CrossFade) _sepia(SepiaTone) _dofTarget(Transform) _config(CameraEffectorConfig)`。

| 方法 | 内容 |
|---|---|
| `Awake` | 只做 `_config = GetComponent<CameraEffectorConfig>()` |
| `Setup` | 对上面每个效果 `GetComponent<T>()` 填字段。**没有任何调用者**（编辑器用）；运行时字段来自序列化引用 |
| `set_useFog / useAmplifyColor / useAmplifyOcclus / useBloom / useSunShafts / useVignette / useDOF / useBlur / useCrossFade / useSepia` | 字段非空时 `效果.enabled = value` |
| `SetDOFTarget(Transform)` | `_dof.focalTransform = target` |
| `SetDOFTargetCamera()` | `SetDOFTarget(_dofTarget)`（相机下的 `DofTarget` 物体） |

### 2.3 `CameraEffectorConfig`

字段：`effector`，以及六个门控布尔 `_useDOF _useFog _useBloom _useVignette _useAmplifyOcclus _useSunShafts`（`.ctor` 全部为 true）。

- `Awake`：空。
- `Update`（**每帧**）：`var g = Manager.Config.GraphicData;` 然后对每一项：门控为真 → `effector.useX = g.X`。对应关系：`_useDOF→g.DepthOfField`、`_useFog→g.Fog`、`_useBloom→g.Bloom`、`_useVignette→g.Vignette`、`_useAmplifyOcclus→g.AmplifyOcclus`、`_useSunShafts→g.SunShafts`。
- `SetDOF/SetFog/SetBloom/SetVignette/SetAmplifyOcclus/SetSunShafts(bool enable)`：`enable==false` 时立刻 `effector.useX=false`；然后门控 `_useX = enable`。即"false = 强制关并不再跟随设置；true = 恢复跟随设置"。
- `set_useDOF` 等属性 setter 只改门控。
- **AmplifyColor（LUT）没有设置开关**，始终开。

谁在动门控：

| 调用者 | 动作 |
|---|---|
| `ActionGame.ActionMap::UpdateCameraFog` | `Manager.Game.cameraEffector.config.SetFog(RenderSettings.fog)`——地图本身没雾就强制关雾效。在 `SetCycleToSunLight`、H 开场、ADV `DayTimeChange` 后调用 |
| `ADV.ADVScene::Init/Release`、`ADV.Commands.Chara.Create/FixCreate/MobCreate/Delete`、`ADV.Commands.CameraEffect.DOFTarget`、`ADV.ADVScene::SetDOFTargetADVDefault` | DOF 开关与焦点 |
| `ADV.BackGroundParam::set_visibleFog` | `SetFog` |
| `ADV.Commands.CameraEffect.SepiaEffect::Do` | `useSepia` |
| `ADV.Commands.CameraEffect.BlurEffect`、`ADV.Backup.CameraData/BlurBK` | `Blur.iterations/blurSpread` |
| `ADV.Commands.CameraEffect.DOFAperture/DOFTargetSet/DOFTargetMove`、`ADV.Backup.CameraData/DOFBK` | `DepthOfField.aperture/focalLength/focalSize/focalTransform` |
| `HSceneProc::GotoPointMoveScene / ReturnVisibleForHPointMove`、`HandCtrl::OnCollision / DragAction` | `config.useDOF = …`（换位置界面、拖拽时关 DOF） |
| `HScene/<ResultTalk>`、`EstheticScene/<ResultTalk>`、`TalkScene/<Setup>`、`TwoShot/<Proc>` | `SetFog/SetDOF` |
| `ActionScene/<>c__DisplayClass162_0::<Start>b__12` | `SetDOFTarget / SetDOFTargetCamera / SetDOF` |

### 2.4 各效果类型一览

| 类型 | 程序集 | 回调 | 游戏是否配置它 |
|---|---|---|---|
| `UnityStandardAssets.ImageEffects.GlobalFog` | firstpass | OnRenderImage（读 `RenderSettings.fogMode/fogDensity/fogStartDistance/fogEndDistance`，材质量 `_HeightParams/_DistanceParams/_SceneFogParams/_SceneFogMode`） | 是：`SunLightInfo/Info::SetFog` 写 `distanceFog/heightFog/height/startDistance`；`CameraEffector.useFog`；Studio `FogInfo` |
| `AmplifyOcclusionEffect : AmplifyOcclusionBase` | Assembly-CSharp | `OnPreRender/OnPostRender` + `Camera.AddCommandBuffer`；`Update` 里 `depthTextureMode |= Depth`；全局量 `_AO_*` | 是：`SetAOE` 写 `Tint/Radius/PowerExponent/Bias`；Studio `AmplifyOcculusionEffectInfo` 写 `Tint/Radius` |
| `UnityStandardAssets.ImageEffects.BloomAndFlares` | firstpass | OnRenderImage（读 `Camera.allowHDR`） | 是：`SetBloomAndFlares` 写 `bloomIntensity/bloomThreshold/sepBlurSpread`；Studio `BloomInfo` |
| `AmplifyColorEffect : AmplifyColorBase` | Assembly-CSharp | OnRenderImage；`Update` 里处理体积混合；读 `QualitySettings.activeColorSpace` | 是：`SetACE` 写 `LutTexture/LutBlendTexture/BlendAmount`；`MaskTexture`（遮罩相机）；Studio `SetACE`（`aceNo` → `Info.dicFilterLoadInfo` 的 LUT 贴图）与 `BlendAmount` |
| `UnityStandardAssets.ImageEffects.SunShafts` | firstpass | OnRenderImage（写 `depthTextureMode`，用 `GL.ClearWithSkybox`） | 是：`SetSunShafts` 写 `sunTransform/sunColor/sunThreshold/maxRadius/sunShaftBlurRadius/radialBlurIterations/sunShaftIntensity`；Studio `SunShaftsInfo`、`SetSunCaster` |
| `…ImageEffects.VignetteAndChromaticAberration` | firstpass | OnRenderImage | 是：`SetVignette` 写 `intensity/blur/blurSpread`；Studio 只开关 |
| `…ImageEffects.DepthOfField` | firstpass | OnRenderImage；`OnEnable` 写 `depthTextureMode` | 是：`SetDOF` 写 `focalTransform/focalSize/aperture`；ADV 还写 `focalLength`；H `HSceneProc.dof.focalTransform = dofFocalTrs`；Studio `DOFInfo` 写 `focalSize/aperture` |
| `…ImageEffects.Blur` | firstpass | OnRenderImage | 仅 ADV（`blurSpread/iterations`） |
| `…ImageEffects.SepiaTone` | firstpass | OnRenderImage | 仅 ADV 开关 |
| `CrossFade` | Assembly-CSharp | OnRenderImage | 多处 `FadeStart`（H 换体位、Talk、ADV、PlayerAction…） |
| `MonoTone` | Assembly-CSharp | OnRenderImage | 挂在遮罩相机上 |
| `StrayTech.CrossfadePostProcess`、`StrayTech.Grayscale` | Assembly-CSharp | OnRenderImage | CameraSystem 机位淡化（运行时 Add） |
| `ChaCustom.CustomRender`、`ScreenShotCamera`、`GameScreenShotAssist` | Assembly-CSharp | OnRenderImage | 编辑器/截图 |
| `UnityEngine.Rendering.PostProcessing.PostProcessLayer` | Unity.Postprocessing.Runtime | OnRenderImage/OnPreCull/OnPreRender/OnPostRender | 见 2.5 |
| `SCPE.*`（69 个类型：Sharpen、Sunshafts、Fog、Blur、AmbientOcclusion2D、Dithering…） | Assembly-CSharp（PPv2 自定义效果） | PPv2 渲染器 | 游戏代码**没有任何引用** |
| `SSAOPro` | Assembly-CSharp | OnRenderImage | 只有示例脚本 `DemoUI` 引用 |
| `LightShafts`（firstpass，`OnRenderObject`） | firstpass | — | 只有 `StageTest` 引用 |
| `UnityStandardAssets.CinematicEffects.*`（TonemappingColorGrading、Bloom、DepthOfField、ScreenSpaceReflection、AntiAliasing）及 ImageEffects 其余（Tonemapping、SSAO、MotionBlur、Antialiasing、Fisheye…共 38 个带 OnRenderImage 的类型） | firstpass | — | 只有示例脚本 `ExamplesController` 引用 CinematicEffects；其余无引用 |
| `LuxWater.LuxWater_UnderWaterRendering/…Slave/…UnderWaterBlur` | Assembly-CSharp | OnRenderImage / OnPreCull | 第三方水体，是否出现取决于地图资源 |
| `AmplifyColor.dll`、`AmplifyOcclusion.dll`（Managed 下） | — | — | 各只有 1 个类型（`<Module>`），是空壳；真正的实现在 Assembly-CSharp |
| `Obi.ObiFluidRenderer`（`ObiBaseFluidRenderer::OnPreRender`） | Obi.dll | — | H / 按摩相机上，画流体 |

### 2.5 PPv2（仅 Action / Opening / TwoShot 相机）

解码 `level6`：`PostProcessLayer`：enabled，`volumeLayer = 0x100`（PostProcessing 层），`stopNaNPropagation=1`，`finalBlitToCameraTarget=0`，`antialiasingMode=0`（无）。`PostProcessVolume`：enabled，`isGlobal=1`，weight 1，priority 0，profile 名 `"ppv"`，其中**只有一个效果 `SCPE.Sharpen`，且 `enabled` 覆盖为 false**。游戏代码不引用 `PostProcessLayer/Volume/Profile/SCPE.Sharpen`。结论：PPv2 这一层在原版里什么也不画（但它在链上，仍会经过它的 blit，推断）。

### 2.6 设置 → 效果 / QualitySettings 的映射

`Manager.Config`（静态构造 `.cctor`）：XML 文件 `UserData/config/system.xml`，根 `"System"`，节：`"Graphic"→GraphicSystem`、`"Sound"`、`"Text"`、`"Act"→ActionSystem`、`"Est"→EstheticSystem`、`"H"→HSystem`、`"Etc"→EtceteraSystem`、`"Debug"`、`"Add"`。

`Config.GraphicSystem` 字段与默认（`Init`）：

| 字段 | 默认 | 去向 |
|---|---|---|
| `rampId` | `ChaShader.defRampId` = 1 | `Manager.Character::UpdateGlobalShader` → `_RampG` |
| `rampHId` | —（`defRampHId`=0） | 没有被使用（`UpdateGlobalShader` 的 `rampH` 参数被丢弃） |
| `shaderType` | 0 | `ChaShader::ChangeShaderType` → `_KanoVerShift` |
| `shadowDepth` | 0.26 | `ChaShader::ChangeAmbientShaodwColor` → `_ambientshadowG` |
| `lineDepth` | 1 | `ChaShader::ChangeLineColor` → `_LineColorG` |
| `lineWidth` | 0.307 | `ChaShader::ChangeLineWidth` → `_linewidthG` |
| `SelfShadow` | true | `QualitySettings.SetQualityLevel`（见下） |
| `DepthOfField / Fog / Bloom / Vignette / AmplifyOcclus / SunShafts` | 全 true | `CameraEffectorConfig::Update`；`Fog` 还有 `BaseMap::Update` |

设置界面 `Config.GraphicSetting::Init`：

- 自阴影开关：`QualitySettings.SetQualityLevel(GetQualityLevel()/2*2 + (isOn ? 0 : 1))`。
- 三个画质按钮只是批量改布尔：低 = 全关（SelfShadow 仍 true）；中 = AO、DOF 关，其余开；高 = 全开。**不改质量等级**。
- 色阶下拉：列表类别 `ChaListDefine.CategoryNo.mt_ramp = 432`。
- 阴影浓度滑条：存值时有常数 1 参与（推断为 `shadowDepth = 1 − 滑条值`，回显同理）。

质量等级的来源：`Localize.Translate.SetupData::Load`（`InitScene/<Start>` 调用，两个程序都走）：读 `UserData/setup.xml` 的 `Width/Height/FullScreen/Quality`（缺省 1280×720、Quality=2、非全屏）→ `Screen.SetResolution(w,h,full)` → `Quality` 0/1/2 分别设等级 `SelfShadow ? 0 : 1`、`? 2 : 3`、`? 4 : 5`。

全部设置类 API 的调用者：

| API | 调用者 |
|---|---|
| `QualitySettings.SetQualityLevel` | `Config.GraphicSetting/<>c__DisplayClass17_0::<Init>b__1`、`Studio.SystemButtonCtrl/SelfShadowInfo::Set`（同一公式）、`Localize.Translate.SetupData::Load`、`EstheticTest::XmlRead` |
| `QualitySettings.set_vSyncCount` | `ModChecker.ModChecker::<Start>/OnDestroy`、`CheckCharaFile::Start/OnDestroy`、`ConvertChaFileScene::Start/OnDestroy/NextScene`（都是工具场景里临时改再恢复） |
| `QualitySettings.set_pixelLightCount` | `MirrorReflection::OnWillRenderObject`、`UnityStandardAssets.Water.Water::OnWillRenderObject`、`LuxWater.LuxWater_PlanarReflection::RenderReflectionFor`（后者还写 `shadowCascades`、`shadowDistance`）；都是渲染反射时临时改 |
| `QualitySettings.get_antiAliasing`（只读） | 各截图/淡化类建 RT 时用（1.7） |
| `Application.set_targetFrameRate` | **无调用者** |
| `Shader.set_globalMaximumLOD` | **无调用者**（只有 `UnityStandardAssets.Water.WaterBase::UpdateShader` 写实例的 `maximumLOD`） |
| `Screen.SetResolution` | `Localize.Translate.SetupData::Load`、`EstheticTest::XmlRead` |
| `Time.set_captureFramerate` | `SerialCapture(Ex)::StartRecording/EndRecording` |
| `Time.set_timeScale` | 各菜单/对话框（Config、Exit、Shortcut、SaveLoad、Tutorial、Studio 的 ShortcutMenu/Exit/Check…）暂停用；`TimeDilationMixerBehaviour`（Timeline） |
| `RenderSettings.set_fog*` | `SunLightInfo/Info::SetFog`、`Manager.Scene/FogData::Change`、`BaseMap::Update`（只写 `fog`）、`Studio.SystemButtonCtrl/FogInfo::UpdateInfo/SetEnable/SetColor/SetStartDistance/OnEndEditStartDistance/OnClickStartDistanceDef`、`Funly.SkyStudio.TimeOfDayController::UpdateSkyForCurrentTime`（`fogColor`） |
| `RenderSettings.set_ambient{Sky,Equator,Ground}Color` | `SunLightInfo/Info::SetAmbientColor` |
| `RenderSettings.set_skybox / set_sun` | `Funly.SkyStudio.TimeOfDayController::UpdateSkyForCurrentTime`、`SkyMaterialController::set_SkyboxMaterial` |
| `RenderSettings.set_customReflection / set_defaultReflectionMode` | `LightMapDataObject::Change`（见 4.4；示例脚本 `ExamplesController` 也写） |
| `LightmapSettings.set_lightmaps / lightProbes / lightmapsMode` | `LightMapDataObject::Change` |
| `DynamicGI.UpdateEnvironment` | `Funly.SkyStudio.TimeOfDayController::UpdateGlobalIllumination` |

`Camera::set_*` 的全部调用者（按属性）：

| 属性 | 调用者 |
|---|---|
| `clearFlags` | `ActionGame.ActionMap::SetCameraClearFlags`、`HSceneProc::SetConfig`、`EstheticProc::SetConfig`、`HTest/EstheticTest::SetConfig`、`HScene/<ResultTalk>`、`EstheticScene/<ResultTalk>`、`TalkScene/<Setup>`（及其闭包 `b__1`）、`Studio.Map::Reserve`、`Studio.SystemButtonCtrl/SkyInfo::Apply`、`CameraEffectorColorMask::Awake`、`MirrorReflection::UpdateCameraModes`、`SaveFrameAssist`、`DebugChaControl`、水体与 SCPE 第三方 |
| `backgroundColor` | `HSceneProc::SetConfig`、`EstheticProc::SetConfig`、`HTest/EstheticTest::SetConfig`、`StudioScene/<Start>`、`Studio.ConfigCtrl::OnValueChangeColor`、`ChaCustom.CvsDrawCtrl::Initialize/UpdateBackColor`、`CameraEffectorColorMask::Awake`、`MirrorReflection::UpdateCameraModes`、`SaveFrameAssist`、`DebugChaControl`、水体第三方 |
| `cullingMask` | `Studio.CameraControl::ReflectOption`、`Studio.GuideViewCtrl::OnClick`、`Studio.GameScreenShot::CreatePngScreen`、`HScene/<ResultTalk>`、`EstheticScene/<ResultTalk>`、`TalkScene/<Setup>`（及 `b__1`）、`MirrorReflection::OnWillRenderObject`、`SaveFrameAssist`、`DebugChaControl`、`bl_MiniMap::CreateMapPlane`、水体与 SCPE 第三方 |
| `fieldOfView` | `BaseCameraControl_Ver2::{set_CameraInitFov,set_CameraFov,Reset,InputKeyProc,Start,SetCameraData}`、`CameraControl_Ver2::{CameraDataLoad,CameraDataLoadBinary}`、`BaseCameraControl`（旧版，多个闭包）、`Esthetic.EstheticCameraBase/EstheticCamera`（同构）、`Studio.CameraControl::set_fieldOfView`、`ActionGame.Cycle/<MyHouse|WakeUp|EventADVStart>`、`ActionScene/HScene/TalkScene/EstheticScene/OpeningScene/Manager.PlayerAction 的 ADVParam::Init`、`ADV.Commands.Camera.SetFov/SetDefault`、`ADV.EventCG.Data::set_camRoot`、`ADV.EventCG.CameraData::RepairCameraData`、`ADV.Backup.CameraData::Load`、`ADV.TextScenario::ADVCameraSetting`、`StrayTech.CameraSystem::ChangeCameraFOV`、`StrayTech.ThirdPersonActionCamera::set_fieldOfView`、`TalkScene/<Setup>`、`Photo::Update`、`CameraEffectorColorMask::Update`、`MayaCamera/MayaCameraConverter::LateUpdate`、`FrustumObject::GetObjects`、`MirrorReflection::UpdateCameraModes`、`bl_FOVKick` |
| `nearClipPlane / farClipPlane` | `ADV.Backup.CameraData::Load`（far）、`ADV.TextScenario::ADVCameraSetting`（far）、`MayaCameraConverter::LateUpdate`、`FrustumObject::GetObjects`（far）、`MirrorReflection::UpdateCameraModes`、`bl_MiniMap::ConfigureCamera3D`、`SaveFrameAssist`、`DebugChaControl`、水体与 SCPE |
| `rect` | `ADV.TextScenario::set_isAspect`、`ADV.Backup.CameraData::Load`、`ChaCustom.CustomControl::ChangeMainCameraRect/ChangeCapCameraRect`、`CameraEffectorColorMask::Update`、各截图类 |
| `targetTexture` | `StrayTech.CameraSystem::Handle(Interpolated)CrossfadeTransition`、`TalkScene/<Setup>`、`CameraEffectorColorMask::Awake`、`CrossFadeCreater::Capture`、`BaseRenderCrossFade::Capture`、`MirrorReflection`、各截图类、水体与天空第三方 |
| `depth` | 只有 `SaveFrameAssist`、`DebugChaControl`、`SCPE.RenderScreenSpaceSkybox`（主相机的 depth 不被代码改） |
| `allowHDR` | `ChaCustom.CustomCapture::CreatePng`、`SaveFrameAssist`、`DebugChaControl` |
| `allowMSAA` | `DebugChaControl`、`SCPE.RenderScreenSpaceSkybox` |
| `depthTextureMode` | 见 1.7 末 |
| `orthographicSize` | `Minimap::ChangeVisibleCanvas/ChangeSize`、`bl_MiniMap::MapSize`、`DebugChaControl`、`MirrorReflection` 等 |
| `projectionMatrix / worldToCameraMatrix / cullingMatrix / aspect / orthographic / renderingPath / useOcclusionCulling / targetDisplay` | 镜子、水体、SCPE、调试相机 |

---

## 3. 游戏设置的全局着色器状态

### 3.1 `ChaShader`（静态类，`[DefaultExecutionOrder(-5)]`）

默认值（`.cctor`）：`defRampId=1`、`defRampHId=0`、`defShaderType=0`、`defShadowDepth=0.26`、`defLineDepth=1`、`defLineWidth=0.307`、`defRimPower=0`。

全局量（只有这 5 个真的被写）：

| 属性名 | 写入方法 | 主程序里的值 |
|---|---|---|
| `_RampG`（贴图） | `ChaShader::ChangeRampTexture(tex)`（同时存到 `ChaShader.texRamp`） | `Manager.Character::UpdateGlobalShader`：`chaListCtrl.GetFilePath(CategoryNo.mt_ramp=432, rampId, KeyType.MainTexAB=36, KeyType.MainTex=33, …)` → `CommonLib.LoadAsset<Texture2D>`（两个串都不为 `"0"` 时才加载）→ 非空才设 |
| `_KanoVerShift`（float） | `ChaShader::ChangeShaderType(type)` | `type != 0 ? 1 : 0` |
| `_ambientshadowG`（color） | `ChaShader::ChangeAmbientShaodwColor(depth)` | `(0.019, 0.027, 0.039, depth)`，`depth = GraphicData.shadowDepth` |
| `_LineColorG`（color） | `ChaShader::ChangeLineColor(depth)` | `(0.5, 0.5, 0.5, 1 − depth)`，`depth = GraphicData.lineDepth` |
| `_linewidthG`（float） | `ChaShader::ChangeLineWidth(width)` | `GraphicData.lineWidth` |

只建了 ID、没有写入者的全局名：`_rimG`（`get__rimG` 无调用者）、`_RampH`（`ChangeRampHTexture` 无调用者）。

驱动：`Manager.Character::Start` 调一次 `UpdateGlobalShader`；`Manager.Character::Update` **每帧**把自己缓存的 `rampId/shaderType/shadowDepth/lineDepth/lineWidth` 与 `Config.GraphicData` 比较，变了的才重设（`rampH` 永远 false）。

**Studio 程序集里 `Manager.Character::UpdateGlobalShader` 是空方法（1 条指令）**，全局量改由 `Studio.SystemButtonCtrl/EtcInfo` 设置（在 `UpdateInfo` 中，即初始化、读场景、初始化场景时）：

| 属性 | Studio 的值 | 与主程序的差别 |
|---|---|---|
| `_RampG` | `EtcInfo::SetRamp`：`chaListCtrl.GetListInfo(432, sceneInfo.rampG)` 的 `MainTexAB/MainTex` | 同源，id 来自场景 |
| `_KanoVerShift` | `EtcInfo::SetType` → `ChaShader.ChangeShaderType(sceneInfo.shaderType)` | 同 |
| `_LineColorG` | `(0.5,0.5,0.5, 1 − sceneInfo.lineColorG)` | 同公式 |
| `_linewidthG` | `sceneInfo.lineWidthG` | 同 |
| `_ambientshadowG` | `sceneInfo.ambientShadow` 的 rgb（默认 128,128,128），`a = 1 − sceneInfo.ambientShadowG` | **不同**：主程序 rgb 固定 (0.019,0.027,0.039)、a 直接取 `shadowDepth` |

`SceneInfo::Init` 里这些场景值的默认：`lineColorG = Config.GraphicData.lineDepth`、`lineWidthG = …lineWidth`、`rampG = …rampId`、`ambientShadowG = …shadowDepth`、`shaderType = …shaderType`、`ambientShadow = (128,128,128)`。`EtcInfo::SetFaceNormal / SetFaceShadow` 是空方法。

### 3.2 `ChaShader` 的属性 ID 表（共 86 个材质属性 + 上面 7 个全局名）

```
_MainTex _Texture2 _Texture3 _Texture4 _Texture5 _Texture6 _Texture7
_Color _Color1_2 _Color2 _Color2_2 _Color3 _Color3_2 _Color4 _Color4_2 _Color5 _Color6 _Color7
_ColorMask _AlphaMask _DetailMask _NormalMap _reverse _linetexon _NormalMapDetail _LineMask _DetailNormalMapScale
_paint1 _paint2 _hokuro _SpecularPower _SpecularPowerNail _isHighLight _rotation _Blend _grad
_overtex1 _overtex2 _overtex3 _overcolor1 _overcolor2 _overcolor3
_TileAnimation _SizeSpeed _SizeWidth _AngleSpeed(字段名 _angleSpeed) _yurayura _exppower _expression
_nipsize _nip_specular _HairGloss _LineColor _GlossColor
_PatternScale1u _PatternScale1v _PatternMask1 _PatternScale2u _PatternScale2v _PatternMask2
_PatternScale3u _PatternScale3v _PatternMask3 _PatternScale4u _PatternScale4v _PatternMask4
_PatternOffset1u _PatternOffset1v _PatternRotator1 _PatternOffset2u _PatternOffset2v _PatternRotator2
_PatternOffset3u _PatternOffset3v _PatternRotator3
_liquidftop _liquidfbot _liquidbtop _liquidbbot _liquidface _alpha_a _alpha_b
全局：_RampG _rimG _ambientshadowG _LineColorG _linewidthG _RampH _KanoVerShift
```

### 3.3 `ItemShader`（`[DefaultExecutionOrder(-5)]`）的属性 ID 表

```
_Color _Color2 _Color3 _Color4 _ShadowColor _PatternMask1 _PatternMask2 _PatternMask3
_Color1_2 _Color2_2 _Color3_2 _Patternuv1 _Patternuv2 _Patternuv3
_patternrotator1 _patternrotator2 _patternrotator3 _patternclamp1 _patternclamp2 _patternclamp3
_alpha _LineColor _LineWidthS _EmissionColor _EmissionPower _LightCancel _MainTex _FaceNormalG _FaceShadowG
```

用户只有 `Studio.ItemComponent`（`UpdateColor`、`RendererInfo::SetShadow/SetLineAndEmission/Check*`）。`_FaceNormalG/_FaceShadowG` 没有使用者。

### 3.4 `Shader.SetGlobal* / EnableKeyword / DisableKeyword` 的全部调用者

游戏自己的代码只有 `ChaShader` 六个方法和 `Studio.SystemButtonCtrl/EtcInfo` 四个方法（3.1）。其余都是第三方，是否生效取决于地图里有没有摆对应组件：

| 调用者 | 全局名 / 关键字 |
|---|---|
| `AmplifyOcclusionBase::UpdateGlobalShaderConstants` | `_AO_CameraProj _AO_CameraView _AO_UVToView _AO_HalfProjScale _AO_Radius _AO_PowExponent _AO_Bias _AO_Multiplier _AO_BlurSharpness _AO_Levels _AO_FadeParams _AO_FadeValues`（AO 开着就会设） |
| `Funly.SkyStudio.WeatherDepthCamera::RenderOverheadCamera` | `_OverheadDepthTex _OverheadDepthPosition _OverheadDepthNearClip _OverheadDepthFarClip` |
| `LuxWater.LuxWater_UnderWaterRendering::*` | 关键字 `LUXWATER_DEEPWATERLIGHTING LUXWATER_DEFERREDFOG LUXWATERENABLED GERSTNERENABLED`；全局 `_Lux_Time _Lux_UnderWaterDirLightingDepth _Lux_UnderWaterFogLightingDepth _Lux_UnderWaterWaterSurfacePos _Lux_UnderWaterCausticsTiling/Scale/Speed/SelfDistortion _Lux_UnderWaterFinalBumpSpeed01 _Lux_UnderWaterFogDepthAtten`，以及（水下渲染时）`_WorldSpaceCameraPos _ProjectionParams _ScreenParams` |
| `LuxWater.LuxWater_UnderWaterBlur::OnRenderImage` | `_UnderWaterTex` |
| `LuxWater.LuxWater_ProjectorRenderer` | 关键字 `USINGWATERPROJECTORS` |
| `UnityStandardAssets.Water.WaterBase / Water / PlanarReflection / Displace` | 关键字 `WATER_EDGEBLEND_ON/OFF WATER_SIMPLE WATER_REFLECTIVE WATER_REFRACTIVE WATER_VERTEX_DISPLACEMENT_ON/OFF` |
| `UBER_GlobalParams::SetupIt / AdvanceTime`、`UBER_applyLightForDeferred::Update`、`UBER_DeferredParams::SetupTranslucencyValues` | `_UBER_GlobalDry _UBER_GlobalDryConst _UBER_GlobalRainDamp _UBER_RippleStrength _UBER_GlobalSnowDamp _UBER_Frost _UBER_GlobalSnowDissolve _UBER_GlobalSnowBumpMicro _UBER_GlobalSnowSpecGloss _UBER_GlobalSnowGlitterColor UBER_Time _WorldSpaceLightPosCustom _UBERTranslucencySetup` |

### 3.5 角色材质上与场景/状态有关的写入（非全局）

| 方法 | 写什么 | 由什么决定 |
|---|---|---|
| `ChaControl::UpdateSiru(bool)`（`UpdateForce` 每帧调，仅 `hiPoly`） | 脸材质 `customMatFace` 的 `_liquidface`；身体材质 `customMatBody` 的 `_liquidftop/_liquidfbot/_liquidbtop/_liquidbbot`；并 `UpdateClothesSiru` 把同四个量写到衣服 `rendNormal01/02/03` 的材质 | `fileStatus.siruLv` 与 `siruNewLv` 比较，变了才写；`SetSiruFlags(parts, lv)` 只改 `siruNewLv[parts]`（`SiruParts`：Kao=0, FrontUp=1, FrontDown=2, BackUp=3, BackDown=4） |
| `ChaControl::ChangeHohoAkaRate(value)` | `customMatFace` 的 `_overcolor2.a = Lerp(0, 0.2, hohoAkaRate)`；主程序里若 `Config.EtcData.hohoAka` 为 false 则 a=0（**Studio 程序集里没有这个判断**） | 表情/ADV/H 调用 |
| `ChaControl::ChangeSettingSkinGlossPower` | `customTexCtrlBody.matDraw` 的 `_SpecularPower`，由 `fileBody.skinGlossPower` 与 `fileStatus.skinTuyaRate` 算 | 调用时 |
| `ChaControl::ChangeSimpleBodyColor(color)` | `rendSimpleBody`、`rendSimpleTongue` 材质的 `_Color` | `HSceneProc::SetConfig` ← `Config.HData.SilhouetteColor` |
| `ChaControl::ChangeGagEyesMaterial(no, tex, v4TileAnim, sizeSpeed, sizeWidth, angleSpeed, yurayura)` | 换眼睛 Renderer 的材质为 `matGag`，设 `_MainTex _TileAnimation _SizeSpeed _SizeWidth _AngleSpeed _yurayura` | 表情 |
| `ChaControl::ChangeSettingNip*`、`ChangeSettingHairGlossColor/Mask`、`ChangeSettingCheekGlossPower/LipGlossPower/NailGlossPower`、`UpdateEyelineShadowColor`… | 编辑/读卡时的静态材质量 | 卡片 |
| `EyeLookMaterialControll::Update`、`EyeHightLightYure::FixedUpdate` | 眼睛材质的贴图缩放/偏移（见第 6 节） | 视线、随机 |
| 文本中没有出现 `_LightColor` 等"灯光颜色"类的材质写入 | — | 对字符串 `^_[A-Za-z]` 的全程序集普查里没有这类名字 |

---

## 4. 地图与时段

### 4.1 `SunLightInfo`（挂在地图根物体上；`ActionMap::get_sunLightInfo` = `mapRoot.GetComponentCache<SunLightInfo>()`）

字段：`_targetLight`（Light）、`_bgParam`（`Illusion.Component.UI.BackGroundParam`）、`_infos`（`Info[]`）。

`Info` 的 41 个字段：

| 组 | 字段 |
|---|---|
| 类型 | `type`（`Info/Type`：Morning=0, DayTime=1, Evening=2, Night=3） |
| 背景 | `backTexture`（Texture2D） |
| 显隐 | `visibleList`（List<GameObject>） |
| 主光 | `angle`（Vector3）、`color`、`intensity` |
| 环境光 | `ambientSkyColor`、`ambientEquatorColor`、`ambientGroundColor`（默认白） |
| 雾 | `fogUse`、`fogColor`、`fogStart`、`fogEnd`、`fogDensity`；GlobalFog：`glFogDistanceFog`(默认 true)、`glFogHeightFog`(默认 true)、`glFogHeight`、`glFogStartDistance` |
| 光轴 | `sunShaftsTransform`、`sunShaftsColor`、`sunThresholdColor`、`sunMaxRadius`、`sunShaftBlurRadius`、`sunRadialBlurIterations`、`sunShaftIntensity` |
| LUT | `aceLutTexture`、`aceLutBlendTexture`、`aceBlendAmount` |
| AO | `aoeTint`、`aoeRadius`、`aoePowerExponent`、`aoeBias` |
| Bloom | `bafBloomIntensity`、`bafBloomThreshold`、`bafSepBlurSpread` |
| DOF | `dofFocalTransform`、`dofFocalSize`、`dofAperture` |
| 暗角 | `vignetteIntensity`、`vignetteBlur`、`vignetteBlurSpread` |

`SunLightInfo::Set(Type? type, Camera cam)`（主程序 77 条指令）逐步：

1. `cam == null` → 返回 false；`FindInfo(type)` 找不到 → 返回 false。
2. 所有 `Info` 的 `VisibleChange(false)`，再选中项 `VisibleChange(true)`（对 `visibleList` 每个物体 `SetActive`）——**时段专属物件的开关**。
3. `SetLight(_targetLight)`：`light.color = color; light.transform.eulerAngles = angle; light.intensity = intensity`。**不改阴影设置**。
4. `SetAmbientColor()`：`RenderSettings.ambientSkyColor/EquatorColor/GroundColor`（**不改 `ambientMode`、`ambientIntensity`**）。
5. `SetFog(cam.GetComponent<GlobalFog>())`：`RenderSettings.fog = fogUse; fogMode = 1(Linear); fogColor; fogStartDistance = fogStart; fogEndDistance = fogEnd; fogDensity`；GlobalFog 的 `distanceFog/heightFog/height/startDistance`。
6. `SetSunShafts(cam.GetComponent<SunShafts>())`：七个参数。
7. `SetACE(cam.GetComponent<AmplifyColorEffect>())`：`LutTexture/LutBlendTexture/BlendAmount`。
8. `SetAOE(…AmplifyOcclusionEffect)`：`Tint/Radius/PowerExponent/Bias`。
9. `SetBloomAndFlares`：`bloomIntensity/bloomThreshold/sepBlurSpread`。
10. `SetDOF`：`focalTransform/focalSize/aperture`。
11. `SetVignette`：`intensity/blur/blurSpread`。
12. `SetBackTexture(_bgParam)`：`BackGroundParam.SetTexture(backTexture)`（转成 Sprite 给画布背景图）。
13. 返回 true。

它**不写**相机清屏色、不写天空盒（天空盒归 `MapSkyInfo`/Sky Studio）、不写 `Light.shadows`。每个 `SetX` 都有对应的 `CopyX`（编辑器从当前状态回填用）。

**Studio 程序集的差别**：`Set` 里没有第 5、7 步的调用，并且 `Info::SetSunShafts/SetBloomAndFlares/SetVignette/SetACE/SetFog/SetDOF/SetAOE` 七个方法体全是空的（1 条指令）。所以 Studio 里换时段只做：物件显隐、主光、环境光三色、背景图；后处理参数全由 `SceneInfo` 决定（4.6）。

### 4.2 时段如何到达地图

`ActionGame.Cycle/Type`：WakeUp=0, Morning=1, Daytime=2, Evening=3, Night=4, GotoMyHouse=5, MyHouse=6。`ActionMap::CycleToType(cycle)` 是个 switch，映射成 `SunLightInfo/Info/Type` 的 0/1/2/3，其余落到 1（DayTime）（具体哪个 Cycle 对哪个值是跳转表，未逐项展开）。

`ActionMap::SetCycleToSunLight(Camera)`（无参版用 `Camera.main`）：

```
type = CycleToType(nowCycle)            // nowCycle 取 actScene.Cycle.nowType
if (sunLightInfo != null && !sunLightInfo.Set(type, camera))
    sunLightInfo.Set(null, camera)      // 找不到该时段就用"无类型"的那一项
UpdateCameraFog()                       // cameraEffector.config.SetFog(RenderSettings.fog)
if (skyInfo != null) skyInfo.Change(type)
```

调用点：`ActionMap::Reserve`（换图后）、`ActionGame.Cycle::Change`（时段推进）、`Cycle::SetADVCycle`（ADV 变量 `"昼"/"夕方"/"夜"`）、`ADV.Commands.Game.CycleChange::Do`、`ADV.Commands.Game.DayTimeChange::Do`（直接 `SunLightInfo::Set` + `UpdateCameraFog`）、`HSceneProc/<Start>`、`EstheticProc/<Start>`、`TwoShot/<Proc>`、`Studio.Map::set_sunType`。

`MapSkyInfo`（也在地图根上）：字段 `_controller`（`Funly.SkyStudio.TimeOfDayController`）、`_infos`；`Info`：`_profile`（SkyProfile）、`_actives`、`_inactives`（GameObject[]）。`Change(type)` → 选中项 `Info::Change(controller)`：`controller.skyProfile = _profile`，`_actives` 全 `SetActive(true)`，`_inactives` 全 `SetActive(false)`。

### 4.3 `BaseMap` / `ActionMap` 换图流程

- `BaseMap::Awake`：`no=-1`，订阅 `SceneManager.activeSceneChanged += Reserve`。执行顺序 −2（`BaseMap`、`ActionMap`、`Manager.Game`、`ChangeMapCameraSet` 都是 −2）。
- `BaseMap::ChangeAsync(no, fadeType, isForce)`：查 `infoDic[no]`（`MapInfo/Param`：`MapName, DisplayName, No, Sort, AssetBundleName, AssetName, isGate, is2D, isWarning, State, LookFor, isOutdoors, isFreeH, isSpH, isSky, isH, Thumbnail*ID`），`Manager.Scene.LoadBaseSceneAsync(new Scene.Data{bundleName, levelName, fadeType})`——**地图是一个被加载为"基础场景"的 Unity 场景**。`ActionMap::ChangeAsync` 另外先把 NPC/固定角色/玩家 `SetActive(false)`，并挂 `onFadeIn`、`onLoad`。
- `BaseMap::Reserve(oldScene, newScene)`（场景激活回调）：`sceneFog=false`；`mapRoot = newScene.GetRootGameObjects().FirstOrDefault(名字 == MAP_ROOT_NAME)`（Studio 版里这个名字是 `"Map"`）；`isMapLoading=false`；`sceneFog = RenderSettings.fog`（**记下地图场景自带的雾开关**）。
- `BaseMap::Update`（每帧）：`Config.initialized && !isMapLoading && sceneFog` → `RenderSettings.fog = Config.GraphicData.Fog`。
- `ActionMap::Reserve`（在基类之后）：`SetCycleToSunLight(Camera.main)`；`SetCameraClearFlags(Camera.main, Info.isSky)`；取 `MapVisibleList`、`MapVisibleState`；找 `MAP_OBJECT_GROUP` 得 `mapObjectGroup`、其下所有 `ActionGame.MapObject.Kind` 得 `mapObjects`；对地图 14/16/28/30 做门与导航障碍的特殊处理；`SettingMap`（地图 9 与"秘密海滩"状态 → `mapVisibleState.Set`）；`GateGroup`、`CreateGate/ActionPoint/DatePoint/AreaStatePoint`、`CharaSetting`、小地图与 SEMesh 显隐、地图音效。
- `Manager.Scene::MapSettingChange(LightMapDataObject, FogData)` → `LightMapDataObject::Change` / `FogData::Change`：**没有任何调用者**（见 4.4）。

### 4.4 光照贴图 / 雾数据组件

`LightMapDataObject`（ScriptableObject 风格的数据类）：字段 `lightProbes, lightmapsMode, cubemap, light(Texture2D[]), dir(Texture2D[]), fog(Scene.FogData)`。`Change()`：按 `light/dir` 组 `LightmapData[]` → `LightmapSettings.lightmaps / lightProbes / lightmapsMode`；`RenderSettings.customReflection = cubemap; defaultReflectionMode = Custom(1)`；`fog.Change()`。`Manager.Scene/FogData::Change`：`RenderSettings.fog/fogMode/fogColor/fogDensity/fogStartDistance/fogEndDistance`。

唯一入口 `Manager.Scene::MapSettingChange` 无调用者 → **KKS 运行时不通过脚本换光照贴图**；地图的光照贴图、光照探针、反射探针、RenderSettings 都是地图场景文件自带、随场景加载生效（推断，地图资源包未读）。

### 4.5 地图上的显隐与动画脚本

| 类 | 回调 | 写什么 / 由什么驱动 |
|---|---|---|
| `ActionGame.MapVisibleList` | `ON/OFF/Set` | `_list` 里物体 `SetActive`（调试键 `onButton/offButton`） |
| `ActionGame.MapVisibleState` | `Awake`（备份各物体 activeSelf）、`Set(state)`、`Restore` | 按状态号切换几组物体的显隐（`SettingMap`、H 的 `MapChangeObject`、ADV 命令 `MapVisibleState`） |
| `ActionGame.Point.VisibleChange` | `Change` | `_visibleList/_unVisibleList` 按名字 `FindLoop` 后开关（H 开场对选中的 H 点调用） |
| `ActionGame.MapObject.Kind / KindGroup` | — | H 用：按类别取地图家具（见第 5 节） |
| `MobAutoHideComponent` | `Update` 每帧 | **只要场上有任一 `hiPoly` 角色，就把 `trfChild` 里的路人全部隐藏**（`SetActiveIfDifferent(!anyHiPoly)`）。Studio 的 `Map::Reserve` 对地图 23 会把 `"pool_mob"` 上的这个组件禁用，并把其子物体收进"地图选项"开关 |
| `ActionMap.mapMobGroup / isMobVisible` | — | 属性存在，setter 无外部调用者 |
| `Studio.Map::ReflectMobColor` | — | 对 `"MapMobGroup"` 下的 Renderer 设一个空的 `MaterialPropertyBlock`（地图 38、39 时） |
| `MinimapVisible` | `ChangeVisible` | 小地图物件 |
| `LightSwitch` | `OnPreCull/OnPostRender` | 见 1.7 |
| `MatAnmSimple`、`MatAnmFrame`、`MatAnmFrameEx` | `Update` | 材质 `_Color` 动画（`Renderer.material.SetColor`），由 `Animation` 播放时间或自带计时驱动 |
| `TexAnmPtn` | `Update` | `_MainTex` 的 offset/scale 做序列帧，按时间 |
| `TexAnmUV` | `Update` | `_MainTex` offset 滚动，按时间（`YS_Timer`） |
| `ScrollUV_River`、`ScrollUV_Hose` | `FixedUpdate` | `material.mainTextureOffset` 滚动（默认速度 0.25, 0.25） |
| `WaterSimple` | `Update` | `sharedMaterial` 的 `_WaveOffset/_WaveMatrix/_WaveMatrix2`（读 `WaveSpeed`、`_WaveScale`），按时间 |
| `AnimatedFountainUVs`、`AnimatedTextureWakeUVs` | `Update` | `_MainTex` 动画 |
| `electricLight` | `Update` | 材质 `_FullLighting/_TextureChange/_ScrollSpeed/_ColorPhaseSpeed`，由父 Animator 状态 tag（"fast"/"slow"/"stop"）决定 |
| `LightPanel_Stage`、`LightPanel_Bridge` | `Update` | 关键字 `_EMISSION`、`_DetailAlbedoMap` |
| `SetRenderQueue`（`Awake`）、`SetRenderQueue_Custom`（`Update`） | | `material.renderQueue`（默认 3000） |
| `PAP.Assist.BillBoard`、`ActionGame.LookAtMainCamera`、`CameraLookAt`、`CameraLookObject(OnWillRenderObject)` | `Update` 等 | 朝向相机 |
| `Funly.SkyStudio.TimeOfDayController::Update` | 每帧 | `automaticTimeIncrement` 时推进 `skyTime`；`UpdateSkyForCurrentTime`：`RenderSettings.skybox`、`RenderSettings.fogColor`、`RenderSettings.sun`，天空材质的一大批量（`SkyCubemapKey`、`SkyUpperColorKey`…），日/月灯、`WeatherController`；`updateGlobalIllumination` 时 `DynamicGI.UpdateEnvironment` |
| `LuxWater.*`、`UnityStandardAssets.Water.*`、`UBER_GlobalParams` | 各自 | 第三方水体/全局参数（3.4） |
| `MirrorReflection` | `OnWillRenderObject` | 镜子（1.7） |

游戏代码对 `ReflectionProbe`、`Projector`、`WindZone`、`Cloth` 的 API **没有任何调用**（排除第三方命名空间后调用者为空）；这些如果存在，全靠场景序列化数据。

### 4.6 Studio 的地图与渲染设置

`Studio.Map`（单例，`DontDestroyOnLoad`）：

- `LoadMap(_no)` / `LoadMapCoroutine`：`Info.dicMapLoadInfo[_no]` 的 `bundlePath/fileName` → `Manager.Scene.LoadBaseScene`（协程版先加叠加场景 `"StudioWait"`）。`ReleaseMap`：`Scene.UnloadBaseScene`，然后 `systemButtonCtrl.ApplySky()`、`Studio.SetSunCaster(sceneInfo.sunCaster)`。
- `Reserve`（场景激活）：`mapRoot` = 名为 `"Map"` 的根物体；取 `SunLightInfo`、`MapSkyInfo`；设主相机清屏（1.4）；`sunType = RangeTimeZone()`（当前 `sunType` 在该地图没有对应 `Info` 时回落）；地图 23：`"pool_mob"`；地图 38/39：`"MapMobGroup"`。
- `set_sunType(v)`：`sceneInfo.sunLightType = v`；`sunLightInfo.Set(v, cameraCtrl.mainCmaera)`；`skyInfo.Change(v)`；`systemButtonCtrl.MapDependent()`。
- `get_mapEffectInfo`：当前时段的 `SunLightInfo.Info`。`MapDependent()`：光轴发光体显示"マップ依存"，`SunShaftsInfo.SetShaftsColor(info.sunShaftsColor)`，`FogInfo.SetEnable(sceneInfo.enableFog, true)`。
- `visibleOption`：`sceneInfo.mapOption` → `lstOption` 物体显隐。

`Studio.SceneInfo` 中带渲染设置的字段、默认值（`SceneInfo::Init` 常数）和应用者（都在 `Studio.SystemButtonCtrl` 各 `XxxInfo::UpdateInfo` 里，`Studio.Studio::Init / InitScene / LoadScene(Coroutine)` 会调 `SystemButtonCtrl::UpdateInfo`）：

| 字段 | 默认 | 应用 |
|---|---|---|
| `map`、`caMap`、`sunLightType`、`mapOption` | −1、—、0、true | `Studio.Map` |
| `aceNo`、`aceBlend` | 0、0 | `SystemButtonCtrl::SetACE`（`dicFilterLoadInfo[aceNo]` 的贴图 → `amplifyColorEffect.LutTexture`）；`BlendAmount = aceBlend` |
| `enableAOE`、`aoeColor`、`aoeRadius` | true、(180,180,180)、0.1 | `AmplifyOcculusionEffectInfo::UpdateInfo`：`aoe.enabled`、`Tint`、`Radius` |
| `enableBloom`、`bloomIntensity`、`bloomBlur`、`bloomThreshold` | true、0.4、0.8、0.6 | `BloomInfo`：`enabled`、`bloomIntensity`、`sepBlurSpread`、`bloomThreshold` |
| `enableDepth`、`depthFocalSize`、`depthAperture` | false、0.95、0.6 | `DOFInfo`：`enabled`、`focalSize`、`aperture` |
| `enableVignette` | true | `VignetteInfo`：`enabled` |
| `enableFog`、`fogColor`、`fogHeight`、`fogStartDistance` | false、(137,193,221)、1、0 | `FogInfo::UpdateInfo`：`RenderSettings.fog/fogColor/fogStartDistance`，`globalFog.enabled/height/startDistance` |
| `enableSunShafts`、`sunThresholdColor`、`sunColor`、`sunCaster` | false、(128,128,128)、(255,255,255)、−1 | `SunShaftsInfo`：`enabled`、`sunThreshold`、`sunColor`；`SetSunCaster` 设 `sunTransform`（−1 = 地图依存） |
| `enableShadow` | true | `SelfShadowInfo::Set`：`QualitySettings.SetQualityLevel(cur/2*2 + (on?0:1))` |
| `faceNormal`、`faceShadow` | false、false | 应用方法是空的 |
| `lineColorG`、`ambientShadow`、`lineWidthG`、`rampG`、`ambientShadowG`、`shaderType` | 见 3.1 | `EtcInfo` |
| `skyInfo`（`Enable`、`Pattern`） | false、0 | `SkyInfo::Apply/SetPattern`（1.4） |
| `cameraSaveData`、`cameraData[10]` | — | `CameraControl::Import`、机位槽 |
| `charaLight`（`LightInfo`：color、intensity、rot[2]、shadow） | 白、1、(0,0)、true | `CameraLightCtrl::Reflect` |
| `mapLight`（`MapLightInfo`，多一个 `type`，默认 1） | — | 字段存在；未见应用代码（`CameraLightCtrl` 只有 `lightChara`） |
| `background`、`frame` | ""、"" | `Studio.BackgroundCtrl::Load`（PNG → 背景板材质 `_MainTex`，`Reflect` 按相机 FOV/aspect/farClipPlane 重算背景板顶点）；`Studio.FrameCtrl::Load`（`UserData/frame/` 的 PNG → RawImage） |
| `bgmCtrl`、`envCtrl`、`outsideSoundCtrl` | — | 声音 |

Studio 灯光物体 `Studio.OCILight`：`Update()` 把 `OILightInfo{color, intensity, range, spotAngle, shadow, enable, drawTarget}` 逐项写到 Light（`shadow ? Soft(2) : None(0)`）；`AddObjectLight::Load` 按目标改 `Light.cullingMask`（1.1）；`SceneInfo.lightCount` 计数（`IsLightCheck/AddLight/DeleteLight`）。

---

## 5. H 场景影响画面的东西

| 项 | 内容 | 证据 |
|---|---|---|
| 场景构成 | `HSceneProc/<Start>`：没有 `ActionMap` 时给自己 `AddComponent<ActionMap>`（自由 H）；`BaseMap::Change` 加载地图；`Manager.Scene.GetRootGameObjects("H")`；角色 `CreateCharacter` 后 `SetParent` | 状态机调用序列 |
| 时段与灯 | 开场直接 `sunLightInfo.Set(type, ctrlCamera.thisCmaera)` + `UpdateCameraFog` + `skyInfo.Change`；从主游戏进入时 `actScene.Map.SetCycleToSunLight`；测试键 `SetDayTimeButton/SetEveningButton/SetNightButton` | 同上、字段名 |
| 相机灯 | `lightCamera`（相机子物体，只照 Chara 层，1.3）；UI 可调颜色/强度/方向（1.6） | 场景解码、`HSprite` |
| DOF | `dof = GetComponent<DepthOfField>()`，`dof.focalTransform = dofFocalTrs`；换位置界面和拖拽时关 | `<Start>`、2.3 表 |
| 地图显隐 | `SetConfig` 每帧：`mapRoot.SetActive(Config.HData.Map)`；关图时相机改清屏方式与背景色（`HData.BackColor`） | 1.3 |
| 遮挡隐藏 | `ctrlCamera.LoadVanishData("h/list/", "map_col_"+…)`、`SetSecretOpen`；`AllDoorOpenClose`、`AllDoorOpenCloseWithMap`（门的 Renderer 开关 + 动画） | `<Start>`、同名方法 |
| 地图家具 | `GetMapObject`（按 `MapObject.Kind` 或 `HPointData.objGroups/objTargets` 取椅子/桌子：名字含 `"isu"/"chair"/"desk"`，`SetActive`、`MeshCollider.convex/isTrigger`，记下原位置/旋转/层）、`SetMapObject`（`SetPositionAndRotation` 到 H 位置；可加载替代物体 `HSceneSpriteObjectCategory`）、`UndoMapObject`（还原） | 三方法 |
| 地图变体 | `MapChangeObject`：`mapVisibleState.Set`（秘密海滩）、`"gate_close"/"gate_open"/"gate_close_col"/"gate_open_col"` 开关；`"h_free"` 物体（自由 H 专用，`FindLoop`） | 同名方法、字符串 |
| H 点 | `"h/common/"` 下 `"HPoint_{0}"`、`"HPoint_Add_"` 预制体实例化；`H.HPointData::MoveOffset/ObjectOffset/BackupObjectOffset`；`ActionGame.Point.VisibleChange::Change` | `<Start>` |
| `MapSameObjectDisable` | **KKS 的 `HSceneProc` 里没有这个方法**（方法表里不存在）。等价职责分散在上面几行 | 方法表 |
| 角色位置 | `SetCharacterPositon`、`SetLocalPosition/InitLocalPosition`；`LateUpdate` 里 `ChaControl::SetPosition/SetRotation`、`ItemObject::SetTransform` | 同名方法 |
| 男性简易身体 | `SetConfig`：`male.ChangeSimpleBodyDraw(HData.SimpleBody)`（只改 `fileStatus.visibleSimple`）、`ChangeSimpleBodyColor(HData.SilhouetteColor)`（材质 `_Color`）、男方衣服/饰品/鞋的显示（`IsMaleClothes/IsMaleAccessoriesMain/Sub/IsMaleShoes` → `SetClothesState`/`SetAccessoryStateCategory`）；真正的显隐在 `ChaControl::UpdateVisible`（读 `Config.HData`、`visibleSimple`、`visibleSon`、`visibleSonAlways`、`visibleGomu` 等） | `SetConfig`、`UpdateVisible` 调用表 |
| 精液贴图 | `SiruPasteCtrl::Proc`（按动画状态名与 normalizedTime）→ `ChaControl::SetSiruFlags` → 下一帧 `ChaControl::UpdateSiru` 写 `_liquid*`（3.5） | 两类 |
| 乳头 | `HSceneProc::Update`：`rateNip` → `ChaControl::ChangeNipRate`（`fileStatus.nipStandRate`，置 `updateShapeBody`）；上限 `Config.HData.nipMax` | `Update` |
| 粒子 | `HParticleCtrl::Load`（把 ParticleSystem 预制体挂到指定骨骼）、`Play`（`Simulate` + `Play`）；由 `ObiCtrl::Proc` 触发 | 同名方法 |
| 流体 | `ObiCtrl::Proc`（读 `Config.HData`——对应 `SemenType`，推断；`ObiEmitterCtrl::Play`）、相机上的 `ObiFluidRenderer`、`objMetaball` + `FinalIKAfter::LateUpdate → MetaballShoot::ShootMetaBall / UpdateMeta::ConstMetaMesh`（Metaball 网格每帧重建，层 HScene/MetaballA/B） | 同名方法、层表 |
| 胸部摇动 | `YureCtrl::Proc → Active`（`ChaControl::playDynamicBoneBust`）与 `Shape`；`DynamicBoneReferenceCtrl::Proc`（`LateUpdate` 里调，按体型值改动骨参数） | 同名方法 |
| 视线/脖子 | `HMotionEyeNeckFemale/Male::Proc`（按动画状态切换眼/颈模式；`Config.HData.FemaleEyesCamera/FemaleNeckCamera…`） | `Update`、设置字段 |
| 手/接吻/道具 | `HandCtrl`（执行顺序 8000）；`HandCtrl/AibuItem::SilhouetteColor/Visible`；`HitReaction::LateUpdate`（FullBodyBipedIK 效果器）；`Lookat_dan`（执行顺序 6000，`LateUpdate` 让器官骨骼对准目标） | 同名方法 |
| IK | `lstMotionIK`、`FullBodyBipedIK`（取自 `animBody`）；`Illusion.Component.Correct.Process.IKBeforeProcess(7000)/IKBeforeOfDankonProcess(5500)/IKAfterProcess(10050)` | 字段、执行顺序表 |
| 其它开关 | `ReturnVisibleForHPointMove`/`GotoPointMoveScene`：切 `visibleAll`、道具显隐、`CameraEffectorConfig.useDOF`；`ChaInfo.hideMoz` | 同名方法 |
| 更新顺序 | `HSceneProc` 的执行顺序是 **12101**（在 FinalIK、NeckLook、EyeLook 之后，`ExpressionBone` 12150 / `DynamicBone_Ver02` 12200 / `DynamicBone` 12250 之前）。`Update`：`SetConfig` → 表情 → `HMotionEyeNeck*::Proc` → `HVoiceCtrl::Proc` → `HActionBase::Proc` → `ObiCtrl::Proc` → `SiruPasteCtrl::Proc` → `HSeCtrl::Proc` → …；`LateUpdate`：`DynamicBoneReferenceCtrl::Proc` → 位置 → `HActionBase::LateProc` → `ItemObject::LateUpdate` → `GomuRigidAwake` | `Update/LateUpdate` 调用序列 |

---

## 6. 改角色几何或材质的逐帧脚本

### 6.1 由 `Manager.Character` 驱动的 `ChaControl`

`Manager.Character::Update`（执行顺序 0）：先 `UpdateGlobalShader`（3.1），再 `foreach (ChaControl c in chaControls) c.UpdateForce()`。`Manager.Character::LateUpdate`：`foreach … c.LateUpdateForce()`。按 `chaControls` 列表顺序，逐个串行。另外三处会额外立刻调 `LateUpdateForce`：`ActionGame.CameraStateDefinitionChange::ModeChange / UpdateVisible`、`ChaControl::ChangeSettingMannequin`、`ChaControl/MannequinBackInfo::Restore`。

| 方法 | 写什么 | 驱动 |
|---|---|---|
| `ChaControl::UpdateForce` | `loadEnd` 才做：`UpdateBlendShapeVoice()`；`hiPoly` 时 `UpdateSiru(false)` | — |
| `UpdateBlendShapeVoice` | `fbsCtrl.SetVoiceVaule(v)`（嘴形开合）；并按 `fileStatus.mouthAdjustWidth` 调嘴部骨骼的 `localScale.x`（`FBSCtrlMouth::GetAdjustWidthScale`） | **音频**：读 `asVoice.isPlaying`，取值用到 `wavInfoData.GetValue(asVoice.time)`（预烘焙的波形表）和 `fbsaaVoice.GetAudioWaveValue`（实时取样）两条路；哪条优先是分支细节，未展开 |
| `UpdateSiru` | 3.5 | `siruNewLv` |
| `LateUpdateForce` | 依次：`UpdateVisible()`；`resetDynamicBoneAll` → `ResetDynamicBoneAll`；`updateShapeBody` → `UpdateShapeBody`；`updateShapeFace` → `UpdateShapeFace`；`UpdateAlwaysShapeBody()`；`UpdateAlwaysShapeHand()`；手/臂尺寸修正（`Manager.Character.enableCorrectArmSize/HandSize/HandTwoShotSize`，写参考骨骼的缩放）；`reSetupDynamicBoneBust` → `ReSetupDynamicBoneBust` + `UpdateBustSoftnessAndGravity`；`updateBustSize` → `dictBustNormal[*].Blend(...)`（**改胸部网格法线** `Mesh.normals`）；`CalcNip`（乳头参考骨骼按 `lossyScale` 反缩放）；嘴形相关骨骼修正（按 `headId`、`mouthPtn`）；`SetForegroundEyesAndEyebrow()` | 标志位 + 每帧 |
| `UpdateVisible`（1732 条指令） | 全身各部件的 `SetActive`（`YS_Assist::SetActiveControl`）：头/身体（`visibleAll`、`visibleHeadAlways`、`visibleBodyAlways`）、简易身体、器官（`visibleSon*`、`visibleGomu`、`hideMoz`）、舌头（`tongueState`）、**眼泪物体（按 `tearsLv`）**、头发（`CheckHideHair`）、衣服各部位与半脱状态（`clothesState`、`DrawOption/DrawSode`、`notBot/notBra/notShorts/hideShortsBot`）、遮挡乳头/下体的物体（`objHideNip/objHideKokan`）、鞋（`shoesType`）、饰品（`showAccessory`、`partsOfHead`）；需要时 `ChangeAlphaMask`（身体 alpha 遮罩） | `fileStatus`、`Config.HData`、当前场景名（`Manager.Scene.NowSceneNames`） |
| `UpdateShapeBody / UpdateShapeFace` | `sibBody/sibFace`（`ShapeInfoBase`）`.ChangeValue(...)` + `.Update()`：**写骨骼的局部位置/旋转/缩放**（`ShapeBodyInfoFemale::Update` 7280 条指令、`ShapeHeadInfoFemale::Update` 1411 条）；胸部形状遮罩 `disableBustShapeMask`、乳头挺立 `nipStandRate`、嘴形遮罩 `disableMouthShapeMask` | 卡片体型值 + 状态 |
| `UpdateAlwaysShapeBody` | `sibBody.UpdateAlways()`（`ShapeBodyInfoFemale::UpdateAlways`：修正骨骼的局部位置） | 每帧 |
| `UpdateAlwaysShapeHand` | `sibHand.UpdateAlways()`（手型形状混合） | `fileStatus.enableShapeHand` |
| `SetForegroundEyesAndEyebrow` | `ChaForegroundComponent::SetForeground`（推断：眉/眼透过刘海显示的开关；具体写了什么未展开） | `Config.EtcData.ForegroundEyes/ForegroundEyebrow` 与卡片 `foregroundEyes/foregroundEyebrow` |
| `UpdateBustSoftness / UpdateBustGravity` | `BustSoft::ReCalc` → `DynamicBone_Ver02::setSoftParams`；`BustGravity::ReCalc` → `setGravity` | 卡片 `bustSoftness/bustWeight/shapeValueBody` |

### 6.2 挂在角色层级上的独立组件

| 组件 | 回调（执行顺序） | 写什么 | 驱动 |
|---|---|---|---|
| `RootMotion.FinalIK.FullBodyBipedIK` 等（firstpass） | `LateUpdate`（9997–9999；`FingerRig` 10000；`IKExecutionOrder` 9996） | 骨骼变换 | 动画姿势 + 效果器目标 |
| `Illusion.Component.Correct.Process.IKBeforeOfDankonProcess / IKBeforeProcess / IKAfterProcess` | `LateUpdate`（5500 / 7000 / 10050） | 把修正目标 Transform `SetPositionAndRotation`（IK 目标的偏移修正），`noRestore` 以外会在帧末还原 | `BaseData.pos/rot` |
| `Illusion.Component.Correct.FingerCorrect` | `LateUpdate` | 手指骨骼 | 修正数据 |
| `Lookat_dan` | `LateUpdate`（6000） | 器官骨骼朝向（`Lookat_dan/LookAt::Update`） | 目标 Transform、体型值 |
| `HandCtrl` | `Update`（8000） | 道具显隐/颜色、图层混合 | 输入 |
| `HitReaction` | `LateUpdate`（0） | `FullBodyBipedIK` 手脚效果器偏移 | 触摸事件 + 时间 |
| `NeckLookControllerVer2`（+ `NeckLookCalcVer2`） | `LateUpdate`（**10100**，在 FinalIK 之后） | 颈/头骨骼旋转（`NeckUpdateCalc`：`CalcNeckBone/RotateToAngle`） | **目标位置**：`Start` 里 `target` 为空时取 `Camera.main`；模式号 `ptnNo`、`rate`；时间（插值曲线） |
| `EyeLookController`（+ `EyeLookCalc`） | `LateUpdate`（**10800**） | 眼球骨骼旋转；并开关辅助物体 | 同上：`Start` 取 `Camera.main`；`ptnNo`。`EyeLookCalc::Init` 会新建 `"n_cam_front" "n_cam_tc" "n_cam_tc_f" "n_cam_tl" "n_cam_tr"` 几个计算用空物体 |
| `EyeLookMaterialControll` | `Update`（0） | 眼睛材质 `_MainTex / _overtex1 / _overtex2` 的 **TextureScale/TextureOffset**（瞳孔位置）；`SetEyeRot` 写 `_rotation` | `EyeLookCalc::GetAngleHRate/GetAngleVRate`（即上一帧的视线角） |
| `EyeHightLightYure` | `FixedUpdate` | 高光贴图的 TextureOffset/Scale 抖动 | `UnityEngine.Random.Range` + 固定步长 |
| `FaceBlendShape` | `LateUpdate`（0） | `FBSCtrlEyebrow/Eyes/Mouth::CalcBlend` → `FBSBase::CalculateBlendShape` → **`SkinnedMeshRenderer.SetBlendShapeWeight`**；眨眼 `FBSBlinkControl::CalcBlink`；按视线上下左右修正睁眼上限（`EyeLookUpCorrect/DownCorrect/SideCorrect`） | **时间**（`TimeProgressCtrl` 表情过渡）、**随机**（眨眼间隔 `Random.Range`；`FBSCtrlMouth::AdjustWidthScale` 的随机嘴宽 `TimeProgressCtrlRandom`）、**音频**（`voiceValue`）、视线角 |
| `Morphing`（旧版脸，`MorphBlinkControl` 等） | `LateUpdate` | 同上的顶点变形版 | 同上 |
| `ExpressionBone` | `LateUpdate`（**12150**，2724 条指令） | 大量辅助骨骼（肩、上臂、肘、前臂、手、腿、大腿、膝…各有 `enableXxx` 开关）的局部位置/旋转，用来修正关节形变 | 当前骨骼姿势 |
| `DynamicBone_Ver02` | `LateUpdate`（**12200**） | 胸/臀粒子链骨骼；`OnEnable` 重置粒子 | 物理：`UpdateRate`、`Gravity`、`Force`、物体位移；时间 |
| `DynamicBone` | `Update`（初始化变换）+ `LateUpdate`（**12250**） | 头发/裙子/饰品链骨骼 | 物理 + 时间；**`CheckDistance` 读 `Camera.main` 的距离**（超出 `m_DistanceToObject` 就停算并复位） |
| `DynamicBone_Ver01` | `Update` + `LateUpdate`（0） | 同上（旧版） | 物理 + 时间 |
| `DynamicBoneCollider` 类 | — | 被上面读取 | — |
| `EliminateScale` | `LateUpdate`（**12300**） | 抵消父级缩放（读 `lossyScale` 与体型值） | 姿势 |
| `SkinnedCollisionHelper` | `LateUpdate`（10600） | 重算碰撞用网格顶点（`Mesh.vertices` 读写，CPU 蒙皮） | 姿势 |
| `FinalIKAfter` | `LateUpdate`（10900） | Metaball 发射与网格 | H |
| `ChaPVCopyComponent` | `LateUpdate` | `pv[i]` ← `bone[i]` 拷贝位置/旋转/缩放 | 姿势 |
| `ChaCustomHairComponent` | `Update` | 头发长度骨骼（`trfLength`）、颜色初始化 | `lengthRate`、初始化标志 |
| `CharaHInfoComponent`、`StudentCardControlComponent` | `Update` | 杂项 | — |
| `YureCtrl`（H）、`DynamicBoneReferenceCtrl`（H） | 由 `HSceneProc` 调 | 动骨开关/参数 | 动画状态、体型 |
| `ObiEmitterCtrl` | `LateUpdate` | 流体粒子渲染器开关 | 活动粒子数 |
| `Studio.FKCtrl`（10120）、`Studio.HandAnimeCtrl`（7000）、`Studio.GuideObject`（10150） | Studio | FK 骨骼、手势、操作轴 | 用户设置 |
| `MobAutoHideComponent` | `Update` | 路人显隐（4.5） | 是否有高模角色 |

完整的"`LateUpdate` 一帧内的先后"（按解码的执行顺序，数字小的先）：

```
-16000 UniRx.MainThreadDispatcher … -50 AssetBundleManager, -49 Sound, -48 Voice, -47 Manager.Scene
-2 ActionMap / BaseMap / Manager.Game      -1 Studio.CameraControl
0   （默认）Manager.Character（→ 所有 ChaControl.LateUpdateForce）、FaceBlendShape、HitReaction、
    DynamicBone_Ver01、CameraControl_Ver2、CameraEffectorConfig、所有图像效果 …
100 CinemachineBrain   200 SmoothDampFollowTarget   300 StrayTech.CameraSystem
5000 CrossFade   5500 IKBeforeOfDankonProcess   6000 Lookat_dan   7000 IKBeforeProcess / Studio.HandAnimeCtrl
8000 HandCtrl    9996–10000 FinalIK   10050 IKAfterProcess   10080 HSceneGuideObject / CustomGuideObject
10100 NeckLookControllerVer2   10120 Studio.FKCtrl   10150 Studio.GuideObject   10500 MirrorReflection
10600 SkinnedCollisionHelper   10800 EyeLookController   10900 FinalIKAfter
12100 HTest   12101 HSceneProc   12150 ExpressionBone   12200 DynamicBone_Ver02   12250 DynamicBone
12300 EliminateScale   12400 CorrectLightAngle
```

要点：`ChaControl.LateUpdateForce`（体型骨骼、显隐）在 **IK 之前**；视线/脖子在 IK 之后；`ExpressionBone` 和动骨在最后；H 相机控制器（顺序 0）在这些之前就摆好了相机，而 Action 相机（`CameraSystem` 300）也在 IK 之前。

---

## 7. 脚本执行顺序与更新驱动

- 带 `[DefaultExecutionOrder]` 的类（主程序集，Studio 相同）：`ChaCustom.CvsAccessory(13000)`、`Localize.Translate.UINonActiveter / UIFontBinder / UIBinder / UIBindDropdown(-1)`、`ItemShader(-5)`、`ChaShader(-5)`、`FadeCanvas(-100)`、`CustomScene(-1)`。firstpass 及 Cinemachine、Obi、PPv2、UniRx、UniTask、DOTween、Timeline、Vectrosity、UIParticle、UGUI、TMP 里都没有该属性。
- **真正的执行顺序表存在 `globalgamemanagers.assets` 的 4155 个 MonoScript 对象里**（`m_ExecutionOrder`，解码）。非零的共 63 个，见 6.2 末的列表；主程序与 Studio 两份数据文件里完全一致。上面带属性的类在 MonoScript 里记的是 0（抽查了 `FadeCanvas`、`CvsAccessory`、`CustomScene`、`ChaShader`、`ItemShader`、`UIBinder` 六个；推断：Unity 运行时再读属性生效）。
- 角色更新驱动：见 6.1（`Manager.Character::Update/LateUpdate` 遍历 `chaControls`，串行）。
- 时间：`TimeManager`（解码）：`fixedDeltaTime=0.02`、`maximumDeltaTime=0.3333`、`timeScale=1`、`maximumParticleDeltaTime=0.03`。

---

## 8. 文件里能看到的播放器 / 质量 / 图形设置

### 8.1 `boot.config`

主程序：`wait-for-native-debugger=0`、`vr-enabled=0`、`hdr-display-enabled=0`、`single-instance=`、`player-connection-debug=0`、`gc-max-time-slice=3`、`gfx-enable-gfx-jobs=1`（同目录有 `boot.config.bak_gfxjobs_20261111`，说明最后一行是后来加的）。Studio：前六行相同，**没有** `gfx-enable-gfx-jobs`。

### 8.2 `UserData\setup.xml`（当前值）

`Width=3840`、`Height=2160`、`Quality=2`、`FullScreen=true`、`Display=0`、`Language=0`。按 2.6：`Quality=2` 且 `SelfShadow=True` → 质量等级 4。

### 8.3 `UserData\config\system.xml`（当前值，`<Graphic>`）

`rampId=0`、`rampHId=0`、`shaderType=0`、`shadowDepth=0.4965854`、`lineDepth=0.5`、`lineWidth=0.2533415`、`SelfShadow=True`、`DepthOfField=False`、`Fog=True`、`Bloom=False`、`Vignette=False`、`AmplifyOcclus=True`、`SunShafts=True`。

其它与画面有关的节：`<Est>`：`Shield=True Map=True BackColor=0,0,0,1`；`<H>`：`SimpleBody=True VisibleSon=True VisibleBody=False SilhouetteColor=0,0,0,0.687 SemenType=1 IsMaleClothes/AccessoriesMain/AccessoriesSub/Shoes=True Shield=True Map=True BackColor=0,0,0,1 nipMax=0.5`；`<Etc>`：`Look=True ForegroundEyebrow=False ForegroundEyes=False hohoAka=True MaxCharaNum=25`；`<Act>`：`ToiletTPS=True`。

### 8.4 质量等级（解码 `globalgamemanagers` 的 QualitySettings，两个程序相同）

`m_CurrentQuality=4`，共 6 级：

| 序号 | 名字 | shadows | 阴影分辨率 | 投影 | 级联 | 阴影距离 | MSAA | shadowmaskMode | softVegetation |
|---|---|---|---|---|---|---|---|---|---|
| 0 | Performance | 2 All | 1 Medium | 1 StableFit | 4 | 50 | 2 | 0 | 0 |
| 1 | Performance No Shadows | 0 关 | 2 | 1 | 4 | 50 | 2 | 0 | 0 |
| 2 | Normal | 2 All | 2 High | 0 CloseFit | 4 | 120 | 4 | 0 | 0 |
| 3 | Normal No Shadows | 0 关 | 2 | 1 | 4 | 50 | 4 | 1 | 1 |
| 4 | **Quality** | 2 All | 3 VeryHigh | 0 CloseFit | 4 | 200 | **8** | 1 | 1 |
| 5 | Quality No Shadows | 0 关 | 0 | 1 | 4 | 50 | 8 | 1 | 1 |

各级共同：`pixelLightCount=4`、`shadowNearPlaneOffset=2`、`shadowCascade2Split=0.333`、`skinWeights=4`、`textureQuality=0`（全分辨率）、`anisotropicTextures=2`（强制开）、`softParticles=1`、`realtimeReflectionProbes=1`、`billboardsFaceCameraPosition=1`、`vSyncCount=1`、`lodBias=2`、`maximumLODLevel=0`、流式 mip 关。四级联分割：有阴影的三级为 (0.048, 0.116, 0.204) / (0.048, 0.136, 0.257) / (0.048, 0.136, 0.257)，无阴影级为 (0.067, 0.2, 0.467)。

所以"自阴影"开关 = 在同一画质档内切换"有阴影 / 无阴影"两个质量等级；画质档只由启动器的 `setup.xml` 决定，并且同时决定 MSAA 倍数（2/4/8）和阴影距离。

### 8.5 其它解码到的全局对象

- 场景表（BuildSettings）。主程序 17 个：0 Init、1 ConvertChaFileScene、2 Logo、3 CustomScene、4 Title、5 ADV、6 **Action**、7 **H**、8 **HProc**、9 HPointMove、10 HSceneResult、11 **FreeH**、12 EstheticScene、13 EstheticProc、14 OpeningScene、15 Uploader、16 Downloader。Studio 9 个：0 Init、1 StudioStart、2 **Studio**、3 StudioCheck、4 StudioExit、5 StudioNotification、6 StudioSceneLoad、7 StudioShortcutMenu、8 StudioWait。启动：`InitScene/<Start>`：`SetupData.Load()` → 主程序跳 `"ConvertChaFileScene"`，Studio 跳 `"StudioStart"`。
- GraphicsSettings（两程序相同）：8 个内置着色器槽 mode 全为 1（用内置）；`m_AlwaysIncludedShaders` 52 个；透明排序模式 0、轴 (0,0,1)；三个硬件档的记录都以 `(1, 1, 25 或 50, 0x01010001)` 重复。**推断**：各档 `renderingPath=1(Forward)`、HDR 相关位为开；但这一段的字段边界没有完全对上，不作为确定结论。旁证：Action 与 Studio 主相机自己写明 `renderingPath=1(Forward)`，且质量档启用 MSAA。
- 色彩空间（PlayerSettings 内）：**未解出**。

---

## 9. 主程序与 Studio 程序集的差别

两个 `Assembly-CSharp.dll`：6154240 与 6150144 字节，同日期。类型集合**完全相同**（各 6277 个类型，名字一一对应，Studio 命名空间在主程序里也有，游戏类在 Studio 里也有）。`Assembly-CSharp-firstpass.dll` 两边同为 732672 字节。

逐方法比对（指令数 + 操作码/操作数哈希），只有 47 个方法不同（含编译器生成的闭包），归并后是这 12 处：

| 方法 | 主程序 | Studio | 对渲染的意义 |
|---|---|---|---|
| `Manager.Character::UpdateGlobalShader` | 77 条 | **空（1 条）** | Studio 的全局着色器量只由 `SystemButtonCtrl/EtcInfo` 设（3.1） |
| `SunLightInfo::Set` | 77 条 | 69 条（不取 GlobalFog、AmplifyColorEffect） | 4.1 |
| `SunLightInfo/Info::SetFog / SetSunShafts / SetACE / SetAOE / SetBloomAndFlares / SetDOF / SetVignette` | 有实现 | **全空** | Studio 换时段不动后处理和雾 |
| `ChaControl::ChangeHohoAkaRate` | 35 条（看 `Config.EtcData.hohoAka`） | 27 条（不看） | 脸红在 Studio 不受设置影响 |
| `ChaControl::UpdateVisible` | 1732 条 | 1736 条 | 差 4 条指令，未逐条定位 |
| `ChaControl::LoadNoAsync`、`ChaControl/<LoadAsync>d__443::MoveNext`、`ChaControl::Initialize` | 861 / 1416 / 122 条 | 690 / 1225 / 118 条 | 加载流程不同（主程序多出一批对 Transform/GameObject 的闭包处理），未展开 |
| `ChaFile::LoadFile`、`ChaFile::SetCoordinateBytes`、`ChaFileControl::CheckDataRangeParameter`、`ChaFileStatus::MemberInit` | — | — | 读卡细节 |
| `ShapeHeadInfoFemale::Update` | 1411 条 | 1398 条 | 头部形状计算有小差别，未展开 |
| `Manager.Game::Initialize` | 多一次 `SaveData.GlobalData::Load` 及退出时保存 | 无 | 无关渲染 |
| `GameSetup.Setup::InitializeBeforeSceneLoad` | Addressables 实例化 `"Manager"`，完成后再实例化 `"Config"`、`"ExitDialog"`、`"ConfirmDialog"`、`"SaveLoad"`、`"CapFileView"` | 只实例化 `"Manager"` | 启动时常驻物体不同 |
| `InitScene/<Start>d__0::MoveNext` | 跳 `"ConvertChaFileScene"` | 另有 `"StudioStart"` | 入口场景 |

要问的几个类：`CameraEffector`、`CameraEffectorConfig`、`CameraEffectorColorMask`、`Studio.CameraControl`、`CameraControl_Ver2`、`BaseCameraControl_Ver2`、`Config.GraphicSystem`、`Config.GraphicSetting`、`Manager.Config`、`ChaShader`、`ItemShader`、`Studio.SystemButtonCtrl` 及其内部类、`Studio.Map`、`Studio.SceneInfo`、`Studio.CameraLightCtrl`、`MapSkyInfo`、`BaseMap`、`ActionMap`、`CorrectLightAngle`——**两边逐方法完全相同**（不在差异表里）。两份 `globalgamemanagers` 的层表、质量等级、脚本执行顺序、GraphicsSettings 也相同；`boot.config` 差一行（8.1）。

---

## 10. 没查到

1. **色彩空间（Gamma / Linear）**：在 PlayerSettings 二进制里，没有解。代码侧只看到 `AmplifyColorBase`、SCPE、LuxWater 读取 `QualitySettings.activeColorSpace/desiredColorSpace`，游戏自己不读不写。
2. **GraphicsSettings 的硬件档设置**（默认渲染路径、HDR 格式等）：字段边界没完全对上，只给了推断（8.5）。
3. **资源包里的一切**（`abdata` 未读）：地图场景里的灯（数量、类型、阴影、cullingMask、`SunLightInfo._targetLight` 是哪一盏）、每张地图每个时段 `SunLightInfo.Info` 的具体数值、`MapSkyInfo` 的 SkyProfile、地图自带的 RenderSettings / 光照贴图 / 光照探针 / 反射探针 / Projector、水体与天空组件摆在哪些地图；`camera/action.unity3d` 里的 `ActionCamera` 预制体（ADV/对话用，推断与 `level6` 中的同名物体同配置）、`camera/twoshoot.unity3d`；角色预制体上到底挂了第 6 节哪些组件、各自的序列化参数。
4. **相机上各效果的序列化参数值**（GlobalFog、AmplifyOcclusion 的采样数/强度、BloomAndFlares、AmplifyColor 的默认 LUT、SunShafts、Vignette、DOF、FlareLayer、`CameraEffectorConfig` 六个门控在场景里的实际值）：只解了组件顺序与启用标志，没有解各 MonoBehaviour 的字段。
5. **`ActionMap::CycleToType` 的跳转表**（哪个 `Cycle.Type` 对应哪个 `Info.Type`）：只看到返回值 0/1/2/3 与缺省 1。
6. **`HSceneProc::SetConfig` 里 `clearFlags` 的具体取值和条件**、`ConfigVanish`/`isConfigTargetTex` 精确对应的设置字段：读到了调用与所用的设置节，常数没有逐条展开。
7. **`TalkScene/<Setup>` 的完整相机流程**（1721 条指令）：只读了与相机有关的调用和常数，渲染到贴图的那台相机是哪一台是推断。
8. **Studio 角色灯是否随相机**：按 IL 与场景层级推断为不随相机（1.4），未用运行结果核对。`SceneInfo.mapLight` 没找到应用代码。
9. **`ChaControl::UpdateVisible`、`LoadNoAsync/LoadAsync`、`ShapeHeadInfoFemale::Update` 在两个程序集间差异的具体内容**。
10. **带 `[DefaultExecutionOrder]` 的类在运行时的实际顺序**：MonoScript 里记 0，是否由属性在运行时生效是推断。
11. `CustomScene`（角色编辑）场景的相机没有解码；`Esthetic.*` 只看了相机链。
12. `ChaForegroundComponent::SetForeground`、`ChaControl::ChangeAlphaMask`、`DrawOption/DrawSode` 等显隐细节的具体材质写入没有展开。
13. 问题里提到的几个名字在 KKS 里不存在：`HSceneProc::MapSameObjectDisable`、`ChangeTearsRate`（眼泪是 `tearsLv` + `UpdateVisible` 开关物体）、`skinGlossRate`（实际是 `ChaFileStatus.skinTuyaRate` → `_SpecularPower`）、`ActionScene.CameraState` 字段（实际是属性 `get_CameraState` 返回 `cameraStateDefinitionChange`）、`Studio.CameraLightCtrl` 里的地图灯。

---

## 附：给设计者的要点

1. **三种模式的主相机都不是代码建的**，而是场景文件里摆好的物体，带同一条 10 级内置后处理链（顺序见 2.1）。独立渲染器要自己按这个顺序挂组件，并自己担起 `CameraEffectorConfig::Update`（每帧把 `system.xml` 的六个开关写到 `enabled`）和 `BaseMap::Update`（每帧 `RenderSettings.fog = 设置.Fog`，前提是地图自带雾）这两件事。
2. **每台主相机都有一盏只照 Chara 层（第 10 层）的白色平行光**：H 和 Action 里是相机子物体（Action 里还会被 `CorrectLightAngle` 改成跟随唯一高模角色的头部朝向），Studio 里是独立物体、由场景的 `charaLight` 角度控制。地图自己的灯在地图场景里，由 `SunLightInfo` 按时段改颜色/角度/强度。
3. 时段切换的唯一入口是 `SunLightInfo::Set(type, camera)` + `MapSkyInfo::Change(type)`：物件显隐、主光、环境三色、线性雾、六个后处理的参数、LUT、背景图。Studio 版只做前三项和背景图。
4. 全局着色器量只有 5 个：`_RampG`、`_KanoVerShift`、`_ambientshadowG`、`_LineColorG`、`_linewidthG`。主程序每帧比对设置后更新；Studio 在读场景时设，且 `_ambientshadowG` 的算法与主程序不同。
5. 画质：`setup.xml` 的 Quality（0/1/2）× 自阴影开关 → 6 个质量等级之一；当前是等级 4（MSAA 8×，阴影距离 200，4 级联，VeryHigh）。没有任何代码设 `targetFrameRate`；`vSyncCount=1` 来自质量等级。
6. 角色每帧必须保持运行（或烘焙）的东西按顺序是：`ChaControl.UpdateForce`（嘴形音频、精液材质）→ `LateUpdateForce`（显隐、体型骨骼、胸部法线）→ IK → 脖子/视线（目标默认是 `Camera.main`）→ `ExpressionBone` → 动骨（`DynamicBone` 还按到 `Camera.main` 的距离停算）。眨眼、嘴宽、高光抖动用了 `UnityEngine.Random`，想逐帧复现要固定随机种子。
