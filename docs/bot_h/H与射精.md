# 渲染 bot：H 场景与射精实验

皮肤线整理，2026-11-04，对应 bot 0.6.56。

- **H 和非 H 分开**（2026-11-04 定）：H 包括彻底脱光、H 场景、换体位、H 动作、抽插、射精和其他体液发射，都只在这个目录；
  以后的 Python 接口里也是独立的类，普通脚本不加载。只有做这些时才看这里。
- 通用（非 H）操作见 [docs/bot/使用手册.md](../bot/使用手册.md)。
- 游戏 H 流程的底层 API（从 Assembly-CSharp 的 IL 读出）见 `<笔记目录>/notes/kks_h_position_api.md`。

## 脚本里的 H：`kksbot.h.HBot`（bot 0.7.0 起）

H 的操作只能通过独立的类 `kksbot.h.HBot`；它在会话开头声明打开 h 模块（审计里看得见）。体液还要声明能力 `fluids`。
调用表：[API.md](API.md)（`python tools/rtbot/gen_api.py` 生成）。通用部分（会话、审计、任务文件）见 docs/bot/使用手册.md 第 0 节。

```python
from kksbot.h import HBot

with HBot(caps=['config', 'fluids']) as h:
    h.job('lying', mode='freeh', heroine=card, outfit=1, pose='aibu/1/kha_f_01', nude=True,
          shots='bodyonly', bodyviews='cf_j_spine01@0.4@-45@40')
    h.set_fluid('Liquid', 'Test emitter', 'true')   # 体液设置：只有 HBot 有，结束时放回
```

保留的 H 场景（载入一次，之后不回标题，命令都在 HBot 里）：

```python
h.hscene('lying', heroine=card, outfit=1, timezone=3, pose='aibu/1/kha_f_01', malesilhouette=0.69, settle=6)
h.shots('a', shots='bodyonly', bodyviews='cf_j_spine01@0.6@-45@40')   # 拍这个场景（非 H 脚本对 H 场景拍照会被拒绝）
h.pose('sonyu/1')          # 换体位（游戏可能把人传送到别的 H 点：之后再构图）
h.nude(True)               # 彻底脱光 / nude(False) 穿回
h.motion('WLoop@0.5')      # 保持这个动作和速度；motion('') 停止
h.finish(inside=False)     # 游戏自己的射精（M_OUT_Start / M_IN_Start），要 caps=['fluids']，男方要画出来（malesilhouette）
h.leave()
```

- H 脚本放在独立目录 `tools/rtbot/scripts_h/`：`semen_test.py`（射精实验，取代 semen_test.ps1；每个部位一个 H 场景）、
  `h_smoke.py`（H 模块自检）。
- 连拍的每一帧都有记录（`<任务>_<标签>_burst.json`），里面是各插件 `BotStats` 当时的统计；液体系统在它的 `BotStats.Providers`
  里登记自己的数字后，射精实验直接从这里读，不再按日志里的帧标记去对。
- `h.outfit(n)`：保留的 H 场景里给女主换卡上的另一套衣服（非 H 脚本对 H 场景换衣会被拒绝）；HBot 换出空的那套（裸体）不报错。
- `h.clothes(top=HBot.HALF, bottom=HBot.HALF, shorts=HBot.HALF)`（或 `h.clothes({0: 1, 1: 1, 3: 1})`）：半脱 / 脱掉 / 穿上单件，
  和游戏的衣服按钮一样（ChaControl.SetClothesState）。种类 0 上衣、1 下装、2 胸罩、3 内裤、4 手套、5 连裤袜、6 袜子、7 鞋；
  状态 0 穿、1 半、2 脱。那件没有这个状态（很多胸罩没有“半”）就不动并在 `refused` 里说明；返回每件的状态、穿着哪些（`worn`）、
  哪些有半脱状态（`half`）。不带参数只报告。例：`scripts_h/fit_clothes_check.py`。
- 按区域取景在 H 里同样能用，换体位、换卡都不打偏：`bodyviews='cf_s_bust02_L@fit0.5@-30@15'`（左乳房占画面高度一半）、
  `cf_j_spine01@fit0.6@0@10`（腹部）。说明见 docs/bot/使用手册.md 第 0 节；`steady=` 等画面稳定再拍也一样。

