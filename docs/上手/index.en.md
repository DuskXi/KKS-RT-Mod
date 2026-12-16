# Getting started { #上手 }

When you first get the repository, walk through this page once: install the tools, tell the scripts where your game is, build, verify.

## What you need { #需要什么 }

- Windows 10 / 11 and a GPU that supports DXR (developed and tested only on an RTX 4090).
- Visual Studio 2022: "Desktop development with C++" and Roslyn (the C# compiler). The scripts find it with `vswhere`, so it can be installed anywhere.
- Windows SDK, with `dxc.exe` and `dxil.dll` (D3D12 does not accept unsigned shader libraries).
- DirectX-Headers 1.619.1 (Microsoft, MIT): download from <https://github.com/microsoft/DirectX-Headers/releases> and extract to `third_party\DirectX-Headers\`;
  after extracting, `third_party\DirectX-Headers\include\directx\d3d12.h` should exist. The version that comes with the Windows SDK is too old and will not compile.
- The web controller page needs Node.js and pnpm: run `pnpm install` once in `webui\`. Without them the build still works, just without this page.
- Building a release build (`-Release`) also needs FidelityFX SDK 2.3.0 and Streamline SDK 2.14.16, extracted next to the repository folder into
  `sdk_downloads\fidelityfx_v2.3.0\extracted\` and `sdk_downloads\streamline_v2.14.16\extracted\`.
- Rust 1.97 or later (liquid host). Dependencies are built with `--offline --locked`; on a new machine, run `cargo fetch` once in `native\rust` first.
- A copy of Koikatsu Sunshine with BepInEx. The C# plugin build references the game's assemblies. **It is recommended to make a dedicated test copy** rather than use the copy you play yourself.
- Unity 2019.4.9f1: used to build the shader bundle `kks_unified.unity3d` (it is a build output and is not in the repository). If you do not change the shaders under `unity\`, you can skip installing Unity
  and copy this file from a release archive of the same version into `bin\KKS_RTBridge\`.
- For bot scripts and scheduling tools: Python 3.11.

## Step 1: configure local paths { #第一步配置本机路径 }

The repository does not hard-code any drive letter or user directory. Where the test copy is, where locks and queues go, and which folder is the game you play yourself are all given by a small configuration file:
copy `local.paths.example.json` in the repository root to `local.paths.json` and change it to your paths.

```json
{
  "testCopy": "D:\\Games\\KoikatsuSunshine_test",
  "stateRoot": "D:\\kks_state",
  "userGame": ["D:\\Games\\KoikatsuSunshine"]
}
```

For the meaning of each key, the order in which they are read, and how several working directories share them, see [Local path configuration](../open/本机路径配置.md). To check what the scripts read:

```
python tools\kks_paths.py
```

## Step 2: build { #第二步编译 }

```
.\build.ps1                      # DXR 着色器 + 原生 DLL + C# 插件 + 测试程序，产物在 bin\KKS_RTBridge
.\build_shaders.ps1              # 第一次编译、以及改了 unity\ 下的着色器之后：打着色器包 kks_unified.unity3d
.\tools\rtbot\build_bot.ps1      # 测试用的 bot 插件
```

- `build.ps1`: DXR shaders + native DLL + C# plugin + test program; output in `bin\KKS_RTBridge`.
- `build_shaders.ps1`: on the first build, and after changing shaders under `unity\`: builds the shader bundle `kks_unified.unity3d`.
- `tools\rtbot\build_bot.ps1`: the bot plugin used for testing.

`-Game "<游戏目录>"` (the game folder) temporarily selects another copy of the game; `-Install` installs the output into the test copy. The scripts refuse to install into folders listed as "your own game" in the configuration.

## Step 3: verify the bridge { #第三步验证桥接链路 }

Without starting the game, first confirm that D3D11↔D3D12 sharing and DXR work on this GPU:

```
bin\test\BridgeTest.exe bin\KKS_RTBridge\KKS_RTBridgeNative.dll
```

If the final line is `PASS`, you can continue.

## Step 4: install into the game and take a look { #第四步装进游戏看一眼 }

Put `bin\KKS_RTBridge` into the test copy's `BepInEx\plugins` (or use `-Install`). Upscaling is optional: the DLSS / FSR runtime libraries are not distributed with the repository,
see `THIRD_PARTY.md` in the repository root.

Rendering a set of images from fixed camera positions with the bot is the fastest way to confirm the whole chain:

```
.\tools\rtbot\run_jobs.ps1 -Jobs 03_minshuku -Install -Fast
```

The images and the statistics for each image are in `renders\<时间>_…\` (`<时间>` is the time of the run). For bot usage see the [bot manual](../bot/使用手册.md).

## What to read next { #接下来读什么 }

- For the big picture: [Architecture and conventions](../ARCHITECTURE.md).
- To take over a particular area: find the matching page in the [area guides](../open/README.md), then start with the [prompts](../提示词/index.md).
- For several people or several lines of work in parallel: [How we collaborate](../open/协作方式.md).
- The documentation site itself: `pip install -r tools\docs\requirements.txt`, then `mkdocs serve`.
