# 液体线：宿主从 C++ 挪到 Rust

!!! note "部分内容已被取代"
    第 6 节的“现状”是 2026-11-03 的：当时宿主还在液体分支上，没有在真显卡上验证。之后它已合进主分支，并加了帧内 MPM、
    自适应 MPM 和神经引擎的模块（`mpm.rs`、`ampm.rs`、`ampm_rt.rs`、`neural_rt.rs`）。
    现状见 [领域指南：液体](../open/液体.md)。

> 2026-11-03。宿主改用 Rust 开发的前提：Rust 的效果比 C++ 好。
> 解算后端对比实验（`physics-bench` 分支 1ef6928，`docs/physics/报告_解算后端对比.md`）定了发布后端：手写 HLSL + D3D12。
> 实验的 B 版就是 Rust 宿主（windows crate 0.62）。

## 1. 值不值

**运行效果一样，不会更快也不会更慢。**
- GPU 时间全在 `Liquid.hlsl`，宿主只录命令。实验的 Rust 宿主每帧 CPU 0.14–0.19 ms（约 200 次调度）；C++ 录同样的命令也是这个量级。
- 液体线的 CPU 端没有重计算（发射器分配、矩形打包、表格填充，每帧几十微秒），SIMD / AVX 用不上。

**开发和查错上 Rust 更好，所以上：**
1. **没有显卡也能跑通宿主。** 本机 WARP（D3D12 的 CPU 实现）支持 SM 6.8 和光追 1.1，调试层也在。`cargo test` 在 WARP 上建液体系统、
   搭一块地板的 TLAS、发射、录几帧、读回计数器，调试层报错数必须是 0。根签名、描述符、资源状态、屏障的错都能在 CPU 上查出来。
   现在的 C++ 宿主从来没跑过一帧。（C++ 也能写这样的测试，但实验已有现成的 Rust 设备 / TLAS / 读回代码。）
2. **共享状态有类型保护。** C# 线程写设置、渲染线程读，现在靠手动加 `g_mutex`；Rust 里不加锁就拿不到数据。切片越界会被检查出来，不会写坏别人的显存。
3. **和物理底座同一种语言。** 实验的 `kks_physics` C ABI、D3D12 帮助代码、质量指标工具（溃坝、静水）以后可以直接跑真正的液体内核，不用开游戏。
   这也是长期方向：核心用 Rust + D3D12，以后不止液体。

**代价：**
- `build.ps1` 多一步 cargo；合进 master 后主线构建也需要 Rust（本机已装 1.97.1）。
- 原生层两种语言；桥和液体之间多一道 C ABI。
- 移植期间只能在 WARP 上验证；真机验证等显卡放开（2026-11-03 显卡放开后 RTX 4090 上也跑过，见第 8 节）。

## 2. 结构

```
native/rust/                 Cargo 工作区（以后的物理 crate 也放这里）
  .cargo/config.toml         静态 CRT（+crt-static，和桥的 /MT 一致）
  Cargo.toml                 依赖只有 windows 0.62.2（MIT / Apache-2.0，本地已缓存，--offline --locked）
  kks_liquid/
    build.rs                 dxc 编 Liquid.hlsl 的 39 个 kernel 和几何图的两段光栅着色器（参数同 build.ps1：cs_6_5 -O3 -WX），
                             include_bytes! 进库；给测试程序编版本信息资源（rc.exe）
    src/lib.rs               C ABI（lq_*）：每个入口 catch_unwind，panic 只关液体、写日志，不拖垮桥
    src/abi.rs               C ABI 的结构（和 kks_liquid.h 一一对应，两边都断言大小）
    src/gpu.rs               和 Liquid.hlsl 共用的结构（repr(C)，编译期断言大小）
    src/state.rs             C# 设的东西（设置、液体类型、浸润表、网格 / 材质表、提交）：一个 Mutex
    src/system.rs            System：资源、根签名、管线、每帧录命令、读回、记账
    src/atlas.rs             湿度图集：矩形打包（纯逻辑，有单元测试）、D3D11 共享纹理
    src/film.rs              每种液体的稳态液膜表（设计 §59：本构 → 壁面应力和平均速度，进帧常量 FilmTable）；纯 CPU，
                             另有逐点积分速度剖面的参照（检查用）
    tests/gpu/               GPU 检查：一个普通程序（main.rs，不用测试框架），common.rs 设备 / 堆 / 网格，floor.rs 地板接水，
                             film.rs 膜流和聚滴
native/kks_liquid.h          C ABI 头（ASCII）
native/Liquid.h              变成薄壳：liquid::Create / Record / EndFrame / Destroy、RecordOwner、FrameInputs、HeapLayout 和
                             RTB_Liquid* 导出都留着，里面转发到 lq_*。RTBridge.cpp 一行不改，C# 一行不改。
```

