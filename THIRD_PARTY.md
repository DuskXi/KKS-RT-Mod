# 第三方内容

本仓库自己的代码按根目录 `LICENSE`（MIT）发布。下面是仓库里带着的、或运行时需要的第三方内容。

## 随仓库带着的

| 内容 | 位置 | 许可证 | 说明 |
|---|---|---|---|
| KKShadersPlus（xukmi）派生的着色器 | `unity/KKSUnified/Assets/KKSUnified/` | MIT，见同目录 `LICENSE_KKShadersPlus.txt` | 统一着色器由它改写而来；原仓库 https://github.com/xukmi/KKShadersPlus |
| YamlDotNet 18.1.0 | `third_party/YamlDotNet/` | MIT，见 `LICENSE.txt`、来源见 `SOURCE.txt` | 规则包的 YAML 解析 |
| NVIDIA Streamline SDK 2.14.16 的头文件 | `native/third_party/streamline/include/` | MIT，见上一级的 `license_streamline.txt` | 只有接口头文件，用来调用 Streamline / DLSS 运行库；同目录的 `nvngx_dlss.license.txt` 是 DLSS 运行库的许可文本（运行库本身不在仓库里） |
| AMD FidelityFX SDK 2.3.0 的 API 头文件 | `native/third_party/ffx/` | MIT，见 `license_fidelityfx_sdk_v2.3.0.md` | 只有接口头文件，用来调用 FSR 运行库 |

## 编译进原生 DLL 的

液体模拟的宿主（`native/rust/kks_liquid`，本项目自己的代码）静态链接进 `KKS_RTBridgeNative.dll`，随它带进了 Rust 标准库、
hashbrown、rustc-demangle 和 windows-rs（均为 MIT OR Apache-2.0，这里按 MIT 使用）。清单和许可证全文见
`native/rust/THIRD_PARTY_NOTICES.txt`，发行包里放在 DLL 旁边。

液体的神经网络求解器 RTMPM 是另一个项目（同为 MIT）。它在完成第一阶段训练之前没有自己的公开仓库，代码和权重以
`KKS_RTMPM_*.zip` 的形式随本仓库的 Release 单独发布，不在主发行包里。它作为单独的进程在同一块显卡上运行，
插件只在启动游戏前设了环境变量 `LIQUID_AMPM_NEURAL` 时才连接它（本机地址），见 `docs/open/液体.md`；
面板里一键安装的设计见 `docs/release/RTMPM一键安装.md`。

## 不在仓库里的

| 内容 | 用途 | 说明 |
|---|---|---|
| 恋活 Sunshine 游戏本体、人物卡、地图和其他 mod | 运行环境 | 不属于本项目，仓库里不含任何游戏资产 |
| BepInEx | 插件加载器 | 按其自身许可证获取 |
| NVIDIA Streamline 运行库（`sl.interposer.dll`、`sl.common.dll`、`sl.dlss.dll`） | 可选的超分（DLSS） | Streamline 是 MIT，随发行包分发（许可证文本 `license_streamline.txt` 放在 DLL 旁边）；不进本仓库 |
| NVIDIA DLSS 运行库（`nvngx_dlss.dll`） | 可选的超分（DLSS） | NVIDIA RTX SDKs 许可：只能并入应用程序以目标码形式分发，不能使其受开源许可证约束，并有署名和商标要求。不分发，由使用者在设置面板里从 NVIDIA 的 GitHub 仓库下载（点击后才联网，下载后校验大小、SHA-256、数字签名和签名者）或手动放入（见 `docs/上手/超分运行库.md`）；没有时 DLSS 不可用，改用 FSR，界面会说明原因 |
| AMD FidelityFX FSR 运行库（`amd_fidelityfx_loader_dx12.dll`、`amd_fidelityfx_upscaler_dx12.dll`） | 可选的超分（FSR） | FidelityFX SDK 2.3.0 的许可证把这两个签名 DLL 列在 MIT 条款之下，随发行包分发（许可证文本 `license_fidelityfx_sdk_v2.3.0.md` 放在 DLL 旁边）；不进本仓库 |
| DirectX-Headers 1.619.1（Microsoft，MIT） | 构建原生桥 | 只在编译时用，不入库：解压到 `third_party/DirectX-Headers/`，https://github.com/microsoft/DirectX-Headers |
| vue 3.5.13、uplot 1.6.31、vite 5.4.11、@vitejs/plugin-vue（均为 MIT） | 控制面板网页界面（`webui/`） | 由 `pnpm install` 按 `pnpm-lock.yaml` 取得，`node_modules` 不入库；打包产物里含 vue 与 uplot，发行包需带上它们的许可证文本 |
| DirectX Shader Compiler、Windows SDK、MSVC、Unity 2019.4 编辑器、Rust 工具链 | 构建 | 各自的许可证 |

## 没有用到的

本项目不含 NVIDIA NRD、RTXDI、RTXGI 等 RTX SDK 的源码；降噪、多灯采样、间接光缓存等都是按公开论文自行实现的，
参考文献见 `docs/REFERENCES.md`。
