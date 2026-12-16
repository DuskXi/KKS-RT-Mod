# KKS RT Bridge 内部文档：结构、数据流、约定与经验

!!! note "部分内容已被取代"
    第 3 节的灯表“最多 8 盏”现为 16 盏；第 4 节的“相机曝光 0.6，固定”现为眼睛适应（拟真风格是相机测光）；
    第 8 节的并行分工表是 2026-11-01 的安排。其余的结构、单位约定、调试视图和经验仍适用。
    现状见 [领域指南：光照与光追核心](open/光照与光追核心.md)。

写给接手这个项目的人或 Agent。版本记录和逐版细节在 `README.md`，待办在 `TODO.md`，卡片兼容在 `COMPAT.md`，
皮肤优化的交接见 `docs/SKIN_HANDOFF.md`。本文写的是“它是怎么工作的、为什么这样做、踩过哪些坑”。

## 1. 一句话

恋活 Sunshine（Unity 2019.4，D3D11）旁挂一个 D3D12 / DXR 设备做光线追踪：C# 插件每帧把场景（房间网格、蒙皮人物、
灯光、相机、深度）交给原生 DLL；原生 DLL 追踪阴影、遮蔽、间接光、反射，结果以 D3D11 / D3D12 共享纹理交回 Unity；
游戏里的材质被换成我们自己的着色器包（KKSUnified），这些着色器读光追结果着色。人物和房间用同一套物理着色
（“统一着色”），光只按几何到达，没有给人物单独的补光。

## 2. 目录与三层

| 层 | 位置 | 主要文件 |
|---|---|---|
| 原生（D3D12 / DXR） | `native/` | `RTBridge.cpp`（设备、资源、加速结构、派发、导出给 C# 的 `RTB_*` API）、`RtShaders.hlsl`（全部光线追踪着色器）、`Skin.hlsl`（GPU 蒙皮计算着色器） |
| 托管（BepInEx 插件） | `managed/` | `RtBridgePlugin.cs`（场景收集、灯光列表、曝光、天空、水、材质光学、面板、日志）、`UnifiedShading.cs`（人物材质换成 KKSUnified、类别、脸、眼睛、叠加层）、`UnifiedPresets.cs` |
| Unity 着色器包 | `unity/KKSUnified/Assets/KKSUnified/Shaders/` | `KKSULights.cginc`（灯光列表、可见性、半分辨率取样、方向性间接光）、`KKSUnified.cginc`（人物表面结构、物理着色、描边光、眼睛）、`Room/*`（房间、植被、水、天空、相机曝光 / 色调映射）、`Skin/` `Item/` `Hair/` `Eye/`（从 KKShadersPlus 改来的人物着色器） |
| 工具 | `tools/rtbot/` | 渲染机器人 `RtBot.cs`、`run_jobs.ps1`、任务 `jobs/*.txt`、`chart_check.py`（色卡 / 灰球 / 孪生球定量）、`compare_sheet.py`（对比图） |

构建：`build.ps1 [-Install]`（dxc 编译 HLSL → 原生 DLL → 托管 DLL；安装要求游戏关闭，DLL 会被锁）、`build_shaders.ps1 [-Install]`
（Unity 2019.4.9 批处理打包，**游戏开着也能装**，下次启动或 Ctrl+Shift+Home 生效；Unity 的着色器错误不会让构建失败，要查
`obj/unity_build.log` 里的 “Shader error”）、`tools/rtbot/build_bot.ps1 [-Install]`。实验只在 G 盘副本（`<测试副本>`），D 盘不动。

## 3. 每帧数据流

1. **C# 收集**（`RtBridgePlugin.Update` / `LateUpdate`）：房间网格（按层、范围 100 m）、人物（`ChaControl` 的蒙皮网格 → 原生做
   GPU 蒙皮，带法线）、灯光列表（`SendRoomLights`：最多 8 盏，物理灯按流明、太阳 / 月亮按勒克斯，乘场景倍率）、天空
   （`SendRoomAmbient`：物理天空或地图环境色）、相机矩阵、深度（游戏深度图复制成共享纹理）。
