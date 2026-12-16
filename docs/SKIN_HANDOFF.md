# 皮肤优化交接：入手点、现状、约束

!!! note "部分内容已被取代"
    这是 2026-11-01 皮肤线开工前的交接。第 2 节的“占位近似”表、第 4 节的入手建议和文中的行号，已被之后的实现取代
    （屏幕空间次表面散射、分层高光、光追透光等）；第 1 节的调用链和第 3 节“着色器里能拿到的光照输入”仍可参考。
    现状见 [领域指南：皮肤](open/皮肤.md)。

给接手人物皮肤（尤其手臂和脸）的工具或 Agent。先读 `docs/ARCHITECTURE.md` 第 4–6 节（单位、光照规则、调试视图）。
皮肤属于阶段 2（人物观感）；阶段 1 的场景光照仍在同时进行，**共享的物理部分不要改坏**（见第 6 节）。

## 1. 皮肤从哪里画出来（调用链）

```
游戏的皮肤材质（KK 原版 / KKUTS / V+）
  └─ UnifiedShading.SwitchToUnified()          managed/UnifiedShading.cs:768 附近  换成 KKSUnified/SkinPlus*（脸也是 SkinPlus）
       └─ ClassFor()                            managed/UnifiedShading.cs:173      类别：脸 = 2（ClassFace），身体皮肤 = 1（ClassSkin）
       └─ PrepareFace()                         managed/UnifiedShading.cs:815      脸：_KKSU_IsFace = 1，脸部遮罩（KK 默认 cf_face_00_md2）
       └─ TrackHead() / UpdateHeads()           managed/UnifiedShading.cs:982 / 1057  每个角色的头部朝向 → 材质的 _KKSU_HeadForward
  └─ Skin/SkinPlus.shader（+ Reflect / Tess / TessReflect 三个变体，Forward 通道 + Outline 描边通道）
       └─ Skin/KKPSkinFrag.cginc  frag()        第 20 行起：读贴图、法线、细节遮罩、线稿，第 109–139 行拼 KKSUSurface
            s.albedo      = GetDiffuse()（KK 的颜色遮罩 + 叠加，Skin/KKPDiffuse.cginc）
            s.normal      = 法线贴图 + 液体法线，NormalAdjust（Skin/KKPNormals.cginc）
            s.drawnShadow = 手绘阴影（细节遮罩 G、线稿遮罩），只压暗间接光
            s.specMask    = 细节遮罩 R × _SpecularPower
            s.faceMaskG/B = 脸部遮罩（压平法线 / 挡投影）
            s.lines       = 线稿
       └─ KKSU_ShadeAnime(s)                    KKSUnified.cginc:615   统一光照 + “人物按房间着色”开时转到物理着色
            └─ KKSU_ShadePhysical(s, c, face)   KKSUnified.cginc:376   ← 皮肤的主要改动点
       └─ 描边通道：KKSU_OutlineLight()         KKSUnified.cginc:538   描边吃场景光
眼睛：EyePlus.shader / EyeWPlus.shader → KKSU_ShadeEyePhysical()  KKSUnified.cginc:570
```

## 2. KKSU_ShadePhysical 里现有的皮肤近似（都是“占位”，阶段 2 要换）

| 位置（KKSU_ShadePhysical 内） | 现在的做法 | 问题 |
|---|---|---|
| `wrap = skin ? (0.3, 0.12, 0.06)` | 皮肤的 Lambert 带按通道的包裹（红光绕过明暗交界最远） | 很粗的次表面散射近似，和曲率、光的方向无关 |
| `shadowed = skin ? pow(vj, (0.6, 1.0, 1.1))` | 阴影边缘偏红：可见性 vj 按通道取不同指数 | vj 是屏幕空间、几厘米宽的半影比例，真实的红边只有几毫米；结果是整片橙红（忍冬的鼻子、胸口、手臂阴影边） |
| `indirectAlbedo = skin ? pow(diffColor, 1.35)` | 散射光下皮肤颜色加深 | 经验值 |
| `KKSU_ClassSmoothness`：皮肤 0.45 | 单个 GGX 高光，F0 0.04 | 真实皮肤是两层高光（油脂 + 角质）+ 毛孔遮蔽 |
| `face`：法线往头部朝向弯（`_KKSU_FaceNormal × faceMaskG`） | 动漫脸网格没有脸颊和鼻子的起伏，按头的朝向整体受光 | 写实方向需要别的处理（见第 4 节） |
| `fresnelEnv` 里 `nv` 下限 0.25 | 布料法线贴图在掠射角不全反射 | 对皮肤边缘的菲涅尔偏弱 |

