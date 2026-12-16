# 上手

第一次拿到仓库，按这一页走一遍：装工具、告诉脚本你的游戏在哪、编译、验证。

## 需要什么

- Windows 10 / 11，支持 DXR 的显卡（只在 RTX 4090 上开发和测试过）。
- Visual Studio 2022：「使用 C++ 的桌面开发」和 Roslyn（C# 编译器）。脚本用 `vswhere` 找它，装在哪都行。
- Windows SDK，要带 `dxc.exe` 和 `dxil.dll`（D3D12 不接受没签名的着色器库）。
- DirectX-Headers 1.619.1（微软，MIT）：从 <https://github.com/microsoft/DirectX-Headers/releases> 下载，解压到 `third_party\DirectX-Headers\`，
  解压后应该有 `third_party\DirectX-Headers\include\directx\d3d12.h`。Windows SDK 自带的版本太旧，编不过。
- 网页控制器的页面需要 Node.js 和 pnpm：在 `webui\` 里跑一次 `pnpm install`。没有也能编译，只是不带这个页面。
- 编译发行版（`-Release`）还要 FidelityFX SDK 2.3.0 和 Streamline SDK 2.14.16，解压到和仓库文件夹并排的
  `sdk_downloads\fidelityfx_v2.3.0\extracted\` 和 `sdk_downloads\streamline_v2.14.16\extracted\`。
- Rust 1.97 以上（液体宿主）。依赖按 `--offline --locked` 构建，新机器先在 `native\rust` 里跑一次 `cargo fetch`。
- 一份恋活 Sunshine，带 BepInEx。编译 C# 插件要引用游戏的程序集。**建议专门复制一份做测试副本**，不要直接用自己玩的那份。
- Unity 2019.4.9f1：用来打着色器包 `kks_unified.unity3d`（它是编译产物，不在仓库里）。不改 `unity\` 下的着色器时可以不装 Unity，
  从同版本的发行包里把这个文件拷到 `bin\KKS_RTBridge\`。
- 跑 bot 脚本和调度工具：Python 3.11。

## 第一步：配置本机路径

仓库里不写死任何盘符或用户目录。测试副本在哪、锁和队列放哪、哪个文件夹是你自己玩的游戏，都由一份小配置给出：
把仓库根的 `local.paths.example.json` 复制成 `local.paths.json`，改成你的路径。

```json
{
  "testCopy": "D:\\Games\\KoikatsuSunshine_test",
  "stateRoot": "D:\\kks_state",
  "userGame": ["D:\\Games\\KoikatsuSunshine"]
}
```

每个键的含义、读取顺序、多个工作目录怎么共用，见 [本机路径配置](../open/本机路径配置.md)。检查脚本读到了什么：

```
python tools\kks_paths.py
```

## 第二步：编译

```
.\build.ps1                      # DXR 着色器 + 原生 DLL + C# 插件 + 测试程序，产物在 bin\KKS_RTBridge
.\build_shaders.ps1              # 第一次编译、以及改了 unity\ 下的着色器之后：打着色器包 kks_unified.unity3d
.\tools\rtbot\build_bot.ps1      # 测试用的 bot 插件
```

`-Game "<游戏目录>"` 可以临时指定另一份游戏；`-Install` 把产物装进测试副本。配置里列为「自己的游戏」的文件夹，脚本拒绝往里装。

## 第三步：验证桥接链路

不开游戏先确认这张显卡上 D3D11↔D3D12 共享和 DXR 可用：

```
bin\test\BridgeTest.exe bin\KKS_RTBridge\KKS_RTBridgeNative.dll
```

最后一行是 `PASS` 就可以继续。

## 第四步：装进游戏看一眼

把 `bin\KKS_RTBridge` 放进测试副本的 `BepInEx\plugins`（或者用 `-Install`）。超分是可选的：DLSS / FSR 的运行库不随仓库分发，
见仓库根的 `THIRD_PARTY.md`。

用 bot 出一组固定机位的图，是确认整条链路的最快办法：

```
.\tools\rtbot\run_jobs.ps1 -Jobs 03_minshuku -Install -Fast
```

图和每张图的统计在 `renders\<时间>_…\`。bot 的用法见 [bot 使用手册](../bot/使用手册.md)。

## 接下来读什么

- 想了解整体：[架构与约定](../ARCHITECTURE.md)。
- 想接手某一块：[领域指南](../open/README.md) 里找对应的一页，再用 [提示词](../提示词/index.md) 开工。
- 多人或多条线并行：[协作方式](../open/协作方式.md)。
- 文档站本身：`pip install -r tools\docs\requirements.txt`，然后 `mkdocs serve`。