2. **原生派发**（`RTBridge.cpp` 里每帧一串 `DispatchRays`，阶段之间全局 UAV 屏障）：
   - `ShadowRayGen`（全分辨率）：太阳的阴影遮罩 + 前四盏灯的可见性（半影自适应 2 → 16 条光线）→ `LightRaw` 和 `LightMask`；
   - `LightTemporalRayGen`：可见性时间累积（重投影 + 3×3 限幅，约 9 帧）→ `LightMask`；
   - `AORayGen` / `GIRayGen`（半分辨率）：遮蔽和间接光（4 条余弦光线，命中点按灯光 + 一条阴影光线着色，抽灯用防御性混合；
     第 5–8 盏灯直接加在这里），间接光贴图两倍宽，右半是光的来向；
   - `AOTemporalRayGen` → `AOBlurRayGen` / `AOFilter2` / `AOFilter4`：时间累积 + 三遍 à-trous；
   - `ReflectionRayGen` → `ReflTemporal` → `ReflFilter`（半分辨率，GGX 采样，粗糙度决定滤波宽度）；
   - 探针体积（DDGI 式，多次反弹）。

   共用这张 D3D12 命令列表的约定（2026-11-03，和液体线）：
   - 桥的 D3D12 命令列表上只有 compute、DispatchRays、屏障、拷贝、查询，没有图形管线。所有光栅化都在 D3D11 上下文上做，
     用 SwapDeviceContextState 隔开。
   - 别的模块（液体线 `liquid::Record`）可以在自己那段里用图形管线，不用恢复图形状态。桥在它之后会重新设描述符堆、
     计算根签名和管线状态。
   - 主线以后如果在这张列表上加图形通道，要自己设全所有图形状态，不能依赖前面留下的。
3. **交回 Unity**：共享纹理 + 全局量。着色器读 `_KKSU_LightMask`（全分辨率，前四盏灯）、`_KKSU_RTAO`、`_KKSU_RTIndirect`
   （宽度 2W，左半光、右半方向）、`_KKSU_RTReflection`；灯光列表 `_KKSU_LightPos/Color/Spot[8]`；`_KKSU_Unified`、曝光、
   白平衡等。半分辨率的结果在着色器里按深度加权取样（`KKSU_HalfSizeWeights`），轮廓处不借背景。
4. **后处理**：相机曝光三角形（`CameraExposure.shader`）或自己的胶片曲线（`CameraTonemap.shader`，ACES + 色度补偿 + 夜视），
   白平衡增益 `_KKSU_CameraWhite`。

## 4. 单位与曝光约定（改光照前必须先读）

- **线性色彩空间**（0.9.55 起，着色器工程强制 Linear 并强制重建包）。Gamma 工程会让非金属 F0 变成 0.22，整体发灰。
- **光的单位**：1 = 晴天正午 100 000 lx（配置 Daylight (lux per unit)）。灯按流明换成坎德拉 / 单位；月光 0.3 lx；
  白天障子发光 2000 cd/m²。着色器里“光”的数值是 π × 辐亮度（Unity 习惯：漫反射 = 反照率 × 光 × n·l，不除 π）。
- **场景倍率** `_sceneLightScale`：室外日光（物理天空）为基准不缩放；夜景按 Night key（20 lx）定倍率；白天室内按画面校准
  （每轮 ×16 以内，最多 6 轮）。倍率乘在所有灯和发光面上，等价于相机为这个场景调曝光。
- **昼夜判断**：主线游戏里按游戏时段（ActionScene.Cycle）；其余场景按天空天顶色（< 0.17 为夜）。只看天空颜色会把海滩
  这类三色渐变地图的白天判成月夜（0.9.70）。
- **相机曝光** Exposure 0.6，固定（自动曝光默认关）。白平衡按光源颜色部分适应（白天 0.6，夜里 × 0.4）。

