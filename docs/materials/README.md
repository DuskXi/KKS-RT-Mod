# 材质系统入门

这里是 KKS RT Bridge 材质系统的入门文档，按“你是谁”分成几份。先在下表里找到自己，只读那一份就够了，每份 10–40 分钟。
所有例子都放在 [examples/](examples/) 里，能直接复制使用，并且都用离线工具校验过。

## 我该看哪份

| 我是…… | 看这份 | 读完能做到 |
|---|---|---|
| 普通玩家 | [玩家.md](玩家.md) | 知道默认什么都不用管；会用材质检查器查“这块地板为什么像镜子”；会装、卸别人的规则包；出问题知道把什么发给作者 |
| 做卡、做衣服的 | [卡片和衣服作者.md](卡片和衣服作者.md) | 让自己的衣服、饰品在光追下被认成对的类别（皮革、金属……）；给自己的卡写一个小规则包，交给玩家装 |
| 做地图的 | [地图作者.md](地图作者.md) | 让地图的玻璃、纸门、木地板、金属反光正确；给贴图图集分区；给地图加灯；把规则包随地图发出去 |
| 想写、改、分享规则包的 | [写规则.md](写规则.md) | 从零写一个包；搞懂条件、顺序和怎么覆盖别人的规则；不进游戏用工具自查 |
| 写插件的（C#、C / C++） | [插件开发.md](插件开发.md) | 往材质系统里加代码阶段、自己的参数和规则包；知道版本承诺和调试方法 |
| 想改着色器的参数（画风、某个效果的强弱、按地图或时段变化） | [着色器自定义.md](着色器自定义.md) | 不重新编译就改画面：设置、画风预设、规则包的 `shaderGlobals:`、C# 插件各用在哪 |
| 想查每个名字、单位、规则 | [规范.md](规范.md)、[参数表.md](参数表.md)、[着色器参数手册.md](着色器参数手册.md) | 参考资料，不是教程 |

## 材质系统是什么

光追要知道每块表面是**什么做的**：多粗糙、是不是金属、透不透光、有没有一层清漆。恋活的素材大多没写这些，或者是给旧渲染器
凭眼睛调的，所以桥接插件得自己“认材质”。材质系统把这件事拆成三样东西：

1. **参数**：描述一块表面的几个数。比如粗糙度 `roughness`（0 是镜子，1 是完全哑光；Unity 里的“光滑度” = 1 − 粗糙度）、
   金属度 `metallic`（0 非金属，1 裸金属）。名字和 Blender、glTF 用的一样。
2. **解析链**：一个参数可能有好几个来源（素材自己写的、规则包写的、自动估算的），按固定的先后排出最终值，并记住每个值是谁给的。
3. **规则包**：一个或几个 YAML / JSON 文件，写“名字像这样的材质 → 设这些参数”。桥接插件对原版素材的全部认识都在一个默认规则包里，
   谁都可以写自己的包去补充或改它，不用写代码。

认材质只在材质第一次出现时做一次（进地图、换衣服），结果存起来，不占每帧的时间。

### 解析链：谁说了算

一个参数从下往上看，**上面的盖过下面的**；同一层里后写的赢。

```text
  高  110  force            规则包的 force:      玩家“我就要这样”，连作者写死的也改
   ↑  100  material         材质上的 _KKSRT_*     卡 / 地图作者写在材质里的（还没开放，见各自的文档）
   │   90  asset-explicit   素材里明确的值        地图材质金属度 ≥ 0.7：明确是金属
   │   80  set              规则包的 set:        纠正素材：原版地图的光滑度是凭眼睛调的
   │   60  asset            素材自己的标准值      Unity Standard 的光滑度 / 金属度、PBR 卡的金属度 / 光滑度
   │   40  default          规则包的 default:    兜底：素材什么都没说时才用
   │   20  estimate         自动估算             （以后）
  低   10  learned          神经网络估算          （以后）
```

游戏里按 **Ctrl+Shift+I** 打开材质检查器，点一块表面，就能看到它每个参数的最终值来自哪一层、哪个包的哪个文件第几行。

## 例子文件

| 例子 | 是什么 | 用在 |
|---|---|---|
| [player-my-overrides.yaml](examples/player-my-overrides.yaml) | 检查器“复制为规则”生成的规则，改了一个数 | 玩家 |
| [player-pool-tile.yaml](examples/player-pool-tile.yaml) | 改一条默认规则：所有泳池砖都哑一点 | 玩家 |
| [player-matte-leather.yaml](examples/player-matte-leather.yaml) | 所有人物的皮革都哑一点 | 玩家 |
| [card-lily/](examples/card-lily/) | 一张卡的衣服：皮衣、靴子算皮革，扣子、拉链算金属 | 卡片作者 |
| [card-pbr-metal.yaml](examples/card-pbr-metal.yaml) | PBR 饰品按卡里的金属度算金属类 | 卡片作者 |
| [map-sakura-sou/](examples/map-sakura-sou/) | 一张 mod 地图的完整规则包：几种材质、一张图集、两盏灯 | 地图作者 |
| [map-keep-own.yaml](examples/map-keep-own.yaml) | 认真调过 PBR 的地图：保留自己的值，只给玻璃加透光 | 地图作者 |
| [rules-first-pack/](examples/rules-first-pack/) | 第一个规则包：替换、新增、垫底、拿掉各一条 | 写规则 |
| [rules-layers/](examples/rules-layers/) | 同一条规则用 default / set / force 写的对比 | 写规则 |
| [rules-conditions.yaml](examples/rules-conditions.yaml) | 每种条件一个例子（只记录命中，不改画面） | 写规则 |
| [rules-json-yaml/](examples/rules-json-yaml/) | 同一个包的 YAML 和 JSON 写法 | 写规则 |
| [shader-globals.yaml](examples/shader-globals.yaml) | 按场景改着色器全局量：发丝强度、夜里的对比度、某张地图的眼睛反光 | 着色器自定义 |
| [plugin-leather-normal/](examples/plugin-leather-normal/) | C# 插件：按法线贴图的名字认皮革 | 插件开发 |
| [../../rules-extra/aquarium-entrance/](../../rules-extra/aquarium-entrance/) | 真实用例：给水族馆外观入口加一盏夜灯 | 地图作者 |

规则包例子的校验方法（在桥接插件源码目录里）：

```bat
bin\tools\KKSRT.Tool.exe validate rules\kksrt-default docs\materials\examples\card-lily
```

输出里没有 `error:` 开头的行、包那一行是 `loaded` 而不是 `FAILED`，就是通过；`warning:` 开头的行也要看一眼（见[写规则](写规则.md)第 9 节）。
上面的规则包例子和默认包一起校验都是 0 错误、0 警告；C# 例子里的代码阶段离线编译、运行过（见[插件开发](插件开发.md)）。