## 0. 脱光、游戏的体液贴图

| 键 | 作用 |
|---|---|
| `nude=1` | 稳定后脱光。拍皮肤默认仍用比基尼 `outfit=1`，只有比基尼挡住要看的地方才脱光 |
| `siru=` | 游戏自带的体液贴图等级 |

## 1. 进 H、换体位

| 键 | 作用 |
|---|---|
| `mode=freeh` | 从标题进自由H，开场是站立爱抚 |
| `pose=<mode>/<id>[/<女方控制器>]` | 换到这个体位，做法和游戏体位列表一样（设 `flags.selectAnimationListInfo`，下一帧 `ChangeAnimator`） |
| `hmotion=<动画状态>[@速度 0-1]` | 换完体位后让动作处理器播这个状态（`HActionBase.SetPlay`），并每帧保持速度。例：`WLoop@0.5` 让身体持续运动 |
| `malesilhouette=<透明度>` | 男方画成游戏自带的半透明剪影（实机常用 0.69）。默认隐藏男方 |

常用体位：

| 用途 | pose | 备注 |
|---|---|---|
| 仰卧（胸、腹、外阴都朝上） | `aibu/1/kha_f_01` | 仰向け愛撫，没有男方；射精实验的默认 |
| 站立 | `aibu/0/kha_f_00` | 自由H开场体位 |
| 体外射精、小腹 | `sonyu/1` | 開脚正常位；换完要再隐藏男方 |
| 服务体位 | `houshi/...` | **拍胸不行**：头发挡胸，正面朝向是 0°（以前以为是 180°，那是骨骼读早了） |

注意：
- **换体位后人可能被传送**：当前 H 点不支持这个体位时，游戏会把人传送到别的 H 点。镜头要在换完之后再算。
- **骨骼在帧末读**：Update 里读到的是动画之前的姿势，H 里差得最多。bot 0.6.54 起在帧末读。
- 换到 houshi/sonyu 后游戏会把男方重新显示（`visibleAll = true`），bot 会再隐藏一次。
  - 但男方隐藏时他的 animator 不跟着切状态。射精发射器挂在男方骨骼上，位置就不对。
  - 所以要用游戏射精时，用 `malesilhouette`，不要隐藏男方。

## 2. 游戏自己的射精（H 内部射精）

桥的设置（`[Skin]` 节，测试用，平时关）：

| 设置 | 作用 |
|---|---|
| `H liquids test finish` | 打开的一刻，当前动作处理器播 `M_OUT_Start`（体外） |
| `H liquids test finish inside` | 打开的一刻播 `M_IN_Start`（体内） |

- 和游戏自己的流程一样：游戏的精液发射器在女方动画 `M_OUT_Start` / `M_IN_Start` 的 normalizedTime 越过 0.8 时发射一次。
- 液体模拟接管后，发射器的时机、方向、速度、量都按游戏的走；物性用规则包里的实测值。
- 用法：`pose=sonyu/1`，`malesilhouette=0.69`，`sweep=Skin|H liquids test finish|true`，配合 `sweepburst=1` 从按下的一刻连拍。
- aibu 体位没有精液发射器（体位数据里是空的）。

**射精量**：
- 设置 `Semen volume (millilitres)` 为 0 时跟游戏的量走，上限 `Semen volume limit` 30 mL。游戏原本的量远超真人。
- 真人一次 1.5–6 mL，分约 7 股，第一股约占 20 %（实测）。
- 按股的时长、压力、稀的第一股所占比例，都在 `[Skin]` 的 Ejaculation / Semen 设置里。

## 3. 射精实验：`tools/rtbot/semen_test.ps1`

**这是唯一发射精液的地方**（2026-11-04 定：射精实验的高速摄影单独成脚本，不用时不调用）。
- 以前发射精液的任务都移到了 `jobs/semen_archive/`，不在任务列表里，只作记录。
- 普通渲染不开射流。
- 万一游戏在任务中途结束，把射流开关留在了配置里，脚本跑完会把配置里的 `Test emitter`、`H liquids test finish` 关掉（先备份到渲染目录）。