## 5. 光照规则（既定原则）

- **几何规则**：光只按几何到达；人物没有专用补光；镜头摄影棚灯不算场景光。一盏强光被挡住就是被挡住。
- **统一着色**：人物用房间同一套 BRDF（`KKSU_ShadePhysical` 对应 `RoomStandard` 的 BRDF1）。验证用**孪生灰球**：同一颗 18% 灰哑光球，
  一颗人物着色器、一颗房间着色器（渲染机器人 chart=1）。两球**必须互换位置再拍一次**（twinswap=1），平均后才是着色器差，
  当前 0.00–0.04 档。单拍会把位置的光场差（0.4–0.5 档）误当成着色器差。
- **阶段划分**：阶段 1 场景光照（含让场景光正确落到人身上）；阶段 2 人物观感（皮肤、材质、次表面散射、眼睛）；阶段 3 写实着色器 /
  灯光工具；性能阶段；最后 DLSS / DLAA。波动光学（干涉、衍射、闪点）在阶段 2 / 3。

## 6. 调试视图（`_KKSU_RoomDebug.x`，机器人 debugshot= 自动全拍）

1 间接光；2 遮蔽；3 第 0 盏灯（人物：红可见性 / 绿 n·l / 蓝屏幕坐标有效；房间：可见性）；4 镜面反射项；5 材质（金属 / 光滑度 / 类别）；
6 原始光追反射；7 主光线命中；8 强制镜面；9 镜面命中成分；10 反射门槛；11 镜面路径；12 跳过滤波；13 命中法线（品红 = 没有法线）；
14 漫反射颜色；15 手绘阴影 / 线稿 / 遮蔽；16 方向性间接光因子（灰 = 1）；17 第 1–3 盏灯的可见性（红 / 绿 / 蓝）。
注意部分调试图上下颠倒（日志里 rows … flipped）。

## 7. 日志里最有用的行（`<测试副本>\output_log.txt`，机器人每轮复制成 `renders/<run>/game.log`）

`Light list (n): | 槽位 名字 类型 位置 亮度 范围 近裁面 遮挡`（列表或亮度数量级变化时写）；`Scene lights: …`（场景倍率的来历）；
`Sky for the rays: …`、`Physical sky: …`；`Time of day from the main game: …`；`White balance: the light R/G … B/G …`；
`Material optics: '材质' (物件) -> 类别 (by '关键字' in 来源)`；`Character material '…' 着色器 class N (was 原着色器) … queue`；
`Shadows: … GPU trace x ms (shadows, AO, probes, GI, reflections, history, filter)`；`Memory: …`（每 30 秒）。

## 8. 渲染机器人（无人值守出图）

2026-11-01：两份测试游戏。`<测试副本>` 给主线（阶段 1 循环），`<RT2 副本>` 给另一条分支
（`tools\rtbot\make_test_copy.py` 建：BepInEx、KoikatsuSunshine_Data、UserData 的 save / config / MaterialEditor /
setup.xml 和根目录小文件真实复制，其余约 200 GB 硬链接，不占空间）。规则：
- 副本里只往真实复制的那些目录写；硬链接的文件就是原版的文件，改了两份一起变；
- 构建脚本都带 `-Game`，安装前只检查从目标那份启动的游戏；
- 每个检出可以在根目录放一个不入库的 `local.game.txt`（一行：副本路径），`build.ps1`、`build_shaders.ps1`、`run_jobs.ps1`、
  `build_bot.ps1` 没传 `-Game` 时就用它，并打印目标副本。第二条线的工作树里放它，就不会误装、误渲染到主副本；
