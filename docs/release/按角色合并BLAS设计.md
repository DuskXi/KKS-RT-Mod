> **结论（2026-11-11 实测，不采用）**：实验版（只合并 GPU 蒙皮的 MaskScene 网格，按角色）在海滩 12 人 45.2 → 44.5 ms、民宿 17 人
> 51.3 → 49.6 ms，都在波动范围内；间接光两边一样（12 人 9–13 ms、17 人约 14 ms），整角色重建带来最高 5.9 ms 的构建尖峰。场景实例
> 1052 → 852 / 1247 → 947：大部分实例是场景物件，角色实例重叠不是间接光变贵的原因。代码留在本地分支 `experiment-merged-blas`。

# 按角色合并 BLAS 设计（2026-11-11，只读调研，未改代码）

!!! warning "历史文档"
    这是 2026-11-11 的设计，实验版实测没有收益，不采用（结论在本文最上面），代码只留在分支 `experiment-merged-blas`。
    主分支仍是每个网格一个 BLAS；文中的行号是当天的。
    现状见 [领域指南：光照与光追核心](../open/光照与光追核心.md)。

目标：同一角色的渲染器合进一棵底层树（BLAS 里放多个几何体），TLAS 里一个角色一个实例。每帧的光线数不变，只减少遍历时进出互相重叠的实例包围盒的次数。画面不变。

## 1. 现状

### 1.1 每个网格一棵 BLAS（`UpdateMesh`，RTBridge.cpp:2553-3106）
- 索引上传 2589-2597；子网格解析 2602-2688（`ResolvedSurface`：alpha 拷贝、颜色、透光、parts）；UV、位置和法线的上传，以及 MeshSlot 描述符 2718-2873。
- MeshSlot（2838-2860）：每个网格一个槽，槽里有 `HeapMeshIndices / MeshUVs / MeshUV1s / MeshPositions / MeshPrevPositions + slot` 几个视图。GPU 蒙皮网格的 MeshPositions 用 `skinOut`（世界空间，位置后面接法线，每顶点 24 字节），MeshPrevPositions 用 `skinPrev`；CPU 网格两项都用网格自身空间的 `positionUpload / prevPositionUpload`。
- 几何布局 2883-2887：每个子网格一项，编码 firstIndex、indexCount、是否透光、是否镂空。
- OMM 2891-2969：按网格 `b.omms[id]` 存，`ommKey` 由索引、UV、各子网格的 alpha 参数哈希得到。`ommBuildKey` 不为 0 时，这个网格的 BLAS 就引用它的 OMM 数组。
- GPU 蒙皮网格还没准备好（`!skinReady || !skinOut`）时整个跳过（2973-2975）。
- 重建与 refit（2976-2993）：拓扑变了就重建，拓扑包括 indexVersion、layout、顶点数、是否蒙皮、`builtOmmKey`。蒙皮网格靠 `skinnedThisFrame` 判断动没动，CPU 网格靠 `vertexVersion`。`refitLimit` 规则：前 4 次全量重建之间分别隔 1、2、4、8 次 refit，之后带镂空的每 20 次重建一次，其余每 60 次（17 人 GPU 挂起之后加的）。只有非房间网格才开 `ALLOW_UPDATE`。
- 顶点来源（2995-3011）：蒙皮网格用 `skinOut` 的地址（世界空间，stride 12，只读位置那部分），CPU 网格用每帧槽一份的 `vertexUpload[slot]`（网格自身空间）。refit 时顶点地址可以和上次不同，现有 CPU 角色网格一直是这么做的。
- 几何描述（3014-3047）：每个子网格一个 `GEOMETRY_DESC`，共用这个网格的顶点和索引缓冲（IndexBuffer 加上 firstIndex 的偏移）。Flags：透光的是 `NO_DUPLICATE_ANYHIT`，镂空的是 `NONE`，其余是 `OPAQUE`。有 OMM 的子网格用 `OMM_TRIANGLES` 链到本网格的数组。构建标志是 `PREFER_FAST_BUILD`，非房间网格再加 `ALLOW_UPDATE`。
- 蒙皮在 `SkinMeshes`（3111-3325）里做：每个网格一次 dispatch，写进 `skinOut`；做之前先把 `skinOut` 拷进 `skinPrev`（3275-3291）。调色板按 `source.palette` 合并上传。