- 链接：`cargo build --release` 产出 `obj/rust/release/kks_liquid.lib`，`cl` 的 `/link` 加上它和 Rust 标准库要的系统库
  （以 `--print native-static-libs` 为准）。仍是一个 `KKS_RTBridgeNative.dll`，不多 DLL。
- 着色器：Liquid 的 dxc 循环从 `build.ps1` 挪进 `build.rs`；`native/gen/Liquid*.h` 不再生成。
- 行为和 C++ 版逐条一致（同样的调度顺序、常量、缓冲区），C++ 实现在同一个提交里删掉（git 历史里有）。

## 3. C ABI（`native/kks_liquid.h`）

| 调用 | 谁调 | 对应现在的 |
|---|---|---|
| `lq_create(const LqCreateInfo*)` | 渲染线程，初始化 | `liquid::Create`（设备 12 / 11、队列、堆、描述符大小、堆布局、日志和记账回调） |
| `lq_record(const LqFrame*)` | 渲染线程，每帧 | `liquid::Record`（`RecordOwner` 由薄壳转成 C 结构数组：网格的顶点 / 索引给指针和个数） |
| `lq_end_frame(list)` / `lq_destroy()` | 渲染线程 | 同名 |
| `lq_settings` … `lq_get_rects`（12 个） | C# 主线程 | `RTB_Liquid*`，参数一样 |

每个调用都返回状态码（取视图的两个返回指针），见第 7 节。

设备、命令列表都按借用的裸指针传；Rust 侧持有的引用在 `lq_destroy` 里放掉（桥在等完 GPU 后调用它，和现在一样）。

## 4. 要主线点头的

1. `build.ps1`：native 那步前加 `cargo build --release --offline --locked`（在 `native/rust` 里跑），`cl` 的 `/link` 加 `kks_liquid.lib` 和系统库；删掉 Liquid 的 dxc 循环。
2. 新工具链：Rust（本机 1.97.1）。合进 master 后主线构建也要它。
3. 其它都不动：`RTBridge.cpp`、桥的根签名、全局表、C# 接口。

## 5. 顺序

1. 工作区、`build.rs`、`gpu.rs`（结构大小断言）、C ABI、薄壳 → 整个构建通过（Rust 里先是空实现）。
2. 按段搬 `System`：资源 / 根签名 / 管线 → 每帧（帧开始、子步、调试点、统计、读回）→ 湿度图集（D3D11 共享、矩形打包）。
3. 单元测试（设置解析、档位、发射器拆分、矩形打包）+ WARP 冒烟测试。
4. 删 C++ 实现，文档改指 Rust。

## 6. 现状（2026-11-03）

已完成，在液体分支本地提交（主线确认 `build.ps1` 的改动前不并入 master）。

- 行为和 C++ 版逐条一致：同样的调度顺序、常量、缓冲区、上传布局、读回、记账、湿度图集打包。C++ 宿主（原 `Liquid.h` 约 2200 行）已删，`Liquid.h` 只剩约 170 行薄壳。
- 构建：`build.ps1` 先跑 cargo（约 2 秒增量；第一次连 dxc 编 26 个核约半分钟），再链进 DLL。`KKS_RTBridgeNative.dll` 1.45 MB → 1.69 MB
  （Rust 标准库和宿主）；新增依赖都是 Windows 自带的系统 DLL（ntdll、bcryptprimitives、oleaut32、api-ms-win-core-synch）。
