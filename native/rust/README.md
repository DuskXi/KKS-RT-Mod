# native/rust：液体模拟的 Rust 宿主

这里是原生桥里用 Rust 写的部分：一个 Cargo 工作区，两个 crate。它们编成静态库，由仓库根的 `build.ps1` 链接进 `KKS_RTBridgeNative.dll`，不单独发布。GPU 上的计算全部在 `native/Liquid*.hlsl` 里；Rust 一侧是"宿主"，负责建资源、排命令、读回结果。设计理由见 `docs/liquid/Rust宿主.md`，领域全貌见 `docs/open/液体.md`。

## 工作区

| 文件 | 内容 |
|---|---|
| `Cargo.toml` | 工作区定义：成员 `kks_liquid`、`kks_ampm_ctl`；唯一的外部依赖是 `windows` crate（锁定版本）；`panic = "unwind"`（每个 C 入口都要能接住 panic，不能让进程中止）；要求 Rust 1.97 及以上 |
| `Cargo.lock` | 依赖的锁定版本；构建用 `--offline --locked`，不联网 |
| `.cargo/config.toml` | 静态 CRT（与 C++ 一侧的 `/MT` 一致）；产物目录设为仓库根的 `obj/rust` |
| `checks.sh` | 把多项 GPU 检查各起一个进程并行跑 |
| `THIRD_PARTY_NOTICES.txt` | 链接进 DLL 的第三方代码（Rust 标准库、`windows` crate 等）的许可声明；`build.ps1` 把它复制到 DLL 旁边 |

## 两个 crate

| crate | 类型 | 做什么 |
|---|---|---|
| `kks_liquid` | `staticlib`（链接进 DLL）+ `rlib`（给测试用） | 液体的宿主，C ABI 是 `lq_*` |
| `kks_ampm_ctl` | 纯 Rust 库，只用标准库，无 `unsafe` | AMPM（自适应多级网格的物质点法）的控制器：给每块瓦片定网格级别、粒子的分裂与合并、何时重新布局。自带一份 `kks_ampm_ctl/README.md`，列出它与参考实现的对应关系 |

### kks_liquid 的源文件

| 文件 | 负责什么 |
|---|---|
| `build.rs` | 用 `dxc` 把 `native/Liquid.hlsl`（`cs_6_5`）和 `native/LiquidAmpm.hlsl`（`cs_6_6`）按核逐个编成 DXIL，生成 `shaders.rs` 嵌进库里。核的名字表 `KERNELS`、`AMPM_KERNELS` 必须与 `system.rs`、`ampm.rs` 里的枚举顺序一致。`dxc` 取环境变量 `KKS_DXC`（`build.ps1` 传入），单独运行时按同样的规则在 Windows SDK 里找，不用 PATH 里的 |
| `src/lib.rs` | C ABI 的全部入口 `lq_*`；每个入口包在 `catch_unwind` 里，panic 只记日志并把液体永久关掉 |
| `src/abi.rs` | 与 `native/kks_liquid.h` 对应的结构（`LqCreateInfo`、`LqFrame`、`LqRecordOwner` …），两边各自检查大小 |
| `src/state.rs` | 主线程写、渲染线程读的共享状态（一把互斥量），以及渲染线程发布给 C# 的原子量；日志和显存账本的回调 |
| `src/gpu.rs` | 与 `Liquid.hlsl` 共用的常量和结构、按显存档位的上限、账本类别 |
| `src/system.rs` | 宿主主体：根签名、计算管线、缓冲、查询堆、调试贴图、湿度图集；一帧的命令录制和几帧后的读回 |
| `src/atlas.rs` | 湿度图集的布局：哪个网格占哪块矩形 |
| `src/film.rs` | 每种液体在壁面上的稳态液膜表 |
| `src/mpm.rs` | 帧内均匀网格 MPM 的宿主（对应 `native/LiquidMpm.hlsli`） |
| `src/ampm.rs` | AMPM 引擎（对应 `native/LiquidAmpm.hlsl`） |
| `src/ampm_rt.rs` | AMPM 的运行时：自己的计算队列和工作线程，与桥的帧并行，靠围栏同步 |
| `src/neural_rt.rs` | 可选的神经网络大步长 MPM：经本地 TCP 与一个独立进程交换；那个进程的运行库和权重不在仓库里 |

## 与 C++ 一侧的接口

| 位置 | 内容 |
|---|---|
| `native/kks_liquid.h` | C ABI 的唯一定义：状态码 `LQ_OK / LQ_UNAVAILABLE / LQ_OFF / LQ_PANIC`、结构、`lq_*` 函数声明。改它必须同时改 `src/abi.rs` |
| `native/Liquid.h` | C++ 薄壳。渲染线程的四个时机 `liquid::Create / Record / EndFrame / Destroy` 分别调 `lq_create / lq_record / lq_end_frame / lq_destroy`；C# 调的 `RTB_Liquid*` 导出逐个转发到 `lq_settings … lq_get_rects` |
| `native/kks_liquid_stub.h` | 发布构建（`build.ps1 -Release`，定义 `KKSRT_NO_LIQUID`）不编不链本目录，由这个文件应答 `lq_*`：`lq_create` 返回 `LQ_UNAVAILABLE` |
| `native/RTBridge.cpp` | 调用点：`Init` 里 `liquid::Create`；`RunFrame` 里建完 TLAS（顶层加速结构）之后 `liquid::Record`，光追各步之后 `liquid::EndFrame`；`Shutdown` 里 `liquid::Destroy` |

