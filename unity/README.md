# unity：统一着色器的 Unity 工程

`unity\KKSUnified` 是一个 Unity 工程，里面只有着色器源码和一个打包脚本。它的用途只有一个：把这些着色器编译并打成一个
着色器包（AssetBundle，Unity 的资源打包格式）`kks_unified.unity3d`，由插件在游戏运行时加载，用来替换游戏里人物和场景的材质。
这些着色器统称「统一着色器」，着色器名都以 `KKSUnified/` 开头。

## 为什么需要一个 Unity 工程

游戏运行时不能编译着色器源码，只能加载 Unity 编辑器预先编译好的包，而且要用与游戏相同的 Unity 版本来打。
所以这里放一个最小的工程，让 Unity 以批处理方式（不开界面）把着色器打包。平时不需要打开 Unity 编辑器。

| 项目 | 内容 |
|---|---|
| Unity 版本 | 2019.4.9f1（`ProjectSettings\ProjectVersion.txt`），与游戏一致 |
| 产物 | `bin\KKS_RTBridge\kks_unified.unity3d` |
| 谁加载它 | `managed\UnifiedShading.cs` 的 `EnsureLoaded`：用 `AssetBundle.LoadFromMemory` 读进内存，只收名字以 `KKSUnified/` 开头的着色器，并登记进 Material Editor |
| 色彩空间 | 必须是 Linear，打包脚本会强制。Gamma 下整个画面蒙一层灰 |

## 哪些进仓库

| 路径 | 是否跟踪 | 说明 |
|---|---|---|
| `KKSUnified\Assets\KKSUnified\Shaders\` | 是 | 全部着色器源码（`.shader`、`.cginc`）和 Unity 的 `.meta` 文件 |
| `KKSUnified\Assets\KKSUnified\LICENSE_KKShadersPlus.txt` | 是 | 上游许可证，见最后一节 |
| `KKSUnified\Assets\Editor\KKSUnifiedBuild.cs` | 是 | 打包入口 `KKSUnifiedBuild.Build` |
| `KKSUnified\ProjectSettings\`、`KKSUnified\Packages\` | 是 | 工程设置和包清单 |
| `KKSUnified\Library\`、`Logs\`、`Temp\`、`obj\`、`UserSettings\`、`*.csproj`、`*.sln` | 否 | Unity 生成的缓存和本机文件，可以删，下次构建重新生成（`Library` 里有着色器编译缓存，删了下次要全量重编） |
| `vendor\` | 否 | 上游 KKShadersPlus 的原样副本，仅供对照；需要时按 `THIRD_PARTY.md` 里的地址自己取 |

## 怎么构建

在仓库根目录运行（脚本说明在 `build_shaders.ps1` 开头的注释里）：

```
.\build_shaders.ps1 -Unity "<Unity 2019.4.9f1 的 Unity.exe>" -Game "<测试副本>"
.\build_shaders.ps1 -Install     # 另外复制进测试副本的插件目录；游戏开着也能装
.\build_shaders.ps1 -Workers 1   # 只用一份 Unity（默认 4 份工程副本并行编译）
.\build_shaders.ps1 -Release     # 发布包：不含 Shaders\Liquid\ 下的着色器
```

过程：脚本先把工程复制成几份（`obj\unity_workers`），每份编译一组着色器，编译结果汇入本工程的 `Library\ShaderCache`；
然后在本工程里调 `Unity.exe -batchmode -executeMethod KKSUnifiedBuild.Build`，把 `Shaders\` 下所有着色器打成一个包。

- Unity 编辑器要先由使用者自己激活一次（个人版许可即可），批处理才能用。日志在 `obj\unity_build.log`。Unity 的着色器错误不一定让进程失败，脚本会在日志里查 `Shader error in`。
- 验证：游戏日志里的 `Unified shading: N shaders loaded from kks_unified.unity3d`；运行中按 `[Unified shading] Reload shaders`（默认 Ctrl+Shift+Home）重新载入新包。

## Shaders 目录导览

路径相对 `KKSUnified\Assets\KKSUnified\Shaders\`。共 36 个 `.shader`。`.shader` 文件本身大多只有属性声明和各个通道（pass）的
编译指令，着色逻辑在它 `#include` 的 `.cginc` 里；多数通道的入口函数就叫 `vert` 和 `frag`。

人物着色器（由 KKShadersPlus 改写，保留原着色器的属性布局，所以人物卡和 Material Editor 的参数照样生效）：