- 测试：在 `native/rust` 里 `cargo test --release --offline`（默认 WARP，不用显卡）。
  - 单元测试 13 个：着色器常量和 Rust 常量一致、`pcg`、设置解析和夹取、提交解析、档位上限、固定子步、发射器拆分、矩形打包（不重叠、满了重新打包）。
  - GPU 检查（`tests/gpu`，一个程序依次跑）：地板接水（10 × 10 m 地板，0.3 m 高处 0.2 L/s 出水，调试点和低档湿度图集，90 帧，
    之后图集关一帧再重建），膜流和聚滴（设计 §12b）。结果：调试层 0 个错误；1511 个粒子全在地板上（约 1500 个成膜贴面），
    没有一个穿过地板；关掉后显存账本归零。
- **WARP 测试查出两个原来就有的错**（C++ 版和着色器里都有，已改）：
  1. 每帧把 68 个时间戳整段读回，没跑的子步的时间戳从没写过——D3D12 规定这是错误，真卡上读到的是未定义数据。现在只读回这一帧写过的。
  2. `GroupExclusiveScan` 只给 128 个 wave 留位置，要求 wave 至少 8 条线程；D3D12 只保证 4 条（WARP 就是 4），4 条时组的后一半丢了、存活粒子数算错。
     现在留 256 个（共享内存多 512 字节）。真卡（NVIDIA 32、AMD 32/64、Intel 8 起）原来也没出错。
- 还没做：真显卡验证（等显卡放开，和原计划一样跑 `liquid_p0_shower`）。
- P1b（同日稍后）：35 个 kernel，加一条图形管线（几何图的光栅化，液体自己的 RTV 堆）和一个 ExecuteIndirect 签名；根签名 55 个 DWORD。
  测试多了膜流的检查（竖直网格上的膜流和接触线钉扎）。
- 膜变粒子（同日）：39 个 kernel。测试改成 `tests/gpu` 一个程序（第 8 节）。

## 7. 主线的条件（2026-11-03 同意 build.ps1 改动时提的）和做法