### 1.2 TLAS 实例与记录（RTBridge.cpp:4283-4447、4572-4608）
- 每个能用的网格一个实例。变换（4317）：蒙皮网格用单位阵 `worldSpace`，其余用 `SceneMesh::transform`。`InstanceID = records.size()`（4318），掩码用网格自己的 `mask`（4319），`InstanceContributionToHitGroupIndex` 是 0。
- `g_thinCards` 打开时，子网格全部镂空的角色网格改成 `MaskSceneThin`（4329-4335），默认关。
- 植被 LOD 的 `FORCE_OMM_2_STATE` 只用于房间网格（4338-4356）。
- 每个子网格一条 `GeometryRecord`（4365-4442；208 字节，定义在 547-569）。记录里有 `meshSlot / firstIndex`，`prevRows` 是上一帧的变换（蒙皮网格为单位阵），`nowRows` 是本帧变换，kind 的 bit 4 表示上一帧位置有效（`prevKnown`，4362-4364）。同时把 `recordOwners` 交给液体线。
- parts 记录追加在所有几何记录之后（4460-4493）；记录写到 `recordData`（4834）。
- `lastTransform` 每帧记下（4443-4446）；场景里不在了的网格在 4496-4537 丢弃（BLAS、OMM、槽一起）。
- 所有 `TraceRay` 的 `MultiplierForGeometryContributionToHitGroupIndex` 都是 0，所以 SBT 和几何体个数无关。

### 1.3 着色器里的假设（RtShaders.hlsl）
- `SceneAnyHit` 5145 和 `ClosestHit` 5177 都用 `Geometries[InstanceID() + GeometryIndex()]`；`PrimitiveIndex()` 按几何体从 0 开始数，加上 `g.FirstIndex` 就能找到三角形（5157、5184）。Liquid.hlsl 的 652/661/681/5437 也一样。**合并后只要记录按几何顺序连续排列，这些都不用改。**
- `ClosestHit` 5186-5213 用 `ObjectToWorld3x4()` 把 MeshPositions 里的顶点变到世界空间，法线用 `WorldToObject3x4()`。蒙皮网格的实例变换本来就是单位阵，合并后照旧。CPU 网格如果预先变换进合并的 BLAS，这里就错了，需要改读 `g.NowRow*`，见 2.6。
- 帧外读顶点的地方已经改用记录里的行：明暗交界偏移用 `NowRow`（728-764），表面运动 `SurfaceMotion` 用 `PrevRow` 加 MeshPrevPositions（2095-2133）。都是按记录的，不受影响。
- `payload.Instance = InstanceIndex()`（5175）只拿来做调试预览的颜色（617）和背面标记位 bit 31（4880、5379）。合并后预览颜色变成按角色上色，可以接受。
- 掩码：间接光用 `IndirectMask`，只去掉 `MaskSceneThin`（397-400）；`IndirectRayFlags` 强制不透明（388-394），所以间接光光线不调 any-hit，也不看 OMM。
- 角色网格的掩码只可能是 `MaskScene` 或 `MaskSceneThin`：`RTB_SetMeshKind` 的 kind 0 是角色，1-5 是房间（6156-6168）。