`KKSUSurface` 的定义在 `KKSUnified.cginc:130`，加字段要同时在 `KKSU_NewSurface()` 初始化。

## 3. 着色器里能拿到的光照输入（不用改原生就能用）

- 灯光列表：`KKSU_LightAt(i, pos, out toLight)`（`KKSULights.cginc`），前四盏灯有逐像素光追可见性
  `KKSU_SurfaceVisibility(uv, pos)`（全分辨率，已做时间累积和半影平均）；第 5–8 盏灯已经在间接光里。
- 间接光：`KKSU_SampleIndirectN(uv, valid, n, r, out aroundR)`（`KKSUnified.cginc:292`）：按自己的法线 n 取半分辨率间接光
  （方向性因子），r 方向的环境光给粗糙反射用。
- 遮蔽：`KKSU_SampleAO(s)`；光追反射：`KKSU_RTReflection(uv)`；头部能接收到的光：`_KKSU_HeadReach`（前发等不在深度图里的面用）。
- 屏幕坐标：`s.screenUV`（没有阴影坐标时由世界坐标算，`KKSU_ScreenUVOf`）；视深 `kksu_EyeDepth`。
- 曝光：结果最后乘 `KKSU_UnifiedExposure()`，再过 `KKSU_Highlights()`。
- **缺的**：没有半影宽度 / 遮挡物距离（只有可见性比例）；没有曲率；没有 G-buffer（前向渲染，皮肤像素没有单独的漫反射 / 高光缓冲）。

## 4. 建议的入手方向（按改动范围从小到大）

1. **阴影边缘的红**（只改着色器）：把 `pow(vj, (0.6,1,1.1))` 换成只在“真正的半影边”上偏红。可用 `KKSU_SurfaceVisibility`
   周围的梯度（几个像素内可见性的变化率，换算成世界尺度）估计半影宽度，红边宽度按毫米限制；或用 Penner 的预积分
   半影查找表（penumbra width × 曲率）。
2. **预积分皮肤散射**（只改着色器）：Penner 的 pre-integrated skin：按曲率（`length(fwidth(n)) / length(fwidth(worldPos))`）和 n·l
   查一张 2D 查找表代替 wrap。查找表可在着色器里解析拟合，或做成贴图放进包里（`KKSUnified/Assets` 下，打包脚本会带上）。
3. **双层高光 + 毛孔遮蔽**（只改着色器）：两个 GGX 粗糙度（如 0.3 / 0.6）按 0.15 / 0.85 混合（Kelemen-Szirmay-Kalos 风格），
   细节遮罩 R 已有高光遮罩可当油脂分布。
4. **屏幕空间次表面散射**（着色器 + 托管）：Jimenez 的可分离 SSS。需要皮肤像素的漫反射单独输出（多渲染目标或模板标记）和
   一个后处理（参考 `RtBridgePlugin.cs` 里相机命令缓冲的写法：曝光三角形 `_exposureBuffer`、胶片曲线 `_tonemapMaterial`）。
5. **光追里皮肤的颜色**（原生 + 托管）：统一光照下光线打到人物时，颜色来自人物材质的“颜色副本”（主贴图 × 颜色遮罩，
   0.8.6 起由 `RtBridgePlugin.cs` 约第 4885 行 `RTB_SetMaterialColor` 传入；原生 `RtShaders.hlsl` 的 `SurfaceAlbedo` / `BounceAlbedo` /
   `HitRadiance`），再乘灯光（一条阴影光线）和探针。所以皮肤对周围（手臂贴身处、下巴对脖子）的暖色反弹已经有，但只在半分辨率
   间接光里，而且光线看到的皮肤是不透光的漫反射面。要让反弹更像皮肤（散射后的颜色、能量），从 `BounceAlbedo` 和人物的
   颜色副本入手。（`HitRadiance` 里 `return Bounce.rgb * RoomParams.z` 那段只在非统一光照的旧模式下走。）
