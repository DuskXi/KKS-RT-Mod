# 独立渲染器的工具（tools\standalone）

独立渲染器让每条开发线有自己的游戏**实例**：从测试副本派生的私有游戏目录（引擎和配置是拷贝，大的资产目录是只读联接），可以几个同时跑。这个目录是它在游戏进程**外面**的那一半，全是 Python：建实例、启动、排队、分配显存、让路、把实例的画面和游戏的画面对拍。进到游戏进程里的那一半（宿主插件、探针、原生库）在仓库根的 `standalone\`，见那里的 `README.md`。

用法手册是 `docs\standalone\使用手册.md`；领域总览是 `docs\open\独立渲染器.md`。先配好本机路径（`docs\open\本机路径配置.md`）：实例目录、名额表、缓存都放在配置的 `stateRoot`（共享状态目录）下。

几个词：

- **名额**：显存名额。一个实例开局前要按整张显卡当前的显存读数排队领一份额度，领到才启动，免得几个实例一起把显存用满。
- **档位**：实例的画面档（分辨率、是否超分、是否多重采样），决定它预留多少显存、同档最多开几个。
- **渲染锁**、**轻 / 重负载**：见 `tools\rtbot\README.md`「排队的规矩」。实例按轻负载以共享方式持锁。
- **对拍**：同一场景在游戏（测试副本）里和在实例里各出一份，比较渲染输入和画面是否一致。

## 顶层的两个 PowerShell 工具

| 文件 | 做什么 |
|---|---|
| `install_probe.ps1` | 把探针（`bin\KKSR_Probe`）装进测试副本，供对拍时在游戏一侧导出。要在渲染锁下、游戏关着时跑：`tools\rtbot\with_lock.ps1 -Script tools\standalone\install_probe.ps1` |
| `ildump.ps1` | 只读查看托管程序集的 IL（类型、方法、字段、调用、字符串），调研游戏代码时用。不反编译成源码，不在程序集旁边写任何东西。用法见文件头的 `-Mode` 列表 |

## kksr\ 的模块

平时直接用到的：

| 模块 | 内容 |
|---|---|
| `instance.py` | 建和刷新实例。子命令 `build <名字> [--late]`、`snapshot`、`audit`（后两个用来核对测试副本在一次运行前后零变化） |
| `launch.py` | `InstanceSession`：在实例里开一局，接口与 `kksbot.Session` 相同，现有的 `Bot` / `HBot` 脚本不改就能用。负责持渲染锁、领名额、一次只让一个实例载入、内存门槛、保留会话、预热池交接。档位表 `TIERS` 和全部 `KKSR_*` 环境变量的默认值（`instance_env()`）在这里 |
| `gpu_slot.py` | 让一个离线 GPU 程序（求解器测试、离线检查）和实例共用名额表排队，而不是独占渲染锁 |
| `usergame.py` | 判断「机器的主人是不是在玩游戏」（任何游戏，按前台窗口、3D 占用、显存判断，不靠名字清单）；调低或恢复进程的 CPU / GPU 调度优先级。直接运行会列出每个用显卡的程序和判断理由 |
| `user_first.py` | 机器主人自己的这款游戏在跑时的独占规则：所有实例结束自己的游戏、放开名额和锁，新的都不开始，结束后脚本从头重跑。PowerShell 一侧的对应是 `tools\rtbot\user_first.ps1` |
| `give_way.py` | 机器主人在玩、显存又不够时，让一个实例立刻结束游戏让出显存；被结束的脚本收到 `UserNeedsMemory` |
| `gpumem.py` | 读 Windows 统计的整卡专用显存和各进程显存。直接运行会打印 |
| `pool.py` | 预热池：提前把一个实例开到标题待命，任务来了直接接管，省掉引擎启动的时间 |
| `cache_stats.py` | 贴图缓存的命中统计和清理（`--max-gb`、`--dry-run`） |
| `run_script.py` | 把一个现有的 bot 脚本原样放到指定实例里跑，或放到测试副本里跑以便对比 |

对拍和参照：

| 模块 | 内容 |
|---|---|
| `reference.py` | 在游戏里拍参照镜头并定「底噪」（两局游戏之间本来就有的差异）；`--instance` 时拍实例一侧并与参照比较 |
| `parity.py` | 对拍的比较：`l1` 比两份探针导出，`l2` 比两张图（像素差、皮肤色差、曝光差），`floor` 算底噪 |
| `parity_allow.json` | `l1` 允许的差异清单，每条带理由和日期 |
| `parity_brief.py` | 把 `parity.py l2` 的报告压成一行 |
| `l3.py`、`l3_agree.py` | 第三级对拍：同一个设置在实例里改，画面的变化是否和在游戏里改一样 |
| `pins\` | 对拍时钉住的 mod 配置（测试副本的配置会被别的运行改动） |

内部使用或一次性的检查：

| 模块 | 内容 |
|---|---|
| `assemble.py` | `host()`：给实例里的宿主插件发命令（例如按条件落定 `settle`） |
| `desktop.py` | 把实例进程放到另一张 Windows 桌面上启动，窗口不出现在用户的屏幕上 |
| `start_trim.py` | 实例启动期间把显卡驱动映射的着色器缓存从工作集里交还 |
| `smoke.py` | 冒烟运行：启动一个实例、计时、导出标题画面的探针数据、核对测试副本没被改动 |
| `api_check.py`、`live_check.py` | `kksbot.standalone.Renderer` 的 `frame` / `burst` 和 `live()` 的检查 |
| `settle_curve.py` | 定格之后画面需要多少帧才稳定的测量 |
| `unit_cache_check.py` | 整角色抓取 / 重建试验的检查（该方案已不作为功能，见 `docs\open\独立渲染器.md`） |

### trials\

五十多个脚本，每个对应一个开关或一次试验的对拍和测量，文件头写着起因和用法。性质和 `tools\rtbot\scripts\` 一样：是记录和回归材料，不是接口。几个通用或常被文档引用的：

| 脚本 | 用途 |
|---|---|
| `trials\env_ab.py <变量> [局数]` | 通用：某个 `KKSR_*` 环境变量关 / 开交替各跑几局，比载入时间和画面 |
| `trials\tier_check.py [档] [人数]` | 量某一档的载入峰值和稳定显存 |
| `trials\keepmap_check.py` | 「保留地图只换人」与新载入的画面对比 |
| `trials\app_studio_check.py`、`trials\app_life_check.py` | `KKSR.exe` 在 Studio 下的对拍、生命周期检查 |
| `trials\user_first_check.py` | 独占规则的离线检查，不开游戏 |

## 档位和名额表在哪

`kksr\launch.py` 里的 `TIERS` 字典：每档三个数，依次是载入峰值显存（MB）、稳定后显存（MB）、同档最多几个。

| 档 | 画面 | 峰值 / 稳定 | 同时最多 |
|---|---|---|---|
| `fastest` | 1080p 输出加超分 | 5200 / 3300（代码注释：未实测） | 6 |
| `fast` | 1920×1080，无多重采样 | 6100 / 3900 | 4 |
| `balanced`（默认） | 4K 输出，超分 | 8400 / 4700 | 3 |
| `faithful` | 4K 原生，8 倍多重采样 | 9216 / 6144 | 2 |
| `heavy` | 多人大地图、大的 Studio 场景 | 12288 / 12288 | 1 |

整卡的显存上限是同一文件里的 `CARD_LIMIT_MB`，环境变量 `KKSR_CARD_LIMIT_MB` 可改；为什么取这个值写在 `TIERS` 下面的注释和 `gpumem.py` 文件头。使用手册里的数字与代码略有出入时以代码为准。`gpu_slot.py` 用的也是这个上限（它文件头里写的 22 GB 是旧值）。

## 常用命令

```
python tools\standalone\kksr\instance.py build t1                 # 建一个名为 t1 的实例
python tools\standalone\kksr\instance.py build t2 --late          # 后装方式（预热池用）
python tools\standalone\kksr\pool.py t2                           # 把 t2 开进预热池待命
python tools\standalone\kksr\usergame.py                          # 现在怎么判断「用户在玩」
python tools\standalone\kksr\gpumem.py                            # 整卡和各进程的显存
python tools\standalone\kksr\gpu_slot.py --mb 8192 -- <程序> [参数]   # 离线 GPU 程序按名额排队
python tools\standalone\kksr\cache_stats.py --dry-run             # 贴图缓存统计
python tools\standalone\kksr\reference.py --runs 2                # 在测试副本里拍两局参照，定底噪
python tools\standalone\kksr\trials\env_ab.py KKSR_LIB 2          # 某个开关关 / 开各 2 局
python tools\rtbot\sched_view.py                                  # 调度看板：锁、排队、名额
```

让现有的 bot 脚本在本工作目录自己的实例里跑，不改脚本，只设环境变量（PowerShell 写法）：

```
$env:KKSBOT_INSTANCE = '1'
python tools\rtbot\scripts\realistic_compare.py
```

相关的环境变量：`KKSBOT_PRIORITY=high|normal|low`（排名额时的优先级）、`KKSBOT_INSTANCE_KEEP`、`KKSBOT_INSTANCE_POOL`、`KKSBOT_INSTANCE_CACHE`、`KKSBOT_INSTANCE_KEEPMAP`，含义和注意事项在 `docs\standalone\使用手册.md`「各线用自己的实例」。

改了 `standalone\` 下的宿主或探针之后：先 `standalone\build_host.ps1`（直接跑，不要包在 `with_lock.ps1` 里），再重建实例；探针要进测试副本时再跑 `install_probe.ps1`。