- `run_jobs.ps1` 用 `<状态根>\.rtbot_run.lock` 轮流跑（游戏只能单开，主线一开就占约 22 GB 显存），另一份在跑时自动排队；
  出图在各自检出的 `renders\` 下；
- 两份共用注册表里的 Unity 设置，`run_jobs` 跑完会恢复（在锁里，所以不会互相覆盖）。

并行分工（2026-11-01 起）：

| 线 | 检出（分支） | 测试副本 | 负责 |
|---|---|---|---|
| 阶段 1 循环（主会话） | `<仓库根>`（master） | `<测试副本>` | 场景光照：`native/RtShaders.hlsl` 的间接光 / 探针 / 反射 / 直射，`RoomStandard` 等房间着色器，渲染机器人 |
| 阶段 2 皮肤系统（从主会话 fork） | `<仓库旁>\kks_bridge_skin_sss`（skin-system，`local.game.txt` 指向 RT2） | `<RT2 副本>` | 人物皮肤：次表面散射、按身体部位的配置、`SkinPlus` 和人物着色路径、皮肤规则 |
| 材质系统（暂停） | `<仓库旁>\kks_bridge_material`（material-system，已合并） | 无（恢复时另建 RT3） | 材质映射、规则包、SDK |

- 皮肤线必要时可以改主插件；属于“插件开发者会做的”通用功能（新参数、规则、处理阶段、侧载插件），在插件系统的范围里做
  （`sdk/`、`managed/Materials/`、规则包），不在主插件里写死（2026-11-01 定）；
- 两条线都要动的文件（`native/RtShaders.hlsl`、`KKSUnified.cginc` 的公共部分、`RtBridgePlugin.cs` 的光照参数）：先给另一边
  发消息说明改哪里，避免同时改同一段；合并进 master 由项目维护者决定；
- RT2 里材质会话留下的示例插件挪到了 `<RT2 副本>\BepInEx\_material_examples_hold\`（不影响画面，需要时放回 plugins）；
  RT2 的插件配置已和主副本同步（原配置 `kks.rtbridge.cfg.bak_skinprep`）；
- 皮肤线的任务文件名用 `skin_` 开头，免得合并时和主线的任务撞名；
- `<仓库旁>\kks_bridge_skin` 是 10 月 30 日另一条“Skin slice”实验（身体网格位移）的独立克隆，与此无关，别动。

`run_jobs.ps1 -Jobs a,b,c [-Vanilla] [-Hold 文件夹]`：一次启动游戏跑完全部任务，出图在 `renders/<日期_时间>/`。任务选项见
`RtBot.cs` 顶部注释，常用：`mode=freeh|action`、`cycle=Daytime|Night`、`shots=group|ring|default`（default = 直接用游戏相机）、
`groupviews=`、`chart=1`（色卡 + 灰球 + 镜面球 + 孪生球）、`twinswap=1`、`debugshot=front|default`（全部调试视图）、
`diagnose=1`（逐个关相机后期各拍一张）、`sweep=分区|键|值1|值2`（同机位按桥接设置的几个值各拍一张）、`nightkeys=`。
定量：`chart_check.py <run>`（灰阶偏差、白平衡、彩度保留、灰球光比、孪生球差与互换平均）；对比：`compare_sheet.py`（四列时 2×2）。
**看图要放大到原尺寸裁切**，缩略图会骗人；能量化的先量化。

## 8.5 屏幕空间的 pass 和超分共存的规矩

规则本身在 [COMPAT.md](../COMPAT.md) 的「屏幕空间的 pass 和超分共存」一节——它同时约束第三方效果和**我们自己的 pass**，放在那里是因为出事时先被打开的是 COMPAT。
液体线自己那半写在 liquid-system 设计文档第 86 节（30714ac）。

## 9. 经验（踩过的坑，按类别）

**名字与匹配**
- 罗马音子串匹配会误撞：民宿“hanare（離れ）”含“hana（花）”→ 墙和屋顶透光 30%；“tatami”含“ami（网）”→ 榻榻米成了金属
  （0.9.72 改为按词匹配，材质名 > 贴图名 > 物件名）。任何按名字分类的规则都要按词、并在日志里写出命中的关键字和来源。

**测量方法**
- 孪生球要互换位置平均；色卡要和曝光一起解读（chart_check 用 18% 块反推曝光）；同机位多版本对比用逐像素差和分块均值，
  不要只凭眼睛（一次“光晕变弱”的判断，逐像素看其实只差 1 级）。
- 改一处之后一定跑全套回归（四个对比场景 + 孪生球互换），很多问题只在别的场景出现。

**几何与法线**
- 恋活的道具着色器有意不翻转背面法线（镜子里会错）：双面布料的内衬一直用外侧法线。物理着色里用屏幕导数判断看到哪一面，
  背面把法线沿表面镜像（不用 VFACE）。
- 光追命中点的正反面要按三角面判断，平滑法线跟着翻；轮廓处略背对光线的平滑法线掰到刚好正对，不能整体翻进身体里。
- 半分辨率结果在轮廓处会混进背景：按深度加权（`KKSU_HalfSizeWeights`）。

**着色器输入**
- 人物着色器原来只从 Unity 的屏幕空间阴影坐标拿屏幕位置，没有阴影坐标的绘制（透明队列、角色图层外、主光不投影）读不到任何
  光追结果，会烧白（安洁莉娜头发）。现在由世界坐标直接算。
- 恋活的反向外壳描边用自己的光（主光 × 0.6 + 环境光，衣服甚至不乘光），夜里成白线：描边也要吃场景光（`KKSU_OutlineLight`）。

**采样与降噪**
- 间接光每个反弹点只抽一盏灯时，一盏被墙挡住的强光会把弱灯饿死（自由H 夜间接光少了一半）：防御性混合抽样。
- 粗糙反射的单纹素亮点会被滤波摊成圆点：累积前压到邻域最大值（镜面不压）。
- 交错梯度噪声的误差本身是斜纹；固定旋转 + 不累积 = 静态颗粒。半影要么多光线 + 宽平均，要么逐帧换旋转 + 时间累积。

**曝光与色彩**
- 校准回路要有收敛上限且不能被画面里不受倍率影响的东西（天空）带跑；昼夜判断不能只看天空颜色。
- 夜里仍开着的“日光聚光”要按月光份额，否则被挡住时没事、一照进来就是正午太阳。
- 灰度世界白平衡会把晒亮的沙地当暖光：按光源本身估颜色。

**工程**
- PowerShell here-string 是 LF，`RtBridgePlugin.cs` 是 CRLF + BOM：脚本替换前统一换行；`.hlsl` / `.cpp` 是纯 ASCII 无 BOM。
- HLSL 先定义后使用（新函数放在被调用函数之后会编译失败）；dxc 用 -WX，警告即错误。
- 运行中的游戏可能在退出时写回配置文件，改 G 盘配置后要再核对一次。
- 游戏开着不能装 DLL，但可以装着色器包。

## 不透明度微图（0.9.78）与远景广告牌（0.9.77）

- 镂空几何（树叶、头发卡片、蕾丝、栅栏）：`native/Omm.h` 后台烘焙，`RTBridge.cpp` 的 `RequestAlphaReadbacks` / `CompleteAlphaReadbacks`
  （透明度副本读回一次）、`BuildOmmArrays`（每帧开头建 OMM 数组、加 UAV 屏障）、`UpdateMesh`（键值匹配才挂 OMM，键值变了就重建 BLAS）。
  分类是保守的：只会多出“未知”，不会改画面；会透光的表面不判不透明。日志行 `opacity micromaps: N meshes (...)`。
- 注意：OMM 的透明微三角形即使在 RAY_FLAG_FORCE_OPAQUE 下也会被跳过，所以 `TraceThroughGaps` 的接续次数不再被叶卡缺口消耗。
- 远景树：BillboardRenderer 的材质在 BillboardAsset 里，`UpdateRoomMaterials` 末尾单独扫描换成 `KKSUnified/RoomFoliageBillboard`。
- 计时：渲染插件 `timing=秒` + `timingsweep=节|键|值1|值2`，同一机位逐值采样光追耗时（中位数 / P10 / P90 / 各遍）。
