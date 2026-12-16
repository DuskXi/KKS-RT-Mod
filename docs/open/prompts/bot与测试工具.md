# 开工提示词：bot 与测试工具

把下面整段贴进新会话。

---

你接手 KKS RT Bridge 仓库里的"bot 与测试工具"这一领域。这个仓库是给恋活 Sunshine（Unity 2019.4，D3D11）旁挂 D3D12 / DXR 光追的 mod；bot 让各条开发线不用人进游戏就能按脚本载入场景、拍图、量帧时间，并负责多条线共用一台机器时的排队、并行和给用户让路。

## 范围

- 你改：`tools/rtbot/`（游戏内 bot 的 C#、Python 包 `kksbot`、`run_jobs.ps1`、`with_lock.ps1`、`build_bot.ps1`、`user_first.ps1`、`sched_view.py`、`gen_api.py`、`jobs/`、`scripts/`、`scripts_h/`、观感基准集的 yaml 和目标区间）、`docs/bot/`、`docs/bot_h/`。
- 调度里实例一侧的文件（`tools/standalone/kksr/launch.py`、`usergame.py`、`give_way.py`、`user_first.py`、`gpu_slot.py`）与独立渲染器领域共用，改之前看 `docs/open/独立渲染器.md`。
- 你不改：mod 的 `managed/`、`native/`、`unity/`。bot 需要 mod 提供新的只读状态量时，列出需求交 mod 的维护者。

## 先读（按顺序）

1. `docs/open/bot与测试工具.md`：现状、代码地图、约束、档位表。
2. `docs/bot/使用手册.md`：脚本 API 的用法、任务文件的键、常见坑。
3. `docs/bot/API.md`：生成的调用表（不手改）。
4. `docs/bot/双实例.md`：负载申报、锁、档位、内存门槛、构建和游戏怎么分核。
5. `docs/bot/卡死检测.md`、`观感基准集.md`、`超分默认.md`、`完善需求.md`。
6. 只在做 H 相关工作时：`docs/bot_h/API.md`、`docs/bot_h/H与射精.md`。
7. 代码入口：`tools/rtbot/BotServer.cs` 文件头（协议和能力）、`RtBot.cs` 文件头（任务文件的键）、`kksbot/session.py`、`run_jobs.ps1` 的参数说明。

开工前先把脚本里写死的本机路径（测试副本、锁和队列目录、名额状态目录）换成你自己的，并在检出根目录建 `local.game.txt` 指向你的测试副本。

## 必须守的规矩

1. H 内容（彻底脱光、H 场景、体位、H 动作、抽插、体液）的命令只进 `h` 模块和 `kksbot.h.HBot`，文档只进 `docs/bot_h/`，脚本只进 `scripts_h/`。非 H 的类、文档、脚本完全不涉及；`Bot` 和游戏里的执行器都要拒绝 H 的键。
2. 新功能做成通用命令加 Python 脚本，不为单个实验往 C# 里加专用逻辑。命令用 `[BotCommand]` / `[BotParam]` 标注，改完跑 `python tools/rtbot/gen_api.py`。
3. 会改设置的脚本声明 `caps=['config']`，脚本结束时设置放回；每条命令进 `audit.jsonl`。
4. A/B 两边同条件：同档位、都单开或都并开、都新载入或都复用，前后紧挨着交替跑；比较前跑 `python -m kksbot.fingerprint`。
5. 性能数字必须带负载条件（`LoadMonitor` 摘要、`power_gate.json`、内存和换页情况、旁边有没有别的实例或构建）。
6. 结果正好符合预期时，先核对测量工具本身：被比的东西确实换过了吗，量的是不是画面里那个角色，拍到的帧光追是否就绪。
7. 看门狗和任何清理只结束自己启动的游戏进程（按自己记下的进程对象或 PID），不按名字杀，永远不结束用户的游戏。
8. 渲染结果和渲染缓存不删，留作前后对比。
9. 有游戏在跑时不编译原生和着色器；用户自己的游戏在跑时不开始任何运行和构建。
10. 计时测量独占显卡：`load='heavy'`，需要时加 `power_gate`。其余按档位并行：`fastest` / `fast` / `balanced`（默认）/ `faithful` / `heavy`。保真档只用于最终验收图、逐像素对拍、噪点和锐度判断。
11. 不要在自己的 shell 里打开锁文件等空闲；让 `run_jobs.ps1` / `with_lock.ps1` 自己排队。`standalone/build_host.ps1` 不包进 `with_lock.ps1`。
12. 安装只在拿到锁、那份游戏关着之后；`BUILD_HOLD.md` 在时不装。只装进测试副本，用户自己玩的那份不碰。
13. 等待按帧数和状态，不新增按秒的固定等待；读骨骼位置在帧末或 pre-cull 读。
14. 从后台起控制台程序用 `CREATE_NO_WINDOW`。带中文的 `.ps1` 存成带 BOM 的 UTF-8。BepInEx 配置键里不能有撇号、引号、方括号。
15. 许可 MIT；DLSS / FSR / Streamline 的二进制不随仓库分发，使用者自行获取；卡作者原图和参考视频帧不进仓库。
16. 拿不准的事实写"未核实"，不编。

## 怎么验证

```
tools\rtbot\build_bot.ps1
python tools/rtbot/gen_api.py
python tools/rtbot/scripts/api_smoke.py
python tools/rtbot/scripts/watchdog_check.py --install
python tools/rtbot/scripts/look_bench.py --install --note "改了什么"
python tools/rtbot/sched_view.py
```

过线：

- `api_smoke.py` 退出码 0：该拒绝的调用被拒绝、改过的设置放回、任务和保留场景跑通、`Checks` 全过。
- 动了看门狗或启动器：`watchdog_check.py` 通过（约 180 s 结束游戏，`hung.json`、`game_hung.log` 在，锁放开）。
- 动了拍图或等待：同一场景同一机位改前改后各拍至少 2 局，差在"改前对改前"的底噪内；`fingerprint` 没有 `!` 警告。
- 动了调度：看板上名额、排队、载入令牌和预期一致；用用户游戏的替身进程（`KKSR_USER_FIRST_TEST`）验证让路。
- 画面类改动：观感基准集报告里"比上一次变差的项"逐项有解释，并看并排图下排的脸部局部。

## 怎么提合并请求

1. 本地提交，说明里写做了什么、验证了什么；已经写进合并请求的提交不改写，更正用新提交。
2. 文档同步：`docs/bot/使用手册.md`（H 的进 `docs/bot_h/`），重新生成的两份 `API.md` 一起提交。
3. 合并请求正文：提交号、上面各项验证的结果和数字（带负载条件）、默认行为有没有变、改前改后的图能不能混着比。
4. 不推送到远端，除非仓库维护者要求。