6. **光追次表面（随机游走）**（原生，最重）：在 `RtShaders.hlsl` 加一个皮肤专用的光线生成器，从皮肤像素往网格内部走几步。
   人物网格不封闭（衣服、头发、部件分开），要先评估可行性。

脸和手臂的具体注意：
- **脸**：KK 脸网格是平的，靠法线弯曲 + 手绘阴影（脸部遮罩）。写实化时要决定是否保留“往头部朝向弯”（`_KKSU_FaceNormal`），
  以及腮红、鼻影这些画进贴图的颜色在物理光照下会不会重复。忍冬的鼻子在半影里整片橙红是第 2 节第二行的问题。
- **手臂**：蒙皮法线来自 `native/Skin.hlsl`（GPU 蒙皮，带平滑法线），着色器里的法线来自 Unity 自己的蒙皮。手臂贴身处缺接触阴影时，
  看调试视图 2（遮蔽）和 17（灯的可见性）；皮肤对皮肤的暖色反弹见第 4 节第 5 条（已有，半分辨率）。

## 5. 托管侧的接口（C#）

- `UnifiedShading.cs`：类别 `ClassFor`、`PrepareFace`、头部朝向、全局量（`_KKSU_FaceNormal`、`_KKSU_GI`、预设
  `UnifiedPresets.cs` 的每类参数 `_KKSU_ClassA..D`，物理着色基本不用这些行）；材质日志 `LogCharacterMaterial`（`RtBridgePlugin.cs`）。
- `RtBridgePlugin.SendCharacterSurface()`（约第 4760 行）：每个人物材质给光追的光滑度 / 金属度（按类别），`RTB_SetMaterialSurface`。
- 配置：`[Unified lighting] Characters shaded as the room`（物理着色总开关，关掉回到旧的动漫着色路径 `KKSU_ShadeAnime` 后半）。
- 新增全局量：在 `UnifiedShading.ApplyGlobals()`（`UnifiedShading.cs:273`）或 `RtBridgePlugin` 里 `Shader.SetGlobalFloat/Vector`，
  着色器里声明同名变量。

## 6. 约束（改皮肤时不能破坏）

- **几何规则**：不能给人物加专用补光或保底亮度；暗处就是暗的，靠场景光（直射 + 天光 + 反弹）。
- **统一着色对齐**：`KKSU_ShadePhysical` 的非皮肤部分（布料、通用的直射 / 间接 / 反射组合）和房间 BRDF 保持一致。改共享部分后跑
  `cal_twin` + `cal_twin_swap`，`chart_check.py` 的“互换对照平均”要在 ±0.05 档内。皮肤专用的改动放在 `skin` 分支里。
- 结果最后都要乘 `KKSU_UnifiedExposure()`，不能自己定亮度；描边走 `KKSU_OutlineLight`。
- 只在 G 盘副本实验；装 DLL 时游戏要关，装着色器包不用；看 `obj/unity_build.log` 的 “Shader error”。

## 7. 测试

- 近景：`cal_freeh_swim`（自由H 夜、灯笼照明、胸口和手臂的半影、带调试视图）、`dx_angelina_hair`（脸、头发）、
  `02_freeh_angelina`、`01b_freeh_vulpisfoglia_noon`（白天室内）。
- 合影：`c1_minshuku_cmp`、`c2_pool_cmp`（日夜、正面侧面），原版对照在 `renders/20261029_185759`。
- 对比图：`python tools/rtbot/compare_sheet.py <输出> "原版=…" "改前=…" "改后=…"`。
- 调试视图 3 / 14 / 15 / 16 / 17 对皮肤最有用；看图要原尺寸裁切。