桥每帧交给宿主的东西都在 `LqFrame` 里：打开着的命令列表、描述符堆、TLAS 和几何记录的 GPU 地址、每条记录属于哪个网格和材质（`LqRecordOwner`）、帧槽号、深度图信息。宿主用自己的根签名，录完后桥会重新设置自己的状态。

线程约定：`lq_create / lq_record / lq_end_frame / lq_destroy` 只在渲染线程调用，其余入口从主线程调用。

## 构建

正常情况下不需要手动构建，`build.ps1` 的第 1b 步会做：

```
cd native/rust
cargo build --release --offline --locked
```

产物是 `obj/rust/release/kks_liquid.lib`。`build.ps1` 在链接 DLL 时加上它和 Rust 标准库需要的几个系统库，并在链接后检查 DLL 的导出里只有 `RTB_*`。

新机器第一次构建前需要让本地缓存里有 `windows` crate（联网执行一次 `cargo fetch`），之后的构建不再联网。

## 测试

两个 crate 的测试都是普通程序（`harness = false`），不用 libtest，失败时 panic 并以非零退出码结束。

### kks_liquid：GPU 检查

入口 `kks_liquid/tests/gpu/main.rs`，每项检查一个同名的 `.rs` 文件，`common.rs` 是公共的设备和场景搭建。

```
cd native/rust
cargo test --release --offline -p kks_liquid
```

| 项 | 说明 |
|---|---|
| 设备 | 默认 WARP（D3D12 的 CPU 软件实现），不占用显卡，带调试层。`LIQUID_ADAPTER=hardware` 用独立显卡，`=integrated` 用集成显卡（需要支持内联光线追踪） |
| 默认跑哪些 | 不设 `LIQUID_ONLY` 时：`floor`、`film`、`seam`、`nozzle`、`pressed`、`soak`、`sweep`、`surface` |
| 点名才跑 | `LIQUID_ONLY=<名字,名字>`：`body`、`puddle`、`semen`、`impact`、`crease`、`jet`、`spread`、`drop`、`gel`、`ooze`、`incline`、`edge`、`perf`、`scene`，以及 `ampm`、`ampm_solid`、`ampm_body`、`ampm_ledge`、`ampm_hires`、`ampm_fene`、`ampm_floor`。其中一部分计算量大，文件头注明要用显卡 |
| 通过的样子 | 最后一行输出 `gpu checks passed`，退出码 0 |
| 诊断开关 | `LIQUID_GBV=1`（GPU 端校验）、`LIQUID_VEH=1`（打印进程内抛出的 CPU 异常）、`LIQUID_TRACE`；更多开关见 `docs/liquid/Rust宿主.md` |

并行运行：先 `cargo test --release --offline --no-run` 编出测试程序，再执行 `native/rust/checks.sh [检查名 …]`。它把程序复制到 `obj/check/`，每项检查一个进程，输出写到 `obj/check/run_<检查名>.txt`，最后逐项打印 `passed` 或 `FAILED`；全部通过时退出码 0。

用显卡跑的检查在多人或多任务共用一台机器时，按 `docs/open/液体.md` 的说明经 `tools/standalone/kksr/gpu_slot.py` 排队。

### kks_ampm_ctl：对照参考实现的夹具检查

入口 `kks_ampm_ctl/tests/fixtures/main.rs`，把控制器、重采样、时钟的结果与参考实现导出的夹具逐项比较（一部分要求逐位一致）。

```
cd native/rust
AMPM_CTL_FIXTURES=<夹具目录> cargo test --release --offline -p kks_ampm_ctl
```

| 项 | 说明 |
|---|---|
| 夹具 | **不在本仓库里。** 源码里的默认目录是一个指向仓库外工作目录的常量，其它机器上必须用环境变量 `AMPM_CTL_FIXTURES` 指定；读不到夹具文件时程序直接 panic |
| 子集 | `AMPM_CTL_ONLY=fields,clock,seed,resample,ctrl,timing` 中任选；`timing` 用合成数据，不需要夹具 |
| 通过的样子 | 输出 `<N> checks, 0 failed, <秒数> s`，随后 `ampm ctl checks passed`，退出码 0 |

因为夹具不随仓库分发，在没有夹具的机器上直接执行不带 `-p` 的 `cargo test` 会在这个 crate 上失败；只验证液体宿主时用上面带 `-p kks_liquid` 的命令。

## 未核实

- 夹具的生成脚本和参考实现都在仓库外；它们是否会随开源仓库一起提供，未核实。
- `neural_rt.rs` 依赖的外部进程的许可证，未核实（`docs/open/液体.md` 也这样记录）。
- 本页的命令取自 `build.ps1`、`Cargo.toml`、`checks.sh` 和各测试文件头的注释，写本页时没有实际运行。