| 条件 | 做法 |
|---|---|
| dxc 必须是同一个（带 dxil.dll 签名的那个） | build.ps1 把自己选的 dxc 放进 `KKS_DXC`，build.rs 优先用它（旁边没有 dxil.dll 就报错）；单独 `cargo test` 时按 build.ps1 的同一规则找 SDK，找不到就报错，从不用 PATH 上的 dxc |
| panic 不能带走游戏 | release / dev profile 都写明 `panic = "unwind"`；每个 `lq_*`（含 C# 调的 12 个和两个取视图的）都在 catch_unwind 里，返回状态码（`LQ_PANIC` = -100，取视图的返回 NULL），之后除 `lq_destroy` 外都返回 `LQ_OFF`；`Liquid.h` 收到 `LQ_PANIC` / `LQ_OFF` 就把液体关掉，不再调用。ABI 版本 2 |
| 没装 cargo 要报错 | build.ps1 找不到 cargo 或版本低于 1.97 直接停（`Cargo.toml` 也写了 `rust-version = "1.97"`） |
| 导出只能是 RTB_* | build.ps1 每次编完用 dumpbin 列导出，有一个不是 `RTB_` 开头就失败。现在 124 个，和源码里声明的 124 个逐个对上；`lq_*`、Rust 标准库的符号都没漏出来。cl /W4 /WX 和链接都没有新警告 |
| 许可登记 | `docs/REFERENCES.md` 新增“随 mod 发布的第三方代码”；声明全文 `native/rust/THIRD_PARTY_NOTICES.txt`，build.ps1 复制到 `bin\KKS_RTBridge\`，随 DLL 安装 |
| README 构建说明 | 写了需要 Rust 1.97+、`--offline --locked` 不联网、新机器第一次 `cargo fetch`、不用显卡的 `cargo test` |

## 8. GPU 检查：怎么跑、查出了什么（2026-11-03）

- **一个普通程序**：`tests/gpu/main.rs`（Cargo.toml 里 `harness = false`）依次跑地板和膜两组检查，失败就 panic、退出码非 0。
  不用 libtest：测试框架会带进起子进程的代码，卡巴斯基的云端启发式（KSN）把编出来的测试程序当成木马删掉
  （VirusTotal 70 家里只有 2 家报）。程序也带版本信息资源（build.rs 用 SDK 的 rc.exe 编）。`obj\rust` 在本机加了排除；
  要确认新程序会不会被删，复制到排除目录外再跑（`obj\check`）。
- **并行跑**（2026-11-03：CPU 核数充足，能并行的都并行）：`native/rust/checks.sh [检查名 …]` 每项检查起一个进程同时跑（WARP
  一个进程只用几个核，八项默认检查依次跑要约一小时，并行只要最慢那一项的时间），各自的输出在 `obj/check/run_<检查名>.txt`，
  最后汇总通过 / 失败；`LIQUID_EXE` 指定别的构建，其余 `LIQUID_*` 照传。先 `cargo test --release --offline --no-run`。
- **选设备**：默认 WARP；`LIQUID_ADAPTER=hardware` 用独显，`=integrated` 用核显（要支持内联光追 tier 1.1：本机 UHD 770 是 0，不能用）。
- **诊断开关**：`LIQUID_GBV=1` GPU 端校验；`LIQUID_VEH=1` 打印进程里抛出的 CPU 异常（WARP 在 CPU 上跑着色器，着色器里的访问违例
  会被它吞掉、之后才报设备丢失，这个开关能直接看到）；`LIQUID_TRACE=1` / `=all` 每 8 帧 / 每帧打印膜量、粒子和图集时间。
  `LIQUID_ONLY=floor,film,surface` 只跑其中几组（`body`：射向封闭身体的穿模检查，几万个细粒子，只在点名时跑，用显卡；
  `perf`：30 mL 射到身体上的每帧 GPU 时间，`LIQUID_PERF_VISCOSITY` / `_ITERATIONS` / `_TIER` / `_COARSE` 改参数做对比；
  `semen`：皮肤线机器人的场景，皮肤线的 semen 参数 2 m/s 射到竖直墙上，`LIQUID_SEMEN_SPREAD` 改发射锥角；
  `puddle`：不依赖身体的液体连续性基准（设计 §22），30 mL 水以射流 / 喷雾倒在地板上应成一片水洼、两滴相碰应合成一块，
  `LIQUID_PUDDLE_TRACE` 逐帧打印两滴的自由 / 贴面粒子、`LIQUID_PUDDLE_HEIGHT` / `_GAMMA` / `_HZ` 改落下高度、表面张力、子步频率，
  `LIQUID_PUDDLE_POINTS` 把两滴最后的液柱写进文件）；`LIQUID_DUMP=1` 让宿主每帧把粒子和 `Keys`（贴面液层的数据）拷回
  （`lq_debug_dump`，只给测试用，不进 C 头文件；游戏里不开），地板检查据此打印液层厚度、间距、接触线、水洼大小
  （`LIQUID_DUMP_PAIRS=1` 再数重叠的粒子对）；`LIQUID_SETTLE=n` 出图前多静置 n 帧（缺省 90）。
- 贴面液层（设计 §18，2026-11-03）：45 个 kernel（新增 `LiquidLayer`）；常量多一行 `LayerParams`（182 行 × 16 B）。
- **查出的 WARP 问题（不是液体的错，已绕开）**：WARP（10.0.26100.9711）实现非统一描述符索引（`NonUniformResourceIndex`）时，
  连没在执行的线程的描述符也去取。那些线程寄存器里剩的槽位号越出描述符堆时，它生成的代码就读越界（访问违例，几帧后设备丢失）；
  落在空描述符上也一样。最先在聚滴里出现：一组线程里只有一两个线程走到 LoadTriangle。单线程、整组、常量索引、数据索引的最小实验都不出事，
  `LIQUID_VEH` 抓到的是它生成代码里读地址 0x4 和读堆外。绕法：着色器取描述符前先 `min(slot, 1023)`（`MeshTableIndex`，活跃线程本来就
  检查过 < 1024，这只管 WARP 的空转线程）；测试堆的空槽放一个小缓冲区的视图，不放空视图。真显卡不受影响。
- **查出的硬件差异（已改）**：8 位图集的 float→UNORM 转换，D3D 允许差 0.6 ULP，4090 和 WARP 舍入不同，4090 上流动的膜每次更新少约 0.1 %。
  现在着色器自己取整（设计 §12b），两边结果几乎逐位一样。