| 目录 | 着色器 | 给什么用 |
|---|---|---|
| `Skin\` | `SkinPlus`、`SkinPlusReflect`、`SkinPlusTess`、`SkinPlusTessReflect` | 身体和脸的皮肤（Tess 是曲面细分变体，Reflect 是带反射的变体） |
| `Hair\` | `HairPlus`、`HairFrontPlus` | 头发、前发 |
| `Item\` | `MainOpaquePlus`、`MainAlphaPlus` 及其 `Tess` 变体，`MainItemPlus`、`MainItemAlphaPlus` | 衣服、饰品、道具（不透明 / 半透明） |
| `Eye\` | `EyePlus`、`EyeWPlus`、`FaceOverlayPlus` | 虹膜、眼白、脸上的叠层（眼线、眉毛等） |

场景与相机（自己写的，都在 `Room\`）：

| 着色器 | 给什么用 |
|---|---|
| `RoomStandard`、`RoomBlend` | 房间和道具的实心表面、受光的半透明表面；共用 `RoomSurface.cginc` |
| `RoomFoliage`、`RoomFoliageBillboard` | 植被、远景广告牌树 |
| `RoomWater`、`RoomOverlay` | 水面；不受光的效果（光晕、粒子等） |
| `SkyDome`、`PhysicalSky` | 天幕、物理天空（云在 `KKSUClouds.cginc`，光追一侧的 HLSL 也包含这个文件） |
| `CameraExposure`、`CameraTonemap`、`CameraBloom` | 相机后处理：曝光、影调曲线与调色、泛光 |
| `ProbeBacking` | 测量水面材质外观时垫在下面的单色平面 |

其他领域放在这里的着色器：

| 着色器 | 给什么用 |
|---|---|
| `Skin\SkinDiffusion` | 皮肤次表面散射的屏幕空间扩散（配合 `SkinPlus` 的 `KKSUSKINIRRADIANCE` 通道） |
| `Skin\SkinLiquidOverlay`、`Skin\ObiFluid` | 合成 SkinEffects 模组画在皮肤上的液体贴图；给游戏原有 Obi 流体用的着色 |
| `Skin\PubicStrands`、`Skin\PubicHairRT` | 阴毛发丝的绘制；给光追用的发丝管状几何的材质 |
| `Liquid\LiquidSurface`、`Liquid\LiquidDebug` | 液体模拟的表面着色和调试点。发布包不含 |
| `MotionVectors`（名字是 `Hidden/KKSUnified/MotionVectors`） | 运动矢量通道，人物着色器用 `UsePass` 引用，供超分使用 |
| `Item\AlphaStats`（名字是 `KKSUnified/Hidden/AlphaStats`） | 统计一张贴图有多少半透明，供材质规则使用 |

`.cginc` 按职责分组：

| 分组 | 文件 | 内容与可搜索的入口 |
|---|---|---|
| 读光追结果 | `KKSULights.cginc` | 灯光列表、可见性、半分辨率结果的取样：`KKSU_LightVisibility`、`KKSU_HalfSizeWeights` |
| 人物公共部分 | `KKSUnified.cginc` | 全局控制量、按风格分程序的宏（`KKSU_STYLE_VARIANTS`、`KKSU_CHARA_PHYSICAL`、`KKSU_CHARA_REALISTIC`）、物理着色 `KKSU_ShadePhysical`、描边光 `KKSU_OutlineLight` |
| 皮肤 | `KKSUSkin.cginc`、`Skin\KKP*.cginc` | 次表面散射与反射率（`KKSU_SkinScattered`、`KKSU_SkinIrradianceAt`）；`Skin\KKPSkinFrag.cginc` 是皮肤的片元着色，`KKPNormals.cginc` 含皮肤表面起伏，`KKPSkinIrradiance.cginc` 是散射预通道（入口 `fragIrradiance`） |
| 头发 | `Hair\KKPHair*.cginc`、`Hair\KKSUHairStrands.cginc` | 头发的顶点 / 片元；程序化发丝（`KKSU_FibreWay`） |
| 衣服与道具 | `Item\KKPItem*.cginc`、`KKSUCloth.cginc`、`KKSUClothWet.cginc` | 道具的片元；薄纱类织物；被液体浸湿后的外观 |
| 液体光学 | `KKSULiquid.cginc`、`KKSULiquidOptics.cginc` | 读湿度图集；浑浊液膜盖在表面上的颜色，皮肤、衣服、头发共用一份 |
| 场景表面 | `Room\RoomSurface.cginc` | 房间表面的 `vert` / `frag` |
| 杂项 | `KKSUMipBias.cginc`、`KKPDisplace.cginc`、`KKPReflect.cginc`、`KKPEmission.cginc`、`KKPVertexLights*.cginc` | 超分时的贴图 mip 偏移；位移、反射、自发光、顶点光 |

三种风格（二次元 / 写实 / 拟真）共用一份源码，按 `multi_compile` 关键字编出不同程序。写实和拟真的画面是锁定的，改之前读 `docs\open\着色器与风格.md` 的约束。

## 已知的坑

- **前向通道贴着编译器的栈上限。** 皮肤 Forward 通道的片元程序约 540 KB 字节码，已在 Unity 着色器编译器的栈上限边缘；
  再加几行，编译器就以 `0xc00000fd` 崩溃。出处：`Skin\KKPSkinIrradiance.cginc` 和 `KKSUMipBias.cginc` 里的注释，
  以及 `docs\open\着色器与风格.md` 的约束表。往人物公共的 `.cginc` 里加东西后，要确认每个着色器都还编得过。
- **自己加的属性一律用 `_KKSU_` 前缀，着色器之间互换走 `UnifiedShading.ChangeShader`。** 直接给 `material.shader` 赋值会丢掉未声明的属性值。
  更多写新着色器前要知道的事在 `COMPAT.md` 第十一节。
- **着色器包和插件要来自同一份源码。** 合并别人的改动后如果 `unity\` 有变化，必须重打包；改公共头文件会触发全量重编，耗时以分钟计。

## 来源与许可证

人物着色器派生自 xukmi 的 KKShadersPlus（MIT）。许可证在 `KKSUnified\Assets\KKSUnified\LICENSE_KKShadersPlus.txt`，分发源码或打好的包时必须带上；总表见根目录 `THIRD_PARTY.md`。
`KKP` 开头的 `.cginc` 沿用上游的文件名（逐文件的改动量未核实），`KKSU` 开头的是本项目新写的。