### 1.4 角色怎么分组
- GPU 蒙皮只对 `character != null` 的网格开（RtBridgePlugin.cs:2861）。调色板 id 是 `ChaControl.GetInstanceID()`（1881），通过 `RTB_SetSkin` 传到 `SceneMesh::palette`（RTBridge.cpp:6246）。**所以原生端已经能按角色把 GPU 蒙皮网格分组，托管侧不用改。**
- CPU 网格（有混合形状的脸、睫毛、眉毛、眼睛，带 Cloth 的网格，以及 MeshRenderer 饰品）在原生端不知道属于哪个角色。它们的顶点在网格自身空间，变换是 `TRS(position, rotation)`（2938）或 `localToWorldMatrix`（2950）。状态栏已经有 “skinning: GPU N, baked M” 两个计数（7968），可以直接看两类各占多少。

## 2. 设计

### 2.1 哪些网格合并
- 第一阶段：`source.skin && mask == MaskScene && !thin`，按 `palette` 分组，组内按 id 排序。注意 `scene.meshes` 是从 unordered_map 拷出来的（5240），顺序不稳定，refit 要求几何顺序每帧一样。
- 第二阶段：CPU 角色网格也并进来。托管侧加 `RTB_SetMeshOwner(id, PaletteId)`，网格变化时发一次，`SceneMesh` 加一个 `owner` 字段。这些网格的几何描述填 `Triangles.Transform3x4`，指向每帧槽一块上传缓冲里的 48 字节矩阵（地址 16 字节对齐），由构建时变到世界空间。顶点或变换变了就 refit。
- 不参与合并的：房间网格；`MaskSceneThin` 网格（保持单独实例，默认关闭所以影响小）；徽章和测试三角形。

### 2.2 结构与记录布局
- 新增 `CharacterAs { blas, scratch, capacity; vector<MemberKey> builtMembers; refits, fullBuilds; transformUpload[FrameSlots] }`，用 palette/owner 作为键。
- 把 `UpdateMesh` 拆开：2980 之前（上传、surfaces、layout、OMM、MeshSlot）留作准备阶段，加一个参数让成员网格到这里就返回，不建自己的 BLAS；3014-3047 填几何描述的部分抽成 `FillGeometryDescs(mesh, surfaces, vertexAddress, ommInUse, …)`，单网格和合并共用。
- TLAS 循环先收集成员，最后对每个角色：建好或 refit 合并的 BLAS，压一个实例（单位阵、`MaskScene`、`InstanceID = records.size()`），再按成员顺序、每个成员的 surfaces 顺序连续压记录。这样 `GeometryIndex()` 就是记录里的相对位置，`Geometries[InstanceID()+GeometryIndex()]` 照常成立。记录压入的代码（4365-4442）抽成 lambda，两条路径共用，parts 仍放在最后。
- MeshSlot、`firstIndex`、`prevRows/nowRows`、kind bit 4 都按成员各自填，和现在完全一样。运动矢量不用动。

### 2.3 重建和 refit
- 合并键：成员 id 列表，加上每个成员的 indexVersion、layout、顶点数、`ommBuildKey`、是否蒙皮。键变了就全量重建：换装、饰品开关、成员到齐或掉出（`skinReady` 变假）、OMM 烘焙完成、alpha 拷贝到达，都会走这条路。
- 有成员 `skinnedThisFrame`，或第二阶段的 CPU 成员顶点或变换变了，就 refit。refit 时所有几何体一起更新，代价和三角形数成正比；同一角色的蒙皮成员本来就随同一个调色板一起重新摆姿势，总量和现在差不多，只是 BuildRaytracingAccelerationStructure 的调用从每角色 20 多次变成 1 次。
- `refitLimit` 沿用每网格的规则，计数挂在角色上：前几次全量重建之间隔 1、2、4、8 次 refit（防止树一开始就是松的，那正是 2 秒挂起的原因），之后有任何镂空成员就按 20，否则按 60。加一个按角色错开的初始偏移，免得 17 个角色在同一帧一起重建。
- 角色载入期间成员是陆续到的（预算），每帧最多重建一次，同一帧到的一起并入。

