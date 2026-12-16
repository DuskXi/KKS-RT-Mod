# rules：默认规则包

规则包是一个文件夹的 YAML / JSON 文件，用数据告诉桥「这个素材是什么」：哪个着色器换成哪个统一着色器、地图材质是木头还是玻璃、
人物材质属于哪个类别、皮肤和液体的物理参数等。桥对原版素材的全部认识都写在这里，不写死在 C# 代码里；
玩家、人物卡和地图作者、别的插件可以用自己的规则包覆盖其中任何一条。

## 一眼看懂

| 问题 | 回答 |
|---|---|
| 这个目录里有什么 | 一个规则包：`kksrt-default\`（包 id `kksrt.default`） |
| 产出什么 | 不单独产出文件。`build.ps1` 把 `rules\` 下每个包的 `.yaml` / `.yml` / `.json` / `.jsonc` 作为资源编进 `KKS_RTBridge.dll`，即「内置规则」 |
| 谁读它 | 游戏里是 `managed\Materials\MaterialEngine.cs`；不开游戏时是离线工具 `KKSRT.Tool`。两边跑的是 `sdk\csharp` 里同一份规则引擎 |
| 入口文件 | `kksrt-default\pack.yaml`：包的 id、版本、优先级，以及 `include:` 列出的文件清单 |
| 从哪读起 | 先读 `docs\materials\写规则.md`，再看 `shader-families.yaml` 和 `character-classes.yaml`（最短、最直观）。每个文件开头的注释说明了字段含义和数值出处 |

## kksrt-default 里每个文件管什么

| 文件 | 管什么 |
|---|---|
| `pack.yaml` | 包的声明和文件清单 |
| `shader-families.yaml` | 着色器名字表：恋活原版、Vanilla Plus、KKUTS、PBR 卡片的人物着色器各换成哪个 `KKSUnified/*` 着色器 |
| `character-classes.yaml` | 人物材质的类别（`kksrt.class`：布料、皮肤、头发、皮革、金属等），按顺序第一条成立的规则决定 |
| `character-surface.yaml` | 每个类别给光追反射的默认粗糙度，以及实测反照率范围 |
| `map-optics.yaml` | 地图材质按名字归类（木、石、纸、玻璃等）：粗糙度、透光、实测反照率范围、表面起伏 |
| `map-atlas-parts.yaml` | 一张贴图图集里装了几种材质时，按矩形分区分别给值 |
| `water.yaml` | 给着色器上看不出是水的水面打标签（`water` / `not-water`） |
| `skin-profiles.yaml` | 次表面散射配置：皮肤、嘴唇、黏膜各自的散射距离和吸收 |
| `skin-regions.yaml` | 皮肤部位：按骨骼分区，每个部位的毛孔密度、绒毛、皮脂等 |
| `skin-veins.yaml` | 皮下浅静脉的解剖模型：每条静脉的走向、直径和深度 |
| `liquids.yaml` | 液体类型的物理量：密度、黏度、表面张力、折射率、光学参数 |
| `wetting.yaml` | 浸润表：每类表面怎样接住液体（接触角、吸水量、干燥速率等） |
| `wetting-defaults.yaml` | 人物按类别、地图按名字，默认用浸润表里的哪一项 |
| `body-fluids.yaml` | 体液的液体类型（成人向内容），格式同 `liquids.yaml`；没有液体模拟的构建会跳过它 |

`map-optics.yaml` 和 `map-atlas-parts.yaml` 最初由 `tools\materials\port_legacy.py` 从旧版写死在 C# 里的表生成（旧表冻结在 `managed\Materials\LegacyMaterialTables.cs`，只作对照）；现在桥只读这里的文件。

数值的约定：物理参数用实测值并注明出处，没有实测的标「估计」；不为了画面好看而调。

## rules-extra 是什么

仓库根目录的 `rules-extra\` 放不进默认包的额外规则包，**不会**编进 DLL。目前只有一个：

| 包 | 内容 |
|---|---|
| `rules-extra\aquarium-entrance\` | 给一张地图的入口处加一盏夜灯，是「规则包给地图加灯」（格式 `rules/1.1`）的第一个用例。位置和亮度是初版估计 |

用法：把整个文件夹复制到 `<游戏目录>\BepInEx\config\kks.rtbridge.materials\` 下，游戏里按 Ctrl+Shift+R 重新读取规则。

## 规则包从哪些地方来

桥按下面几种来源汇总成一个规则集，每个值都记着是哪个包、哪个文件、哪一行给的（游戏里按 Ctrl+Shift+I 打开材质检查器查看）：

1. 内置：本目录，编进 DLL。
2. 模组自带：`BepInEx\plugins\<任意>\kksrt-rules\<包>\`。
3. 插件注册：C# 或 C / C++ 插件在代码里注册（见 `sdk\README.md`）。
4. 玩家自己的：`BepInEx\config\kks.rtbridge.materials\`。
5. 人物卡里的包：存在卡的扩展数据里，只作用于这张卡。

名字以 `_` 开头的文件和文件夹不会被读取。`build.ps1 -Install` 会把默认包的一份副本放到
`BepInEx\config\kks.rtbridge.materials\_examples\kksrt-default\` 供参考；它因为下划线而不加载。
（`pack.yaml` 开头的注释说外部副本装在 `…\kksrt-default\`，那是旧的做法，以 `build.ps1` 为准。）

## Schema、写新规则、验证

- 文件格式的 JSON Schema 在 `sdk\schema\kksrt-rules-1.schema.json`，可以挂到编辑器上做补全和检查。它是生成物，不要手改。
- 格式版本写在每个文件的 `kksrt:` 一行：`rules/1`、`rules/1.1`（地图加灯、场景条件）、`rules/1.2`（着色器全局量、液体与浸润配置、包范围）。
- 写新规则：入门读 `docs\materials\写规则.md`，完整格式读 `docs\materials\规范.md`，可用参数读 `docs\materials\参数表.md`，
  例子在 `docs\materials\examples\`。
- 想改默认规则时，不要直接改这里再发给别人：复制成自己的包，改 `id` 和 `priority`。同 id 的规则会在原位置替换默认的那一条。
- 验证（不用开游戏）：

```
.\tools\materials\build_tool.ps1
bin\tools\KKSRT.Tool.exe validate rules\kksrt-default
```

  通过标准：没有 `error:` 行，包那一行是 `loaded`；`warning:` 逐条看。改了默认规则后的对照检查（`parity`）见 `docs\open\插件系统.md` 第 6 节。
- 改了这里的文件后要重新运行 `build.ps1`，内置规则才会更新。