```
tools\rtbot\semen_test.ps1                                  # 五个部位：乳头、乳晕、乳房、小腹、外阴
tools\rtbot\semen_test.ps1 -Regions belly,vulva -Compare    # 两个部位，各加一组旧光学（Liquid layer with its surfaces 关）
tools\rtbot\semen_test.ps1 -Tag gel                         # 任务名 semen_gel_<部位>，区分版本
tools\rtbot\semen_test.ps1 -Liquid semen.thin -Set "..."    # 换液体；给每个任务追加设置
```

**实验设置**：
- 液体线的定点测试射流 `[Liquid] Test emitter`：4 mL/s × 0.5 s = **2 mL**，1.5 m/s，3° 散角，从部位正上方 15 cm 竖直向下（世界坐标）。
- 2 mL 一股是集中的大剂量：真人一股约 0.3–1 mL。要看真人的分股过程，用第 2 节的游戏射精。
- 女主平躺（仰向け愛撫），夜里屋内灯，全裸。

| 部位 | 射流骨骼 | 偏移（m，世界坐标） | 机位 |
|---|---|---|---|
| 乳头 | `cf_j_bnip02_L` | 0 0.15 0 | `cf_j_bnip02_L@0.25@-50@40` |
| 乳晕 | `cf_j_bnip02_L` | 0.015 0.15 0（离乳头 15 mm；25 mm 落在这张卡的乳晕外） | 同上 |
| 乳房 | `cf_s_bust02_L` | 0 0.15 0 | `cf_s_bust02_L@0.35@-50@35` |
| 小腹 | `cf_j_spine01` | 0 0.15 0 | `cf_j_spine01@0.4@-45@40` |
| 外阴 | `cf_j_kokan` | 0 0.15 0 | `cf_j_kokan@0.3@-40@45` |

**连拍时刻**（游戏时间，从射流开始算）：
- 高速：0.1–0.5 s 每 0.1 s，再 0.75、1、1.5、2、3 s。一开始用 0.5 s 内的高速摄影，因为固液摩擦和挂附还没修好，前几秒变化快。
- 稳态：5、10、15、20 s。

**输出**（`renders\<时间>_semen_<标签>\`）：
- 每帧一张 1080p；
- `semen_moments.csv`：每个时刻的液体统计；
- `semen_steady.txt`：稳态四个时刻的表，字段如下。

| 字段 | 含义 |
|---|---|
| Particles / Free / OnSurfaces | 粒子总数、在空中的、贴在表面上的 |
| AtlasColumns、MeanHeightMm、MeanSpeedMmS | 湿度图集上的液柱数、平均高度、平均速度（流动有没有停） |
| FilmsMl、ResidueMl、LostMl | 留成膜的、屈服残留、丢失的体积 |
| UnaccountedPct | 体积账对不上的比例（应接近 0） |

统计每 0.5 s 写一次，取 bot 帧标记之后的第一条，所以比那一刻晚不到 0.5 s。

**对比图**：皮肤线用过一个脚本，每个部位按帧差找精液所在的区域裁一块，排成"旧 / 新 × 时刻"的表。在会话临时目录的 `region_sheet.py`，需要时搬进 `tools/rtbot`。

## 4. 其他体液

| 液体 | 怎么触发 |
|---|---|
| 潮吹、排尿 | `[Skin]` 的 H liquids 设置（Squirt volume、Urine flow），在 H 里由游戏的时机触发 |
| 阴道黏液测试 | `H liquids test vaginal mucus volume` |
| 汗、泪、唾液、爱液（SkinEffects） | `sweat=`、`siru=` 和 SkinEffects 自己的状态 |

液体回归测试的完整设计（还没实施）在 `docs/skin/液体测试套件.md`。

## 5. 经验

1. **固定体位和机位，只改一个量**：前后对比时用 `holdeye=1` 和同一个 `bursttimes`。
2. **先看统计再看图**：精液"像透明的"那次，图上看不出是厚度还是光学的问题，最后查出是液面透射用错了系数。统计里的平均高度能先排除厚度。
3. **射流打不中就挪偏移**：乳晕那组先用 25 mm 打到了乳晕外。换卡后要先拍一张没有液体的特写确认。
4. **小腹机位要包含肚脐以下**：精液会流进肚脐和腹股沟。