### 2.4 掩码、OMM 和 any-hit
- 掩码只按实例生效，没有按几何体的掩码，所以 thin 网格不能和别的网格并在一起：要么各自单独成实例，要么每个角色再建一棵 thin 的合并树。
- OMM 是按几何体链接的，每个几何体可以链到自己成员的 `omms[id].array`，几何 flags 照旧。BLAS 会引用 OMM 数组；数组换新时旧的经 `Discard` 延迟释放，而键一变当帧就会重建，所以不会引用到已释放的数组。

### 2.5 第二阶段的着色器改动
`ClosestHit` 改成用 `float3x4(g.NowRow0..2)` 代替 `ObjectToWorld3x4()`；法线用 3×3 的余子式矩阵乘以行列式的符号，代替 `WorldToObject3x4()`。对不合并的网格，`nowRows` 本来就等于实例变换（4317 和 4397 写的是同一个矩阵），结果只差浮点舍入。第一阶段不用改着色器。

## 3. 先做的便宜实验（验证假设）
1. 加 `g_mergeCharacters` 和 `RTB_SetMergeCharacters(int)`，BepInEx 键用 “Merge character meshes per character”，键名里不要用括号或引号。
2. 只合并 GPU 蒙皮、`MaskScene` 的网格，按 palette 分组。成员跳过自己的 BLAS 和实例，其余照旧。不改着色器，不改托管侧分组。
3. 用机器人留存的场景（海滩 12 人、民宿 17 人、H 2 人），同一机位开关各跑一次，比较三组时间戳：间接光 `stampBase+4→5`（RTBridge.cpp:5016-5036）、阴影和遮蔽各段、构建段（`+13`）。同时看实例数和 “GPU/baked” 计数，再做差异图，应该只剩呼吸摆动造成的轮廓线。
4. 通过标准：12 人时间接光从 11.2 ms 明显下降（光线数是固定的，假设成立的话应该往 2 人 H 的 4.2 ms 这个量级靠，而不是随人数上涨），构建段不上涨，画面无差别。如果头部那几个 CPU 网格仍在互相重叠，再做第二阶段。

## 4. 代码量估计
- 实验：原生约 220 行（结构体 25、拆 `UpdateMesh` 和 `FillGeometryDescs` 40、分组和构建/refit 110、记录 lambda 15、清理、开关、统计 30），托管约 15 行（配置项、调用、状态栏），着色器 0 行。
- 完整版再加：原生约 150 行（owner 接口、CPU 成员的 Transform3x4 上传、按变换 refit、thin 分组），托管约 20 行，着色器约 20 行。

## 5. 风险
- **重建变贵**：任何成员变化都要重建整个角色（约 10 万三角形量级）；带头发的角色每 20 次 refit 就要整体重建一次。要测；构建段上涨太多的话，就把头发单独并成第二棵树（每个角色 2-3 个实例，仍然远少于 23 个）。
- **refit 让树变松**：一棵合并树覆盖头发、裙子和身体，摆动带来的重叠增长比单个网格更明显。保留提前重建的节奏，用实验里的时间戳盯住。
- **共面层的命中顺序**：衣服贴着皮肤、t 值相同的两个三角形，谁算最近命中取决于遍历顺序，合并后可能变，差异图上会出现零星像素。
- **实验期间成员状态**：“已准备但没建 BLAS”不能和 `built` 混用，否则预算逻辑（4287 `fresh`）会每帧把它当成新网格。开关切换时，所有成员要重新建自己的 BLAS。
- **统计含义变化**：`g_statMeshes` 变成实例数；机器人的检查和性能转储里用到 “meshes” 的地方要跟着改说明。
- **第二阶段的 `Transform3x4`**：refit 时允许变换内容和顶点地址变化，这一点要在实验里用 CPU 成员顺带确认（现在 CPU 角色网格靠换顶点地址做 refit，已经在用其中一半）。
